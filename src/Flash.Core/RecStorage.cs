using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flash.Core;

public sealed record RecDisk
{
    public string Id { get; init; } = "";
    public string Address { get; init; } = "";
    public int Number { get; init; } = -1;
    public bool ReadOnly { get; init; }
    public bool Offline { get; init; }
}

public sealed class RecStorage(string scripts, Action<string>? log = null)
{
    public Task<RecDisk?> StatusAsync() => InvokeAsync("Status", "");

    public Task<RecDisk?> ConnectAsync(string address, string password)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != address || IPAddress.IsLoopback(ip) || ip.GetAddressBytes()[0] is 0 or >= 224)
            throw new InvalidOperationException("请只填写手机显示的 IPv4 地址，不含端口号。");
        if (!Regex.IsMatch(password, @"\A[A-HJ-NP-Z2-9]{16}\z"))
            throw new InvalidOperationException("请填写易刷 REC 磁盘导出页上的 16 位连接密码。");
        return InvokeAsync("Connect", $"{address}\n{password}\n");
    }

    public Task<RecDisk?> OnlineAsync(RecDisk disk) => InvokeAsync("Online", $"{disk.Id}\n{disk.Number}\n");
    public Task<RecDisk?> DisconnectAsync(RecDisk disk) => InvokeAsync("Disconnect", $"{disk.Id}\n{disk.Number}\n");

    async Task<RecDisk?> InvokeAsync(string action, string input)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = Encoding.ASCII,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                    "-File", Path.Combine(scripts, "Rec.ps1"), "-Action", action })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 iSCSI 连接工具。");
        var output = process.StandardOutput.ReadToEndAsync();
        async Task ReadNotices()
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
                if (line.StartsWith("磁盘 ", StringComparison.Ordinal)) log?.Invoke(line);
        }
        var errors = ReadNotices();
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        var result = (await output).Trim();
        await errors;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(result.Length > 0 ? result : "iSCSI 操作失败，请检查管理员权限和 MSiSCSI 服务。");
        var disk = JsonSerializer.Deserialize(result, FlashJson.Default.RecDisk);
        return disk is { Number: >= 0, Id.Length: > 0 } ? disk : null;
    }
}
