using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Flash.Core;

public sealed record FlashSettings
{
    [JsonIgnore]
    public string AdbPath { get; init; } = "adb/adb.exe";
    public string UefiPath { get; init; } = "fw/uefi.img";
    public string BootPath { get; init; } = "fw/boot.img";
    public string AndroidBootPath { get; init; } = "";
    public string WimPath { get; init; } = "";
    public string FirmwareRoot { get; init; } = "fw";
    public string DriverRoot { get; init; } = "drv";
    public int ImageIndex { get; init; } = 1;
    public long UserdataBytes { get; init; }
    public long EspBytes { get; init; }
    public string BluetoothAddress { get; init; } = "";
    public string InstallMode { get; init; } = "Repartition";

    public FlashSettings Resolve(string root) => this with
    {
        AdbPath = Path.GetFullPath("adb/adb.exe", root),
        UefiPath = Path.GetFullPath(UefiPath, root), BootPath = Path.GetFullPath(BootPath, root),
        AndroidBootPath = string.IsNullOrWhiteSpace(AndroidBootPath) ? "" : Path.GetFullPath(AndroidBootPath, root),
        WimPath = string.IsNullOrWhiteSpace(WimPath) ? "" : Path.GetFullPath(WimPath, root), FirmwareRoot = Path.GetFullPath(FirmwareRoot, root), DriverRoot = Path.GetFullPath(DriverRoot, root)
    };

    private static void ValidateFile(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException($"未选择{label}。");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new InvalidOperationException($"{label}不存在：{path}");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException($"{label}不能是链接：{path}");
    }

    public void ValidatePartitionSettings()
    {
        if (InstallMode is not ("Repartition" or "Existing" or "Remove")) throw new InvalidOperationException("安装方式无效。");
        if (InstallMode == "Repartition" && (UserdataBytes <= 0 || UserdataBytes % 4096 != 0 || EspBytes < 100L * 1048576 || EspBytes > 32768L * 1048576 || EspBytes % 4096 != 0))
            throw new InvalidOperationException("分区容量无效。");
    }

    public void ValidateWim()
    {
        ValidateFile(WimPath, "Windows WIM 镜像");
        if (ImageIndex < 1) throw new InvalidOperationException("WIM 索引无效。");
    }

    public void ValidateFlash()
    {
        ValidateFile(AdbPath, "ADB 工具");
        ValidateFile(Path.Combine(Path.GetDirectoryName(AdbPath)!, "AdbWinApi.dll"), "ADB 运行库");
        ValidateFile(Path.Combine(Path.GetDirectoryName(AdbPath)!, "AdbWinUsbApi.dll"), "ADB 运行库");
        ValidateFile(UefiPath, "UEFI 镜像");
        ValidateFile(BootPath, "Boot 镜像");
        ValidatePartitionSettings();
    }

    public static bool IsBluetoothAddress(string value) => Regex.IsMatch(value, @"\A(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z") &&
        value.ToUpperInvariant() is not ("00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF" or "02:00:00:00:00:00");
}

