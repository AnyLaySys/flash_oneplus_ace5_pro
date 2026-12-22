using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Flash.Core;

public sealed class RecDeployment(RecDisk disk, string password, Action<RecDisk?> changed) : IDisposable
{
    private static async Task<bool> ExpectAsync(NetworkStream stream, string expected, int minutes)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        var message = new byte[1024];
        for (var i = 0; i < message.Length; i++)
        {
            await stream.ReadExactlyAsync(message.AsMemory(i, 1), timer.Token);
            if (message[i] != 10) continue;
            var line = Encoding.UTF8.GetString(message, 0, i);
            if (line == expected) return true;
            if (expected == "DONE" && line == "OFFLINE") return false;
            var fields = line.Split(' ', 4);
            var reason = fields.Length >= 3 ? fields[1] switch
            {
                "TRANSFER" => "八路传输中断，未开始格式化。",
                "RAM" => "EFR 可用内存不足，无法暂存 WIM。",
                "OPEN" => "wimlib 无法打开镜像。",
                "INDEX" => "所选索引不存在或不是 ARM64 Windows。",
                "DISK" => "EFR 未能完成磁盘接管，请确认已刷入配套的 boot.img。",
                "SESSION" => "EFR 等待原 iSCSI 会话释放超时。",
                "TEARDOWN" => "EFR 未能移除原 iSCSI 导出。",
                "LUN0" => "EFR 未能唯一识别可用的 UFS LUN 0。",
                "CLAIM" => "UFS LUN 0 未能独占打开，请检查挂载及其他磁盘使用。",
                "RESCAN" => "EFR 刷新块缓存或重读分区表失败。",
                "GPT_HEADER" => "EFI 分区表头或逻辑扇区异常。",
                "DISK_GUID" => "LUN 0 的磁盘 GUID 与安装计划不符。",
                "GPT_TABLE" => "EFR 读取 GPT 分区项失败。",
                "ALS_GUID" => "als 分区类型、唯一性或 GUID 与安装计划不符。",
                "ALS_RANGE" => "未找到 als，或分区范围和计划不符。",
                "ALS_NODE" => "als 设备节点未就绪或起始位置异常。",
                "ALS_OPEN" => "无法独占打开 als，或设备号、容量不符。",
                "HEADER" => "部署协议不匹配，请刷入配套的新版 boot.img。",
                "FORMAT" => "EFR 快速格式化 als 失败。",
                "APPLY" => "wimlib 展开失败。",
                "SYNC" => "EFR 同步 als 失败。",
                _ => "EFR 部署失败。"
            } : "EFR 响应异常。";
            if (fields.Length >= 3 && int.TryParse(fields[2], out var code)) reason += $" ({code})";
            if (fields.Length == 4 && !string.IsNullOrWhiteSpace(fields[3]))
                reason += " " + fields[3].Trim();
            throw new IOException(reason);
        }
        throw new IOException("EFR 响应过长。");
    }

    private TcpClient? client;
    private Action<string>? report;
    private bool following;
    private readonly byte[] restartProof = new byte[64];

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(restartProof);
        following = false;
        client?.Dispose();
        client = null;
    }

    private async Task<NetworkStream> ConnectAsync(Action<string> log)
    {
        report = log;
        client = new TcpClient(AddressFamily.InterNetwork);
        using var connecting = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await client.ConnectAsync(IPAddress.Parse(disk.Address), 3261, connecting.Token); }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            throw new IOException("无法连接 EFR 的 TCP 3261 端口，请更新 EFR 或取消勾选「EFR 加速安装」。", ex);
        }
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        return client.GetStream();
    }

    internal async Task FollowAsync(Action<string> log)
    {
        try
        {
            var stream = await ConnectAsync(log);
            var packet = new byte[97];
            "EFRSTAT1"u8.CopyTo(packet.AsSpan(32));
            await AuthenticateAsync(stream, packet, null, log);
            following = true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            Dispose();
            log($"EFR 阶段同步不可用，安装继续。{ex.Message}");
        }
    }

    public Task ShowAsync(byte stage, string title) => SendAsync(stage, Encoding.UTF8.GetBytes(title));

    public Task<bool> RestartAsync() => SendAsync(12, restartProof);

    private async Task<bool> SendAsync(byte stage, byte[] payload)
    {
        if (!following || client == null) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(stage == 12 ? 15 : 4));
            var stream = client.GetStream();
            byte[] frame = [stage, (byte)payload.Length, .. payload];
            await stream.WriteAsync(frame, timeout.Token);
            await stream.ReadExactlyAsync(frame.AsMemory(0, 1), timeout.Token);
            if (frame[0] != stage) throw new IOException("EFR 阶段确认不匹配。");
            if (stage >= 9) Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            Dispose();
            report?.Invoke($"EFR 阶段同步已中断，请以电脑端进度为准。{ex.Message}");
            return false;
        }
    }

    private async Task UploadAsync(FlashSettings settings, PartitionPreview plan, TargetVolumes volumes,
        FileStream file, NetworkStream stream, Action<string> log)
    {
        var packet = new byte[97];
        "EFRWIM09"u8.CopyTo(packet.AsSpan(32));
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(40), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(48), settings.ImageIndex);
        Guid.Parse(plan.Disk.GptId).TryWriteBytes(packet.AsSpan(52));
        Guid.Parse(volumes.WindowsGuid).TryWriteBytes(packet.AsSpan(68));
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(88), plan.WindowsBytes);
        await AuthenticateAsync(stream, packet, file, log);
    }

    private async Task AuthenticateAsync(NetworkStream stream, byte[] packet, FileStream? file, Action<string> log)
    {
        using var auth = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await stream.ReadExactlyAsync(packet.AsMemory(0, 32), auth.Token);
        packet[96] = 1;
        var key = Encoding.ASCII.GetBytes(password);
        try
        {
            await stream.WriteAsync(packet.AsMemory(32, 64), auth.Token);
            await stream.WriteAsync(HMACSHA512.HashData(key, packet), auth.Token);
            var proof = new byte[64];
            try { await stream.ReadExactlyAsync(proof, auth.Token); }
            catch (EndOfStreamException ex) { throw new IOException("EFR 连接认证失败，请核对手机当前的连接密码。", ex); }
            packet[96] = 2;
            if (!CryptographicOperations.FixedTimeEquals(proof, HMACSHA512.HashData(key, packet)))
                throw new IOException("EFR 连接认证失败，请重新连接。");
            packet[96] = 12;
            HMACSHA512.HashData(key, packet, restartProof);
            if (file == null) return;
            await ExpectAsync(stream, "SEND8", 1);
            await SendParallelAsync(file, stream, key, packet, log);
        }
        finally { CryptographicOperations.ZeroMemory(key); }

    }

    private const int Lanes = 8;
    private const int BlockSize = 8 * 1024 * 1024;

    private async Task SendParallelAsync(FileStream file, NetworkStream control, byte[] key, byte[] packet, Action<string> log)
    {
        using var stop = new CancellationTokenSource();
        var streams = new NetworkStream[Lanes];
        var clients = new TcpClient?[Lanes];
        streams[0] = control;
        var endpoint = (IPEndPoint)control.Socket.RemoteEndPoint!;
        var tasks = new Task[Lanes];
        long length = file.Length;
        long sent = 0;
        int last = 0;
        var progress = new object();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        async Task Join(int lane)
        {
            var client = clients[lane] = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(endpoint.Address, endpoint.Port, stop.Token).ConfigureAwait(false);
            var hello = new byte[65];
            hello[0] = (byte)lane;
            var challenge = (byte[])packet.Clone();
            challenge[96] = (byte)(2 + lane);
            HMACSHA512.HashData(key, challenge, hello.AsSpan(1));
            var stream = streams[lane] = client.GetStream();
            await stream.WriteAsync(hello, stop.Token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(hello);
        }
        async Task Send(int lane)
        {
            try
            {
                var stream = streams[lane];
                var socket = stream.Socket;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var info = new byte[96];
                var version = new byte[4];
                long offset = length * lane / Lanes, end = length * (lane + 1) / Lanes;
                var current = GC.AllocateUninitializedArray<byte>(BlockSize);
                var next = GC.AllocateUninitializedArray<byte>(BlockSize);
                long mark = clock.ElapsedMilliseconds, bytes = 0, samples = 0, rtt = 0;
                uint retrans = 0;
                bool stats = true;
                async ValueTask<int> Read(byte[] buffer, long start)
                {
                    int count = (int)Math.Min(buffer.Length, end - start);
                    int read = 0;
                    while (read < count)
                    {
                        int n = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer.AsMemory(read, count - read),
                            start + read, timeout.Token).ConfigureAwait(false);
                        if (n == 0) throw new EndOfStreamException("WIM 读取中断。");
                        read += n;
                    }
                    return count;
                }
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                int size = await Read(current, offset).ConfigureAwait(false);
                while (size > 0)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(90));
                    int written = size;
                    offset += size;
                    var prefetch = Read(next, offset);
                    try { await stream.WriteAsync(current.AsMemory(0, size), timeout.Token).ConfigureAwait(false); }
                    finally { size = await prefetch.ConfigureAwait(false); }
                    (current, next) = (next, current);
                    long now = clock.ElapsedMilliseconds;
                    long total = offset - length * lane / Lanes;
                    if (stats && (now - mark >= 1000 || offset == end))
                    {
                        try
                        {
                            int n = socket.IOControl(unchecked((int)0xD8000027), version, info);
                            if (n < 72) stats = false;
                            else
                            {
                                uint us = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(20));
                                retrans = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(68));
                                rtt += us;
                                samples++;
                                long bdp = (long)((total - bytes) * (double)us / (1000 * Math.Max(1, now - mark)));
                                int wanted = (int)Math.Clamp(4 * bdp, 1024 * 1024, BlockSize);
                                if (socket.SendBufferSize < wanted) socket.SendBufferSize = wanted;
                            }
                        }
                        catch (SocketException) { stats = false; }
                        mark = now;
                        bytes = total;
                    }
                    lock (progress)
                    {
                        sent += written;
                        int percent = (int)(100.0 * sent / length);
                        if (percent > last)
                        {
                            last = percent;
                            log($"[{percent}%]");
                        }
                    }
                }
                if (samples > 0)
                    log($"TCP {lane + 1} · 平均 RTT {rtt / (1000.0 * samples):F2} ms · 重传 {retrans:N0} 字节");
            }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        try
        {
            stop.CancelAfter(TimeSpan.FromSeconds(20));
            await Task.WhenAll(Enumerable.Range(1, Lanes - 1).Select(Join)).ConfigureAwait(false);
            await ExpectAsync(control, "GO", 1).ConfigureAwait(false);
            stop.CancelAfter(Timeout.Infinite);
            log("八路 TCP 已连接，正在发送 WIM。");
            clock.Restart();
            for (int i = 0; i < Lanes; i++)
            {
                int lane = i;
                tasks[i] = Task.Run(() => Send(lane));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            await ExpectAsync(control, "READY", 3).ConfigureAwait(false);
            clock.Stop();
            log($"WIM 接收并打开完成 · {clock.Elapsed.TotalSeconds:F2} 秒 · {length / 1e6 / clock.Elapsed.TotalSeconds:F1} MB/s");
        }
        finally
        {
            foreach (var client in clients) client?.Dispose();
        }
    }

    internal async Task ApplyAsync(string scripts, FlashSettings settings, PartitionPreview plan,
        TargetVolumes volumes, Func<Task> prepare, Action applied, Action<string> log)
    {
        var storage = new RecStorage(scripts, log);
        if (disk.ReadOnly || disk.Offline || disk.Number != plan.Disk.Number ||
            plan.Disk.Serial.Trim() != "ACE5PRO000000001" || await storage.StatusAsync() != disk)
            throw new IOException("无线磁盘身份已变化，请刷新后重试。");
        var stream = await ConnectAsync(log);
        using (var file = new FileStream(settings.WimPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1, FileOptions.Asynchronous | FileOptions.RandomAccess))
        {
            await UploadAsync(settings, plan, volumes, file, stream, log);
            if (await storage.StatusAsync() != disk) throw new IOException("无线会话已变化，已取消格式化。");
            log("EFR 已打开镜像，正在准备断开无线磁盘。");
            await prepare();
        }
        await storage.DisconnectAsync(disk);
        changed(null);
        log("已断开 iSCSI，EFR 正在接管并格式化 als，随后将本地展开 Windows。实时进度和写入速度见手机。");
        await stream.WriteAsync("LOCAL"u8.ToArray());
        bool exported = await ExpectAsync(stream, "DONE", 180);
        applied();
        if (!exported)
            throw new IOException("Windows 已展开，请在 EFR 重新开启读写部署，再连接无线磁盘并继续安装。");
        following = true;
        await ShowAsync(2, "正在重连磁盘");
        log("EFR 已完成本地部署，正在恢复 iSCSI。");
        RecDisk restored;
        try
        {
            restored = await storage.ConnectAsync(disk.Address, password) ?? throw new IOException("未识别到无线磁盘。");
        }
        catch (Exception ex)
        {
            throw new IOException("Windows 已展开，请重新连接无线磁盘后继续安装。" + ex.Message, ex);
        }
        if (restored.ReadOnly) throw new IOException("重连后磁盘为只读，已停止。");
        if (restored.Offline)
            restored = await storage.OnlineAsync(restored) ?? throw new IOException("无线磁盘未能联机。");
        changed(restored);
    }
}
