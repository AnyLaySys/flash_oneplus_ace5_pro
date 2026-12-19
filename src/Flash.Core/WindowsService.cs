namespace Flash.Core;

internal sealed record WindowsRequest(string Action, FlashSettings Settings, DiskInfo? Disk, string? PlanXml, TargetVolumes? Targets, string RunDirectory, string PackageRoot, string? CalibrationId);

public sealed class WindowsService(ICommandRunner runner, string scriptRoot, string runDirectory)
{
    public async Task<T> CallAsync<T>(string action, FlashSettings settings, DiskInfo? disk = null,
        string? planXml = null, TargetVolumes? targets = null, bool mutating = false, string? calibrationId = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var request = Path.Combine(runDirectory, $"request-{id}.json");
        var result = Path.Combine(runDirectory, $"result-{id}.json");
        JsonFiles.Write(request, new WindowsRequest(action, settings, disk, planXml, targets, runDirectory, AppContext.BaseDirectory, calibrationId));
        using var requestLock = File.OpenRead(request);
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var command = new Command(powershell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(scriptRoot, "Windows.ps1"), "-RequestPath", request, "-ResultPath", result],
            TimeSpan.FromMinutes(action is "ApplyImage" or "Drivers" ? 180 : 10), mutating);
        var output = await runner.RunAsync(command);
        if (output.ExitCode != 0 || !File.Exists(result)) throw new InvalidOperationException($"{action} 失败，后续步骤已停止。\n{output.Output}");
        return JsonFiles.Read<T>(result);
    }
}

public sealed record DiskList { public DiskInfo[] Disks { get; init; } = []; }
public sealed record ImageInfo { public long ImageBytes { get; init; } }