public sealed record AndroidPartition(string Name, string BlockPath, int Number, long Offset, long Size, string Guid);
public sealed record AndroidDisk(string BlockPath, long Size, int SectorSize, string GptId, AndroidPartition[] Partitions, long UsableStart = 0, long UsableEnd = 0)
{
    public const long MinimumWindowsBytes = 20L * 1073741824;
    [JsonIgnore]
    public long AdjustableBytes
    {
        get
        {
            var start = Partitions.Single(p => p.Name == "userdata").Offset;
            if (SectorSize != 4096 || UsableStart < SectorSize * 2L || start < UsableStart || UsableEnd > Size - SectorSize || UsableEnd <= start ||
                start % SectorSize != 0 || UsableEnd % SectorSize != 0 ||
                Partitions.Any(p => p.Offset < start && p.Size > start - p.Offset) ||
                Partitions.Any(p => p.Offset > start && p.Name != "als" && !p.Name.Equals("esp", StringComparison.OrdinalIgnoreCase)) ||
                Partitions.Any(p => p.Offset < start && (p.Name == "als" || p.Name.Equals("esp", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("可调整区域无法确认：userdata 前后存在不允许重建的分区或 GPT 范围无效。");
            return checked(UsableEnd - start);
        }
    }
    public long MaxUserdataBytes(long espBytes, long minimumWindowsBytes = MinimumWindowsBytes)
    {
        var total = AdjustableBytes;
        if (espBytes < 100L * 1048576 || espBytes > 32768L * 1048576 || espBytes % SectorSize != 0)
            throw new InvalidOperationException("esp 容量必须为 100–32768 MiB，并按设备逻辑扇区对齐。");
        var size = total - espBytes - Math.Max(MinimumWindowsBytes, minimumWindowsBytes);
        return size > 0 ? size : throw new InvalidOperationException("可调整总容量不足以容纳 userdata、esp 与 Windows。");
    }
    public long WindowsBytes(long userdataBytes, long espBytes, long minimumWindowsBytes = MinimumWindowsBytes)
    {
        var max = MaxUserdataBytes(espBytes, minimumWindowsBytes);
        if (userdataBytes <= 0 || userdataBytes % SectorSize != 0)
            throw new InvalidOperationException("容量必须按设备逻辑扇区对齐。");
        if (userdataBytes > max)
            throw new InvalidOperationException("userdata 与 esp 超出可调整总容量，必须为 als 保留足够的 Windows 空间。");
        return AdjustableBytes - userdataBytes - espBytes;
    }
}
public sealed record AndroidBootPartition(string Name, string BlockPath, long Size, string Guid);
public sealed record DeviceInfo(string Serial, string Model, string Version, string Slot, AndroidDisk Disk, string BluetoothAddress = "", string AdbTransport = "")
{
    public AndroidBootPartition[] BootPartitions { get; init; } = [];
    public string ModemBackupPath { get; init; } = "";
    public string CapturedBootSha256 { get; init; } = "";
    [JsonIgnore]
    public string CapturedBootPath => !string.IsNullOrEmpty(CapturedBootSha256) &&
        Path.GetDirectoryName(ModemBackupPath) is { Length: > 0 } directory
        ? Path.Combine(directory, AndroidRecovery.CapturedImageName) : "";
}
public sealed record DiskInfo
{
    public int Number { get; init; }
    public string Serial { get; init; } = "";
    public string UniqueId { get; init; } = "";
    public string GptId { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public long Size { get; init; }
    public AndroidDisk? Layout { get; init; }
    public override string ToString() => $"磁盘 {Number} · {FriendlyName} · {Size / 1073741824.0:F1} GiB";
}
public sealed record PartitionPreview
{
    public long ImageBytes { get; init; }
    public DiskInfo Disk { get; init; } = new();
    public long UserdataBytes { get; init; }
    public long EspBytes { get; init; }
    public long WindowsBytes { get; init; }
    public string PlanXml { get; init; } = "";
    public string InstallMode { get; init; } = "Repartition";
}
public sealed record TargetVolumes
{
    public string WindowsRoot { get; init; } = "";
    public string EspRoot { get; init; } = "";
    public string WindowsGuid { get; init; } = "";
    public string EspGuid { get; init; } = "";
}
public enum Stage { New, Checked, Flashing, Flashed, Partitioning, Partitioned, Applying, ImageApplied, Configuring, Complete, BootConfigured, InstallingFirmware, FirmwareInstalled, InstallingDrivers, InstallingAndroidRecovery, InstallingApps, Removed }
public sealed record Session
{
    public Stage Stage { get; set; }
    public Stage? FailedAt { get; set; }
    public string Error { get; set; } = "";
    public FlashSettings Settings { get; set; } = new();
    public DeviceInfo? Device { get; set; }
    public PartitionPreview? Plan { get; set; }
    public TargetVolumes? Targets { get; set; }
    public long ImageBytes { get; set; }
    [JsonIgnore]
    public long RequiredWindowsBytes => Math.Max(AndroidDisk.MinimumWindowsBytes, checked((long)(decimal.Ceiling(ImageBytes * 1.15m / 4096) * 4096)));
    public Dictionary<string, string> InputHashes { get; set; } = [];
    public string AndroidBootHash { get; set; } = "";
    public string RunDirectory { get; init; } = "";
}
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(FlashSettings))]
[JsonSerializable(typeof(Session))]
[JsonSerializable(typeof(ModemBackup))]
[JsonSerializable(typeof(WindowsRequest))]
[JsonSerializable(typeof(DiskList))]
[JsonSerializable(typeof(ImageInfo))]
[JsonSerializable(typeof(PartitionPreview))]
[JsonSerializable(typeof(TargetVolumes))]
[JsonSerializable(typeof(DiskInfo))]
[JsonSerializable(typeof(RecDisk))]
internal partial class FlashJson : JsonSerializerContext { }

public static class JsonFiles
{
    private static JsonTypeInfo<T> Metadata<T>() =>
        (JsonTypeInfo<T>)FlashJson.Default.GetTypeInfo(typeof(T))!;
    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Metadata<T>()) ?? throw new InvalidDataException($"无效 JSON：{path}");
    public static void Write<T>(string path, T value)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { JsonSerializer.Serialize(stream, value, Metadata<T>()); stream.Flush(true); }
        File.Move(temp, path, true);
    }
}
