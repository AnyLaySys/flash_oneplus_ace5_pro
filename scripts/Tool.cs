using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

public static class FlashTool
{
    static readonly Stream standardOutput = Console.OpenStandardOutput();
    public static string Quote(string value)
    {
        return "\"" + Regex.Replace(Regex.Replace(value, "(\\\\*)\"", "$1$1\\\""), "(\\\\+)$", "$1$1") + "\"";
    }

    public static string Display(string value)
    {
        return value.Length != 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? value : Quote(value);
    }

    internal static async Task Drain(StreamReader reader, StringBuilder output, bool terminal = false)
    {
        var buffer = new char[1024];
        var line = new StringBuilder();
        bool carriageReturn = false;
        var screen = terminal ? new ConsoleOutput(value => Emit(output, value)) : null;
        int count;
        while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
        {
            if (screen != null) { screen.Read(buffer, count); continue; }
            for (int i = 0; i < count; i++)
            {
                char value = buffer[i];
                if (value == '\r' || value == '\n')
                {
                    if (value != '\n' || !carriageReturn)
                    {
                        Emit(output, line.ToString());
                        line.Clear();
                    }
                }
                else line.Append(value);
                carriageReturn = value == '\r';
            }
        }
        if (screen != null) screen.Flush();
        if (line.Length != 0) Emit(output, line.ToString());
    }

    static void Emit(StringBuilder output, string line)
    {
        lock (output)
        {
            output.AppendLine(line);
            var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            standardOutput.Write(bytes, 0, bytes.Length);
            standardOutput.Flush();
        }
    }

    internal static string Result(string executable, int code, StringBuilder output)
    {
        if (code != 0) throw new InvalidOperationException(Path.GetFileName(executable) + " failed (exit " + code + "): " + output);
        return output.ToString();
    }

    public static string Run(string executable, string[] arguments)
    {
        var quoted = string.Join(" ", Array.ConvertAll(arguments, Display));
        if (Array.Exists(arguments, value => value.Equals("/Apply-Image", StringComparison.OrdinalIgnoreCase) || value.Equals("/Add-Driver", StringComparison.OrdinalIgnoreCase)))
            return FlashConsole.Run(executable, quoted);
        var encoding = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        var start = new ProcessStartInfo(executable, quoted) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = encoding, StandardErrorEncoding = encoding
        };
        using (var process = new Process { StartInfo = start })
        {
            if (!process.Start()) throw new InvalidOperationException("无法启动工具。");
            var output = new StringBuilder();
            var stdout = Drain(process.StandardOutput, output);
            var stderr = Drain(process.StandardError, output);
            process.WaitForExit();
            Task.WaitAll(stdout, stderr);
            return Result(executable, process.ExitCode, output);
        }
    }
}
