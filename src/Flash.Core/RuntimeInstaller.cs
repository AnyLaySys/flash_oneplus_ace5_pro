using System.Security.Cryptography;

namespace Flash.Core;

public sealed record RuntimeFile(string? Source, string Target, byte[]? Bytes = null, bool Protected = false);

public sealed class RuntimeInstaller(ICommandRunner runner, Action<string> log)
{
    public static readonly string[] RuntimeNames = new[] { "qcom_d3d12_arm64.dll", "qcom_d3d12core_arm64.dll", "qcom_dxgi_arm64.dll", "qcom_d3d12_x64.dll", "qcom_d3d12core_x64.dll", "qcom_dxgi_x64.dll", "d3d12.dll" };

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
        foreach (var name in RuntimeNames)
        {
            var path = Path.Combine(driverRoot, "qcom-gpu", name);
            if (PayloadFiles.Machine(path) != (name.Contains("x64", StringComparison.Ordinal) ? 0x8664 : 0xaa64))
                throw new InvalidOperationException("运行库架构错误：" + path);
        }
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
        foreach (var text in RuntimeNames)
        {
            list.Add(new RuntimeFile(Path.Combine(driverRoot, "qcom-gpu", text), Path.Combine(targetRoot, "System32", text), null, text == "d3d12.dll"));
        }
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

    public async Task InstallAsync(string firmwareRoot, string driverRoot, string windows, string bluetooth)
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
            else if (file.Protected && File.Exists(file.Target))
            {
                var command = new Command(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "robocopy.exe"), [
                    Path.GetDirectoryName(file.Source!)!,
                    Path.GetDirectoryName(file.Target)!,
                    Path.GetFileName(file.Target),
                    "/B",
                    "/COPY:D",
                    "/IS",
                    "/R:0",
                    "/W:0"
                ], TimeSpan.FromMinutes(10L), Mutating: true);
                var commandResult = await runner.RunAsync(command);
                if (commandResult.ExitCode < 0 || commandResult.ExitCode >= 8)
                {
                    throw new InvalidOperationException("运行库复制失败：" + commandResult.Output);
                }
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
