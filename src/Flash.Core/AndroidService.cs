using System.Globalization;
using System.Buffers.Binary;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace Flash.Core;

public sealed class AndroidService(ICommandRunner runner, FlashSettings settings, string scripts)
{
    public static Dictionary<string, string> ParseProperties(string output) =>
        Regex.Matches(output, @"(?m)^\[([^\]\r\n]+)\]: \[([^\]\r\n]*)\]\s*$")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

    public static string MatchModel(Dictionary<string, string> properties)
    {
        var model = properties.GetValueOrDefault("ro.product.model", "");
        if (model != "PKR110" || properties.GetValueOrDefault("ro.product.brand", "") != "OnePlus" ||
            properties.GetValueOrDefault("ro.product.manufacturer", "") != "OnePlus" ||
            new[] { "ro.product.vendor.model", "ro.product.odm.model", "ro.product.bootimage.model" }
                .Any(key => properties.TryGetValue(key, out var value) && value != "PKR110"))
            throw new InvalidOperationException($"仅支持一加 Ace 5 Pro（PKR110），当前设备机型不符或无法确认：{model}。禁止刷机。");
        return model;
    }

    public static string MatchVersion(Dictionary<string, string> properties)
    {
        var versions = new[] { "ro.build.display.id", "ro.build.display.id.show", "ro.build.version.ota" }
            .Select(key => properties.GetValueOrDefault(key, "").Trim())
            .Where(value => Regex.IsMatch(value, @"\APKR110_\d+\.\d+\.\d+\.\d+\(\w+\)\z"))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (versions.Length != 1) throw new InvalidOperationException("无法唯一确认 PKR110 的 ColorOS 版本。");
        return versions[0];
    }

    public static string ParseSlot(string value) => value.Trim() switch
    {
        "a" or "_a" => "a", "b" or "_b" => "b",
        _ => throw new InvalidOperationException($"无法识别槽位：{value}")
    };

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private async Task<string> Execute(bool writing, params string[] args)
    {
        var result = await runner.RunAsync(new(settings.AdbPath, args, TimeSpan.FromSeconds(writing ? 300 : 30), writing));
        if (result.ExitCode != 0 || Regex.IsMatch(result.Output, @"(?im)^\s*(?:FAILED\b|error:)"))
            throw new InvalidOperationException(result.Output);
        return result.Output;
    }

