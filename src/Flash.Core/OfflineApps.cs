using System.Text;

namespace Flash.Core;

internal static class OfflineApps
{
    private sealed record App(string Package, string Executable, string Title)
    {
        public string InstallDirectory => Path.Combine("Program Files", Path.GetFileNameWithoutExtension(Executable));
        public string LinkTarget => @"%SystemDrive%\" + Path.Combine(InstallDirectory, Executable);
    }

    private static readonly App Battery = new("battery", "Battery.exe", "电池");
    private static readonly App[] Apps =
    [
        Battery,
        new("emulation", "Emulation.exe", "仿真"),
        new("telephony", "Telephony.exe", "电话"),
        new("scr-off", "ScrOff.exe", "息屏")
    ];

    public static void Install(string source, string windowsRoot, Action<string> installScript)
    {
        var desktop = Path.Combine(windowsRoot, "Users", "Public", "Desktop");
        var startup = Path.Combine(windowsRoot, "ProgramData", "Microsoft", "Windows", "Start Menu", "Programs", "Startup");
        foreach (var app in Apps.OrderBy(app => app.Package, StringComparer.OrdinalIgnoreCase))
        {
            var package = Path.Combine(source, app.Package);
            var destination = Path.Combine(windowsRoot, app.InstallDirectory);
            foreach (var file in PayloadFiles.List(package))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(package, file));
                PayloadFiles.CheckPath(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        var comparer = StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true);
        foreach (var app in Apps.OrderBy(app => app.Title, comparer))
            WriteShortcut(Path.Combine(desktop, app.Title + ".lnk"), app.LinkTarget);
        installScript(Path.Combine(desktop, AndroidRecovery.ScriptName));
        WriteShortcut(Path.Combine(startup, Battery.Title + ".lnk"), Battery.LinkTarget, "--background");
    }

    private static void WriteShortcut(string destination, string target, string arguments = "")
    {
        const uint HasArguments = 0x20, IsUnicode = 0x80, HasExpString = 0x200, HasExpIcon = 0x4000,
            PreferEnvironmentPath = 0x02000000;
        const uint EnvironmentBlock = 0xa0000001, IconEnvironmentBlock = 0xa0000007;


        PayloadFiles.WriteAtomic(destination, stream =>
        {
            using var writer = new BinaryWriter(stream, Encoding.Unicode, leaveOpen: true);
            writer.Write(0x4c);
            writer.Write(new Guid("00021401-0000-0000-c000-000000000046").ToByteArray());
            writer.Write(IsUnicode | HasExpString | HasExpIcon | PreferEnvironmentPath | (arguments.Length == 0 ? 0u : HasArguments));
            writer.Write(0x20);
            writer.Write(new byte[24]);
            writer.Write(0);
            writer.Write(0);
            writer.Write(1);
            writer.Write(new byte[12]);
            if (arguments.Length != 0)
            {
                writer.Write((ushort)arguments.Length);
                writer.Write(Encoding.Unicode.GetBytes(arguments));
            }
            WriteEnvironmentBlock(EnvironmentBlock);
            WriteEnvironmentBlock(IconEnvironmentBlock);
            writer.Write(0);

            void WriteEnvironmentBlock(uint signature)
            {
                writer.Write(0x314);
                writer.Write(signature);
                var value = target.PadRight(260, '\0');
                writer.Write(Encoding.ASCII.GetBytes(value));
                writer.Write(Encoding.Unicode.GetBytes(value));
            }
        });
    }
}
