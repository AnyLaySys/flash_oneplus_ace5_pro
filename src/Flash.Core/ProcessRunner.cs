using System.Diagnostics;
using System.Text;

namespace Flash.Core;

public sealed record Command(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout, bool Mutating = false);
public sealed record CommandResult(int ExitCode, string Output);
public interface ICommandRunner { Task<CommandResult> RunAsync(Command command, CancellationToken cancellationToken = default); }
public sealed class ProcessRunner(Action<string> log) : ICommandRunner
{
    public async Task<CommandResult> RunAsync(Command command, CancellationToken cancellationToken = default)
    {
        if (command.Mutating && cancellationToken.CanBeCanceled) throw new InvalidOperationException("写入操作不允许强制取消。");
        var start = new ProcessStartInfo(command.FileName)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
          StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in command.Arguments) start.ArgumentList.Add(arg);
        log($"> {Path.GetFileName(command.FileName)} {string.Join(' ', command.Arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}");
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("无法启动工具。");
        var lines = new StringBuilder();
        async Task ReadAsync(StreamReader reader)
        {
            var buffer = new char[1024];
            var line = new StringBuilder();
            var carriageReturn = false;
            int count;
            void Emit()
            { var value = line.ToString(); lock (lines) { lines.AppendLine(value); log(value); } line.Clear(); }
            while ((count = await reader.ReadAsync(buffer)) != 0)
                for (var i = 0; i < count; i++)
                {
                    var value = buffer[i];
                    if (value is '\r' or '\n') { if (value != '\n' || !carriageReturn) Emit(); }
                    else line.Append(value);
                    carriageReturn = value == '\r';
                }
            if (line.Length != 0) Emit();
        }
        var stdout = ReadAsync(process.StandardOutput);
        var stderr = ReadAsync(process.StandardError);
        using var timeout = new CancellationTokenSource(command.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            if (command.Mutating)
            {
                log("写入超过预计时间；继续等待工具结束，请保持连接。");
                await process.WaitForExitAsync();
            }
            else
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
                throw new TimeoutException("读取设备或工具检查超时，请检查连接。", new OperationCanceledException());
            }
        }
        await Task.WhenAll(stdout, stderr);
        return new(process.ExitCode, lines.ToString());
    }
}
