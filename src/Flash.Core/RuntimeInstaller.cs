using System.Security.Cryptography;

namespace Flash.Core;

public sealed record RuntimeFile(string? Source, string Target, byte[]? Bytes = null);

public sealed class RuntimeInstaller(Action<string> log)
{
    public static (string Source, string Relative)[] FirmwareFiles()
    {
        List<(string, string)> files = [];
        void Add(string source, string target, params string[] names)
        {
            foreach (var name in names) files.Add((Path.Combine(source, name), Path.Combine("System32", "drivers", target, name)));
        }
        Add("gpu", "qcom-gpu", "gen80000_gmu.bin", "gen80000_sqe.fw", "gen80000_aqe.fw");
        Add("sia9177", "sia9177", "replay.bin");
        Add("wcd9395", "wcd9395", "replay.bin");
        Add("wcn7861", "wcn7861", "amss.bin", "m3.bin", "board.bin", "regdb.bin", "tmel.bin", "aux_ucode.bin", "qdss_trace_config.bin");
        Add("wcn7861-bt", "wcn7861-bt", "brhperifw20.mbn", "brhperinv20.bin", "tmel_peach_20.elf", "brhbtfw20.mbn", "brhbtnv20.bin");
        return files.ToArray();
    }

    public static void ValidateInputs(string firmwareRoot, string driverRoot)
    {
        foreach (var file in FirmwareFiles()) PayloadFiles.CheckFile(Path.Combine(firmwareRoot, file.Source));
        PayloadFiles.CheckDrivers(driverRoot);
        foreach (var file in new[] { "install-mtp.ps1", "usbfn.reg", "qcom_mtp.sys" })
            PayloadFiles.CheckFile(Path.Combine(driverRoot, "qcom-ucm", file));
        var certificate = Path.Combine(firmwareRoot, "AnyLaySys.cer");
        PayloadFiles.CheckFile(certificate);
        if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(certificate))) != "DA0C15C47F8511CE1D49CE3891D7760BF39AA68356E2ADD3E2C9C7043A7A56CC")
            throw new InvalidDataException("驱动签名证书不匹配。");
    }

    public static RuntimeFile[] Plan(string firmwareRoot, string driverRoot, string windows, string bluetooth)
    {
        ValidateInputs(firmwareRoot, driverRoot);
        PayloadFiles.CheckPath(windows);
        string targetRoot = Path.GetFullPath(windows).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string value = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (targetRoot.Equals(value, StringComparison.OrdinalIgnoreCase) || targetRoot.StartsWith(Path.GetFullPath(firmwareRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || targetRoot.StartsWith(Path.GetFullPath(driverRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("固件安装目标不能是当前电脑或源目录。");
        }
        if (PayloadFiles.Machine(Path.Combine(windows, "System32", "ntoskrnl.exe")) != 0xaa64)
        {
            throw new InvalidOperationException("目标 Windows 不是 ARM64。");
        }
        if (!FlashSettings.IsBluetoothAddress(bluetooth))
        {
            throw new InvalidOperationException("蓝牙地址无效。");
        }
        List<RuntimeFile> list = (from file in FirmwareFiles()
            select new RuntimeFile(Path.Combine(firmwareRoot, file.Source), Path.Combine(targetRoot, file.Relative))).ToList();
        byte[] bytes = (from value2 in bluetooth.Split(':')
            select Convert.ToByte(value2, 16)).Reverse().ToArray();
        list.Add(new RuntimeFile(null, Path.Combine(targetRoot, "System32", "drivers", "wcn7861-bt", "address.bin"), bytes));
        foreach (var folder in new[] { "qcom-ucm", "qcom-urs" })
            foreach (var file in PayloadFiles.List(Path.Combine(driverRoot, folder)))
                list.Add(new RuntimeFile(file, Path.Combine(targetRoot, "Setup", "USB", Path.GetRelativePath(driverRoot, file))));
        foreach (RuntimeFile item in list)
        {
            if (!item.Target.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("安装目标越界。");
            }
            PayloadFiles.CheckPath(item.Target);
            if (Directory.Exists(item.Target))
            {
                throw new InvalidOperationException("安装目标不是文件：" + item.Target);
            }
        }
        return list.ToArray();
    }

    public void Install(string firmwareRoot, string driverRoot, string windows, string bluetooth)
    {
        foreach (var file in Plan(firmwareRoot, driverRoot, windows, bluetooth))
        {
            PayloadFiles.CheckPath(file.Target);
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
            var bytes = file.Bytes;
            if (bytes != null)
            {
                File.WriteAllBytes(file.Target, bytes);
            }
            else
            {
                File.Copy(file.Source!, file.Target, overwrite: true);
            }
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(file.Bytes ?? File.ReadAllBytes(file.Source!)), SHA256.HashData(File.ReadAllBytes(file.Target))))
            {
                throw new InvalidOperationException("安装后校验失败：" + file.Target);
            }
            log("已安装：" + file.Target);
        }
    }
}
