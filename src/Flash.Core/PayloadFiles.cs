using System.Text.RegularExpressions;

namespace Flash.Core;

public static class PayloadFiles
{
    public static void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException($"路径必须为绝对路径：{path}");
        var full = Path.GetFullPath(path);
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (current != full && File.Exists(current)) throw new InvalidOperationException($"目标父路径不是目录：{current}");
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"路径不能经过链接：{current}");
        }
    }

    public static string[] List(string root)
    {
        CheckPath(root);
        if (!Directory.Exists(root)) throw new InvalidOperationException($"目录不存在：{root}");
        var files = new List<string>();
        var directories = new Stack<string>(); directories.Push(root);
        while (directories.TryPop(out var directory))
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                CheckPath(entry);
                if (Directory.Exists(entry)) directories.Push(entry);
                else files.Add(entry);
            }
        return files.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static void CheckFile(string path)
    {
        CheckPath(path);
        if (!File.Exists(path) || new FileInfo(path).Length == 0) throw new InvalidOperationException($"文件缺失或为空：{path}");
    }

    internal static void WriteAtomic(string destination, Action<FileStream> write, Action<string>? verify = null)
    {
        CheckPath(destination);
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, ".flash-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(output);
                output.Flush(true);
            }
            verify?.Invoke(temporary);
            File.Move(temporary, destination, true);
        }
        finally { File.Delete(temporary); }
    }

    public static ushort Machine(string path)
    {
        CheckFile(path);
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 64 || reader.ReadUInt16() != 0x5a4d) throw new InvalidOperationException($"PE 文件无效：{path}");
        stream.Position = 0x3c; var offset = reader.ReadInt32();
        if (offset < 64 || offset > stream.Length - 6) throw new InvalidOperationException($"PE 头无效：{path}");
        stream.Position = offset;
        if (reader.ReadUInt32() != 0x4550) throw new InvalidOperationException($"PE 文件无效：{path}");
        return reader.ReadUInt16();
    }

    public static string[] CheckDrivers(string root)
    {
        var files = List(root);
        var infs = files.Where(path => Path.GetExtension(path).Equals(".inf", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var name in new[] { "jiiov_fp.inf", "nxp_nfc.inf", "sia9177.inf", "qcom_bt.inf", "qcom_cam.inf", "qcom_cam_video.inf", "qcom_cpupwr.inf", "qcom_ddrpwr.inf", "qcom_gh.inf", "qcom_gnss.inf", "qcom_gpu.inf", "qcom_ir.inf", "qcom_keys.inf", "qcom_modem.inf", "qcom_npu.inf", "qcom_npu_mcdm.inf", "hummer.inf", "hummer_components.inf", "qcom_sensors.inf", "qcom_sensors_cx.inf", "qcom_smmu.inf", "qcom_thermal.inf", "qcom_ucm.inf", "qcom_ufx.inf", "qcom_urs.inf", "qcom_wlan.inf", "qcom_wwan.inf", "syna_touch.inf", "ti_batt.inf" })
            if (!infs.Any(path => Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"缺少驱动包：{name}");
        if (infs.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != infs.Length)
            throw new InvalidOperationException("驱动 INF 文件名重复，无法唯一验证安装结果。");
        foreach (var inf in infs)
        {
            var text = File.ReadAllText(inf);
            if (Path.GetFileName(inf).Equals("jiiov_fp.inf", StringComparison.OrdinalIgnoreCase))
                foreach (var plugin in new[] { "JfpPanel.dll", "JfpEngine.dll" })
                    if (!text.Contains(plugin, StringComparison.OrdinalIgnoreCase) || Machine(Path.Combine(Path.GetDirectoryName(inf)!, plugin)) != 0xaa64)
                        throw new InvalidOperationException($"指纹驱动缺少 ARM64 WinBio 插件：{plugin}");
            if (!Regex.IsMatch(text, @"\bNTARM64\b", RegexOptions.IgnoreCase)) throw new InvalidOperationException($"驱动不支持 ARM64：{inf}");
            CheckFile(Path.ChangeExtension(inf, ".cat"));
            foreach (Match section in Regex.Matches(text, @"(?ims)^\[SourceDisksFiles[^\]\r\n]*\]\s*\r?\n(.*?)(?=^\[|\z)"))
                foreach (var line in section.Groups[1].Value.Split('\n'))
                {
                    var clean = line.Split(';')[0].Trim();
                    if (clean.Length == 0) continue;
                    var pair = clean.Split('=', 2);
                    if (pair.Length != 2) throw new InvalidOperationException($"驱动文件列表无效：{inf}");
                    var values = pair[1].Split(',');
                    var directory = values.Length > 1 ? values[1].Trim().Trim('"') : "";
                    var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(inf)!, directory, pair[0].Trim().Trim('"')));
                    if (!path.StartsWith(Path.GetDirectoryName(inf)! + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"驱动文件越界：{inf}");
                    CheckFile(path);
                }
        }
        foreach (var sys in files.Where(path => Path.GetExtension(path).Equals(".sys", StringComparison.OrdinalIgnoreCase)))
            if (Machine(sys) != 0xaa64) throw new InvalidOperationException($"驱动不是 ARM64：{sys}");
        return infs;
    }
}
