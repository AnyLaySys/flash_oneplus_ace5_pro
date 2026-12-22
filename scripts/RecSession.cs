using System;
using System.Runtime.InteropServices;

public static class RecSession
{
    public const string Target = "iqn.2026-12.local.yishua:rec.ufs0";

    [StructLayout(LayoutKind.Sequential)]
    struct SessionId
    {
        public ulong Adapter, Specific;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Portal
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Symbol;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Address;
        public ushort Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Options
    {
        public uint Version, Specified, Flags, Auth, HeaderDigest, DataDigest, MaxConnections, Wait, Retain;
        public uint UserLength, SecretLength;
        public IntPtr User, Secret;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Device
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Initiator;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 224)] public string TargetName;
        public uint AddressLength;
        public byte Port, Path, TargetId, Lun;
        public Guid InterfaceType;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string InterfaceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string LegacyName;
        public uint Type, Number, Partition, Instance;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PortalGroup
    {
        public uint Count;
        public Portal First;
    }

    [DllImport("iscsidsc.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint AddIScsiStaticTargetW(string target, IntPtr alias, uint flags, byte persist,
        IntPtr mappings, IntPtr options, ref PortalGroup portals);

    [DllImport("iscsidsc.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint RemoveIScsiStaticTargetW(string target);

    [DllImport("iscsidsc.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint LoginIScsiTargetW(string target, byte informational, IntPtr initiator, uint port,
        ref Portal portal, ulong flags, IntPtr mappings, ref Options options, uint keySize, IntPtr key,
        byte persistent, out SessionId session, out SessionId connection);

    [DllImport("iscsidsc.dll", ExactSpelling = true)]
    static extern uint GetDevicesForIScsiSessionW(ref SessionId session, ref uint count, out Device device);

    [DllImport("iscsidsc.dll", ExactSpelling = true)]
    static extern uint LogoutIScsiTarget(ref SessionId session);

    static SessionId Parse(string value)
    {
        var parts = value.Split('-');
        if (parts.Length != 2) throw new FormatException("Invalid session ID");
        return new SessionId { Adapter = Convert.ToUInt64(parts[0], 16), Specific = Convert.ToUInt64(parts[1], 16) };
    }

    public static string Login(string address, string secret)
    {
        var portal = new Portal { Symbol = "", Address = address, Port = 3260 };
        var group = new PortalGroup { Count = 1, First = portal };
        uint registration = AddIScsiStaticTargetW(Target, IntPtr.Zero, 0, 0, IntPtr.Zero, IntPtr.Zero, ref group);
        if (registration != 0 && registration != 0xEFFF0018)
            throw new InvalidOperationException("iSCSI registration 0x" + registration.ToString("X8"));
        var options = new Options { Specified = 0xe0, Auth = 1, UserLength = 3, SecretLength = (uint)secret.Length };
        try
        {
            options.User = Marshal.StringToCoTaskMemAnsi("rec");
            options.Secret = Marshal.StringToCoTaskMemAnsi(secret);
            SessionId session, connection;
            uint code = LoginIScsiTargetW(Target, 0, IntPtr.Zero, uint.MaxValue, ref portal, 0, IntPtr.Zero,
                ref options, 0, IntPtr.Zero, 0, out session, out connection);
            if (code != 0) throw new InvalidOperationException("iSCSI login 0x" + code.ToString("X8"));
            return string.Format("{0:x16}-{1:x16}", session.Adapter, session.Specific);
        }
        finally
        {
            if (options.Secret != IntPtr.Zero) Marshal.ZeroFreeCoTaskMemAnsi(options.Secret);
            Marshal.FreeCoTaskMem(options.User);
            if (registration == 0) RemoveIScsiStaticTargetW(Target);
        }
    }

    public static int DiskNumber(string value)
    {
        var id = Parse(value);
        uint count = 1;
        Device device;
        uint code = GetDevicesForIScsiSessionW(ref id, ref count, out device);
        if (code != 0) throw new InvalidOperationException("iSCSI enumeration 0x" + code.ToString("X8"));
        if (count == 0) return -1;
        if (count != 1 || device.Lun != 0 || device.Type != 7 ||
            !string.Equals(device.TargetName, Target, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected iSCSI device");
        return checked((int)device.Number);
    }

    public static bool TryLogout(string value)
    {
        var id = Parse(value);
        uint code = LogoutIScsiTarget(ref id);
        if (code == 0xEFFF0040) return false;
        if (code != 0) throw new InvalidOperationException("iSCSI logout 0x" + code.ToString("X8"));
        return true;
    }
}
