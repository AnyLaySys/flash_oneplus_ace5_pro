using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace Flash.Core;

public sealed record ModemFile(string Name, long Size, string Sha256);

public sealed record ModemBackup
{
    public string Serial { get; init; } = "";
    public string DiskGuid { get; init; } = "";
    public string UserdataGuid { get; init; } = "";
    public string Version { get; init; } = "";
    public string Slot { get; init; } = "";
    public DateTimeOffset CapturedAt { get; init; }
    public ModemFile[] Files { get; init; } = Array.Empty<ModemFile>();
    public static readonly string[] Partitions = new[] { "modemst1", "modemst2", "fsg", "fsc", "oplusstanvbk", "oplusdycnvbk" };

    private static void ValidateFiles(ModemFile[] files)
    {
        static bool ValidName(string name) => Partitions.Any(p => name == "efs/" + p) ||
            name.Length <= 140 && Regex.IsMatch(name, @"\Apfm/licenses/[A-Za-z0-9_][A-Za-z0-9_.-]*\.pfm\z");
        if (files.Length is < 7 or > 38 || files.Any(f => f.Size is <= 0 or > 67108864 ||
            !ValidName(f.Name) || !Regex.IsMatch(f.Sha256, @"\A[0-9a-f]{64}\z")) ||
            files.DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            Partitions.Any(p => !files.Any(f => f.Name == "efs/" + p)) || files.Sum(f => f.Size) > 268435456 ||
            files.Where(f => f.Name.StartsWith("pfm/", StringComparison.Ordinal)).Sum(f => (f.Size + 15) & -16) > 2097152)
            throw new InvalidDataException("本机基带数据不完整或文件清单无效。");
    }

    public static ModemFile[] ParseFiles(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Count(line => line == "MODEM_CAPTURE_OK") != 1) throw new InvalidDataException("Android 本机基带数据提取未完成。");
        var files = lines.Where(line => line.StartsWith("FILE|", StringComparison.Ordinal)).Select(line =>
        {
            var fields = line.Split('|');
            if (fields.Length != 4 || !long.TryParse(fields[2], out var size)) throw new InvalidDataException("Android 本机基带文件记录无效。");
            return new ModemFile(fields[1], size, fields[3]);
        }).ToArray();
        ValidateFiles(files);
        return files;
    }

    private static string Destination(string root, ModemFile file)
    {
        var path = Path.Combine(root, file.Name);
        PayloadFiles.CheckPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    public void Extract(string archive, string directory)
    {
        ValidateFiles(Files);
        PayloadFiles.CheckFile(archive);
        var remaining = Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
        using var reader = new TarReader(File.OpenRead(archive));
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.V7RegularFile or TarEntryType.RegularFile) ||
                !remaining.Remove(entry.Name, out var file) || entry.Length != file.Size || entry.DataStream == null)
                throw new InvalidDataException("本机基带数据包包含未知文件、链接或容量不符。");
            var path = Destination(directory, file);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) entry.DataStream.CopyTo(output);
            Verify(path, file);
        }
        if (remaining.Count != 0) throw new InvalidDataException("本机基带数据包缺少文件。");
    }

    private static void Verify(string path, ModemFile file)
    {
        PayloadFiles.CheckFile(path);
        using var stream = File.OpenRead(path);
        if (stream.Length != file.Size || Convert.ToHexStringLower(SHA256.HashData(stream)) != file.Sha256)
            throw new InvalidDataException("本机基带文件校验失败：" + file.Name);
    }

    public static ModemBackup Load(DeviceInfo device)
    {
        if (string.IsNullOrWhiteSpace(device.ModemBackupPath)) throw new InvalidOperationException("缺少本机基带数据，请先回到 Android 执行设备检查。");
        PayloadFiles.CheckFile(device.ModemBackupPath);
        var backup = JsonFiles.Read<ModemBackup>(device.ModemBackupPath);
        static bool Same(string a, string b) => Guid.TryParse(a, out var id) && id != Guid.Empty && id == Guid.Parse(b);
        if (backup.Serial != device.Serial || !Same(backup.DiskGuid, device.Disk.GptId) ||
            !Same(backup.UserdataGuid, device.Disk.Partitions.Single(p => p.Name == "userdata").Guid) ||
            backup.Version != device.Version || backup.Slot != device.Slot)
            throw new InvalidDataException("本机基带数据与目标设备身份不符，禁止跨机使用。");
        ValidateFiles(backup.Files);
        foreach (var file in backup.Files) Verify(Path.Combine(Path.GetDirectoryName(device.ModemBackupPath)!, file.Name), file);
        return backup;
    }

    public static void Install(DeviceInfo device, string windowsRoot)
    {
        var root = Path.Combine(windowsRoot, "ProgramData", "Qcom", "Modem", "ro");
        foreach (var file in Load(device).Files)
        {
            var path = Destination(root, file);
            File.Copy(Path.Combine(Path.GetDirectoryName(device.ModemBackupPath)!, file.Name), path, true);
            Verify(path, file);
        }
    }
}
