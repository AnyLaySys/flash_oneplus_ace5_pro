using System.Security.Cryptography;

namespace Flash.Core;

internal static class AndroidRecovery
{
    public const string ScriptName = "回安卓.cmd";
    public const string ImageName = "boot.img";
    public const string CapturedImageName = "android-boot.img";

    public static AndroidBootPartition BootPartition(DeviceInfo device)
    {
        var boot = device.BootPartitions.SingleOrDefault(p => p.Name == "boot_" + device.Slot);
        if (device.Slot is not ("a" or "b") || boot == null || boot.Size < 4096 || boot.Size % 512 != 0 ||
            !Guid.TryParse(boot.Guid, out var id) || id == Guid.Empty)
            throw new InvalidOperationException("缺少有效的 Android boot 分区记录，请在 Android 模式重新检查设备。");
        return boot;
    }

    public static void ValidateCapture(string path, long size, string sha256, string windowsBootPath)
    {
        PayloadFiles.CheckFile(path);
        using var image = File.OpenRead(path);
        VerifyCapture(image, size, sha256);
        ValidateImage(image, size, windowsBootPath);
    }

    private static void VerifyCapture(Stream image, long size, string sha256)
    {
        if (image.Length != size || !Convert.ToHexString(SHA256.HashData(image)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("本机 Android Boot 备份的大小或 SHA-256 不匹配，请重新检查 Android。");
        image.Position = 0;
    }

    private static void ValidateImage(Stream image, long partitionSize, string windowsBootPath)
    {
        using var reader = new BinaryReader(image, System.Text.Encoding.UTF8, leaveOpen: true);
        if (image.Length < 4096 || image.Length > partitionSize ||
            !reader.ReadBytes(8).AsSpan().SequenceEqual("ANDROID!"u8))
            throw new InvalidDataException("Android boot 镜像头或大小不符合目标分区。");
        var kernelSize = reader.ReadUInt32();
        var ramdiskSize = reader.ReadUInt32();
        image.Position = 20;
        var headerSize = reader.ReadUInt32();
        image.Position = 40;
        var headerVersion = reader.ReadUInt32();
        var payloadEnd = 4096 + ((kernelSize + 4095L) & ~4095L) + ramdiskSize;
        if (headerVersion != 4 || headerSize != 1584 || kernelSize == 0 || payloadEnd > image.Length)
            throw new InvalidDataException("Android Boot 备份不是完整的 boot v4 镜像。");

        if (File.Exists(windowsBootPath))
        {
            using var windowsBoot = File.OpenRead(windowsBootPath);
            if (windowsBoot.Length <= image.Length)
            {
                var expected = SHA256.HashData(windowsBoot);
                using var prefix = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                image.Position = 0;
                var buffer = new byte[128 * 1024];
                for (long remaining = windowsBoot.Length; remaining > 0;)
                {
                    var count = (int)Math.Min(remaining, buffer.Length);
                    image.ReadExactly(buffer.AsSpan(0, count));
                    prefix.AppendData(buffer, 0, count);
                    remaining -= count;
                }
                if (prefix.GetHashAndReset().AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException("Android 回刷镜像不能使用启动 Windows 的 Boot 镜像。");
            }
        }
    }

    public static void StageImage(FlashSettings settings, DeviceInfo device, string runDirectory)
    {
        var captured = !string.IsNullOrEmpty(device.CapturedBootSha256);
        var path = captured ? device.CapturedBootPath : settings.AndroidBootPath;
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("缺少 Android Boot 备份，请在 Android 模式重新检查设备。");
        PayloadFiles.CheckFile(path);
        var boot = BootPartition(device);
        using var image = File.OpenRead(path);
        if (captured) VerifyCapture(image, boot.Size, device.CapturedBootSha256);
        ValidateImage(image, boot.Size, settings.BootPath);
        image.Position = 0;
        PayloadFiles.WriteAtomic(Path.Combine(runDirectory, ImageName), output =>
        {
            image.CopyTo(output);
            output.SetLength(boot.Size);
        });
    }

    public static string HashImage(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void Install(string runDirectory, DeviceInfo device, TargetVolumes target, string hash)
    {
        using var stream = File.OpenRead(Path.Combine(runDirectory, ImageName));
        VerifyCapture(stream, BootPartition(device).Size, hash);
        PayloadFiles.WriteAtomic(Path.Combine(target.WindowsRoot, ImageName), stream.CopyTo, path =>
        {
            if (HashImage(path) != hash) throw new IOException("目标 Android boot 镜像读回校验失败。");
        });
    }

    public static void InstallScript(string scripts, DeviceInfo device, TargetVolumes target, string hash, string path)
    {
        var boot = BootPartition(device);
        var script = File.ReadAllText(Path.Combine(scripts, ScriptName))
            .Replace("@SYSTEM_DISK_GUID@", Guid.Parse(device.Disk.GptId).ToString())
            .Replace("@WINDOWS_PARTITION_GUID@", Guid.Parse(target.WindowsGuid).ToString())
            .Replace("@BOOT_GUID@", Guid.Parse(boot.Guid).ToString())
            .Replace("@BOOT_NAME@", boot.Name)
            .Replace("@IMAGE_SHA256@", hash);
        PayloadFiles.WriteAtomic(path, output => output.Write(System.Text.Encoding.UTF8.GetBytes(script)));
    }
}