    private static IEnumerable<string[]> Records(string output, string tag, int length)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(tag + "|", StringComparison.Ordinal)) continue;
            var fields = line.Split('|');
            if (fields.Length != length) throw new InvalidDataException($"Android {tag} 记录无效。");
            yield return fields;
        }
    }

    private static long Bytes(string sectors) => checked(long.Parse(sectors, CultureInfo.InvariantCulture) * 512);

    public static AndroidDisk ParseDisk(string output)
    {
        var disk = Records(output, "DISK", 6).Single();
        var parts = Records(output, "PART", 7).Select(p => new AndroidPartition(p[1], p[2],
            int.Parse(p[3], CultureInfo.InvariantCulture), Bytes(p[4]), Bytes(p[5]), Guid.Parse(p[6]).ToString())).OrderBy(p => p.Offset).ToArray();
        var bounds = Convert.FromBase64String(disk[5]);
        if (bounds.Length != 16) throw new InvalidDataException("GPT 可用范围无效。");
        var sector = int.Parse(disk[3], CultureInfo.InvariantCulture);
        var id = new Guid(Convert.FromBase64String(disk[4]));
        var size = Bytes(disk[2]);
        var start = checked(BinaryPrimitives.ReadInt64LittleEndian(bounds) * sector);
        var end = checked((BinaryPrimitives.ReadInt64LittleEndian(bounds.AsSpan(8)) + 1) * sector);
        if (sector != 4096 || size <= 0 || start < 2L * sector || end > size - sector || end <= start || id == Guid.Empty ||
            !parts.Any(p => p.Name == "userdata") || parts.DistinctBy(p => p.Name).Count() != parts.Length ||
            parts.DistinctBy(p => p.Number).Count() != parts.Length || parts.DistinctBy(p => p.Guid).Count() != parts.Length)
            throw new InvalidOperationException("Android 磁盘布局不符合要求。");
        var cursor = start;
        foreach (var part in parts)
        {
            if (part.Number < 1 || part.Offset < cursor || part.Size <= 0 || part.Offset > end - part.Size ||
                part.Offset % sector != 0 || part.Size % sector != 0 || Guid.Parse(part.Guid) == Guid.Empty)
                throw new InvalidOperationException("Android 分区范围或身份无效。");
            cursor = checked(part.Offset + part.Size);
        }
        return new(disk[1], size, sector, id.ToString(), parts, start, end);
    }

    public async Task<(string Transport, Dictionary<string, string> Properties)> ReadPropertiesAsync()
    {
        var devices = Regex.Matches(await Execute(false, "devices"), @"(?m)^(\S+)\s+(device|unauthorized|offline)\s*$");
        if (devices.Count != 1 || devices[0].Groups[2].Value != "device")
            throw new InvalidOperationException("请仅保留一条已授权的 ADB 设备连接，USB 与无线调试请选择一种。");
        var transport = devices[0].Groups[1].Value;
        return (transport, ParseProperties(await Execute(false, "-s", transport, "shell", "getprop")));
    }

    public static AndroidBootPartition[] ParseBootPartitions(string output, string slot)
    {
        slot = ParseSlot(slot);
        var parts = Records(output, "BOOT", 5).Select(p => new AndroidBootPartition(p[1], p[2], Bytes(p[3]), Guid.Parse(p[4]).ToString()))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        if (parts.Length != 2 || parts[0].Name != "boot_" + slot || parts[1].Name != "uefi_" + slot ||
            parts.Any(p => !Regex.IsMatch(p.BlockPath, @"\A/dev/block/[A-Za-z0-9_-]+\z") || p.Size <= 0 || p.Size % 4096 != 0 || Guid.Parse(p.Guid) == Guid.Empty) ||
            parts[0].BlockPath == parts[1].BlockPath || parts[0].Guid == parts[1].Guid)
            throw new InvalidOperationException("无法唯一确认当前槽位的 boot / uefi 分区身份与容量。");
        return parts;
    }

    private string Script(string name) =>
        (File.ReadAllText(Path.Combine(scripts, "Android.sh")) + "\n" + File.ReadAllText(Path.Combine(scripts, name + ".sh"))).Replace("\r", "");

    public async Task<DeviceInfo> InspectAsync()
    {
        var (transport, props) = await ReadPropertiesAsync();
        var serial = props.GetValueOrDefault("ro.serialno", "");
        if (string.IsNullOrWhiteSpace(serial)) serial = props.GetValueOrDefault("ro.boot.serialno", transport);
        if (string.IsNullOrWhiteSpace(serial) || serial.Contains(':')) throw new InvalidOperationException("无法读取手机硬件序列号。");
        var model = MatchModel(props);
        var version = MatchVersion(props);
        var slot = ParseSlot(props.GetValueOrDefault("ro.boot.slot_suffix", ""));
        if (props.GetValueOrDefault("ro.boot.flash.locked") != "0" || props.GetValueOrDefault("ro.boot.vbmeta.device_state") != "unlocked")
            throw new InvalidOperationException("Bootloader 未解锁或无法确认解锁状态，禁止刷入。");
        var query = Quote(Script("Inspect"));
        Task<CommandResult> Read(string shell, int seconds) => runner.RunAsync(new(settings.AdbPath,
            ["-s", transport, "shell", shell + " -c " + query], TimeSpan.FromSeconds(seconds)));
        var result = await Read("sh", 30);
        if (result.ExitCode != 0) result = await Read("su", 45);
        if (result.ExitCode != 0) throw new InvalidOperationException("无法读取分区身份，请在手机上授权 root 后重试。\n" + result.Output);
        return new(serial, model, version, slot, ParseDisk(result.Output), ParseBluetoothAddress(result.Output), transport)
            { BootPartitions = ParseBootPartitions(result.Output, slot) };
    }

    private static string ParseBluetoothAddress(string output)
    {
        var value = output.Split('\n', StringSplitOptions.TrimEntries).FirstOrDefault(line => line.StartsWith("BT|", StringComparison.Ordinal))?[3..] ?? "";
        return FlashSettings.IsBluetoothAddress(value) ? value.ToUpperInvariant() : "";
    }

    private async Task WithDirectory(DeviceInfo device, Func<string, Task> action)
    {
        var directory = (await Execute(true, "-s", device.AdbTransport, "shell", "mktemp -d /data/local/tmp/flash.XXXXXXXX")).Trim();
        if (!Regex.IsMatch(directory, @"\A/data/local/tmp/flash\.[A-Za-z0-9]+\z"))
            throw new InvalidOperationException("无法创建手机暂存目录。");
        try { await action(directory); }
        finally { await Execute(true, "-s", device.AdbTransport, "shell", "su -c " + Quote("rm -rf " + Quote(directory))); }
    }

    private Task<string> RunScript(DeviceInfo device, string name, IEnumerable<string> args) =>
        Execute(true, "-s", device.AdbTransport, "shell", "su -c " + Quote("set -- " + string.Join(' ', args.Select(Quote)) + "\n" + Script(name)));

    public async Task<DeviceInfo> CaptureModemAsync(DeviceInfo device, string runDirectory)
    {
        var boot = AndroidRecovery.BootPartition(device);
        var local = Path.Combine(runDirectory, "modem-" + Guid.NewGuid().ToString("N"));
        PayloadFiles.CheckPath(local);
        Directory.CreateDirectory(local);
        try
        {
            await WithDirectory(device, async dir =>
            {
                var output = await RunScript(device, "CaptureModem", [dir, device.Serial, device.Slot, device.Version,
                    Convert.ToBase64String(Guid.Parse(device.Disk.GptId).ToByteArray()), boot.BlockPath, boot.Size.ToString(CultureInfo.InvariantCulture), boot.Guid]);
                var captures = Regex.Matches(output, @"(?m)^BOOT_CAPTURE\|([0-9a-f]{64})[ \t\r]*$");
                if (captures.Count != 1) throw new InvalidDataException("Android Boot 镜像提取未完成。");
                var hash = captures[0].Groups[1].Value;
                var backup = new ModemBackup
                {
                    Serial = device.Serial, DiskGuid = device.Disk.GptId,
                    UserdataGuid = device.Disk.Partitions.Single(p => p.Name == "userdata").Guid,
                    Version = device.Version, Slot = device.Slot, CapturedAt = DateTimeOffset.UtcNow, Files = ModemBackup.ParseFiles(output)
                };
                async Task<string> Pull(string name)
                {
                    var path = Path.Combine(local, name);
                    await Execute(true, "-s", device.AdbTransport, "pull", dir + "/" + name, path);
                    return path;
                }
                var archive = await Pull("modem.tar");
                backup.Extract(archive, local);
                File.Delete(archive);
                var image = await Pull(AndroidRecovery.CapturedImageName);
                await Task.Run(() => AndroidRecovery.ValidateCapture(image, boot.Size, hash, settings.BootPath));
                var manifest = Path.Combine(local, "manifest.json");
                JsonFiles.Write(manifest, backup);
                var address = ParseBluetoothAddress(output);
                device = device with { ModemBackupPath = manifest, CapturedBootSha256 = hash,
                    BluetoothAddress = address.Length == 0 ? device.BluetoothAddress : address };
                ModemBackup.Load(device);
            });
            return device;
        }
        catch { Directory.Delete(local, true); throw; }
    }

    public async Task FlashAsync(DeviceInfo expected)
    {
        var current = await InspectAsync();
        if (current.Serial != expected.Serial || current.Version != expected.Version || current.Slot != expected.Slot ||
            current.Disk.GptId != expected.Disk.GptId || current.Disk.Size != expected.Disk.Size || current.Disk.UsableEnd != expected.Disk.UsableEnd ||
            !current.Disk.Partitions.SequenceEqual(expected.Disk.Partitions) || !current.BootPartitions.SequenceEqual(expected.BootPartitions))
            throw new InvalidOperationException("设备、版本、槽位或分区已变化，请重新检查。");
        var images = new[] { (Name: "uefi", Path: settings.UefiPath), (Name: "boot", Path: settings.BootPath) };
        var args = new List<string> { current.Slot, current.Serial, current.Version };
        foreach (var (name, path) in images)
        {
            var part = current.BootPartitions.Single(p => p.Name == name + "_" + current.Slot);
            using var stream = File.OpenRead(path);
            if (stream.Length <= 0 || stream.Length > part.Size) throw new InvalidOperationException(part.Name + " 容量不足或镜像为空。");
            if (name == "boot")
            {
                var header = new byte[8];
                stream.ReadExactly(header);
                if (!header.AsSpan().SequenceEqual("ANDROID!"u8)) throw new InvalidOperationException("boot 镜像缺少 ANDROID! 标记，禁止刷入。");
                stream.Position = 0;
            }
            args.AddRange([part.BlockPath, part.Size.ToString(CultureInfo.InvariantCulture), part.Guid,
                stream.Length.ToString(CultureInfo.InvariantCulture), Convert.ToHexStringLower(await SHA256.HashDataAsync(stream))]);
        }
        await Execute(false, "-s", current.AdbTransport, "shell", "su -c " + Quote("set -eu; test \"$(id -u)\" = 0; for tool in dd cmp blockdev sha256sum head stat readlink sync; do command -v \"$tool\" >/dev/null || exit 1; done"));
        await WithDirectory(current, async dir =>
        {
            foreach (var (name, path) in images)
                await Execute(true, "-s", current.AdbTransport, "push", path, dir + "/" + name + ".img");
            var result = await RunScript(current, "Flash", [dir, ..args]);
            if (!result.Split('\n', StringSplitOptions.TrimEntries).Contains("FLASH_OK"))
                throw new InvalidOperationException("boot / uefi 写入后的校验未完成，不会重启。");
        });
        await Execute(true, "-s", current.AdbTransport, "reboot");
    }
}
