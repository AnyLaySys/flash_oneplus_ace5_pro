using System.Security.Cryptography;

namespace Flash.Core;

public sealed class Workflow
{
    public Session Session { get; }
    private readonly ICommandRunner runner;
    private readonly string scripts;
    private static string AppRoot => Path.Combine(AppContext.BaseDirectory, "app");
    private readonly WindowsService windows;
    private readonly Action<string> log;
    private readonly SemaphoreSlim gate = new(1, 1);
    public Workflow(Session session, ICommandRunner runner, string scripts, Action<string> log)
    {
        Session = session; this.runner = runner; this.scripts = scripts; this.log = log;
        Directory.CreateDirectory(session.RunDirectory);
        windows = new(runner, scripts, session.RunDirectory);
    }
    public static void ValidatePayload(FlashSettings settings)
    {
        RuntimeInstaller.ValidateInputs(settings.FirmwareRoot, settings.DriverRoot);
        OfflineApps.Validate(AppRoot);
    }
    public void Save() => JsonFiles.Write(Path.Combine(Session.RunDirectory, "session.json"), Session);
    private void Checkpoint(Stage stage)
    {
        Session.Stage = stage;
        Session.FailedAt = null;
        Session.Error = "";
        Save();
    }
    private async Task Run(Func<Task> action, Stage? writing = null)
    {
        if (!await gate.WaitAsync(0)) throw new InvalidOperationException("已有操作正在执行。");
        try
        {
            if (writing is { } stage) Checkpoint(stage);
            await action();
            Checkpoint(Session.Stage);
        }
        catch (Exception ex)
        { Session.FailedAt = Session.Stage; Session.Error = ex.Message; Save(); throw; }
        finally { gate.Release(); }
    }
    private void Require(params Stage[] stages)
    {
        if (!stages.Contains(Session.Stage)) throw new InvalidOperationException("当前阶段不允许此操作。");
    }
    private async Task<List<FileStream>> LockInputs(bool record)
    {
        var input = new[] { Session.Settings.UefiPath, Session.Settings.BootPath }
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (record) Session.InputHashes.Clear();
        else if (!input.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Session.InputHashes.Keys))
            throw new InvalidOperationException("刷入镜像已变化，请重新检查。");
        var handles = new List<FileStream>();
        try
        {
            foreach (var path in input)
            {
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.SequentialScan);
                handles.Add(file);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file));
                if (record) Session.InputHashes[path] = hash;
                else if (!Session.InputHashes.TryGetValue(path, out var expected) || hash != expected)
                    throw new InvalidOperationException($"刷入镜像已变化：{path}。请重新检查。");
            }
            return handles;
        }
        catch { handles.ForEach(h => h.Dispose()); throw; }
    }
    public static bool CanInstall(Stage stage) => stage is Stage.Partitioned or Stage.Applying or Stage.ImageApplied or Stage.Configuring or
        Stage.BootConfigured or Stage.InstallingFirmware or Stage.FirmwareInstalled or Stage.InstallingDrivers or Stage.InstallingAndroidRecovery or Stage.InstallingApps;
    public static bool CanPrepare(Stage stage) => stage is Stage.New or Stage.Checked or Stage.Flashed;
    public void SelectDisk(DiskInfo disk, IEnumerable<DeviceInfo>? knownDevices = null)
    {
        Require(Stage.New, Stage.Checked, Stage.Flashed);
        var layout = disk.Layout ?? throw new InvalidOperationException("无法读取所选磁盘的 GPT 分区布局。");
        _ = layout.AdjustableBytes;
        var matches = knownDevices?.Where(d => d.Disk.GptId == layout.GptId).ToArray() ?? [];
        var matched = matches.FirstOrDefault(d => File.Exists(d.CapturedBootPath))
            ?? matches.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.ModemBackupPath))
            ?? matches.FirstOrDefault();
        var blockPath = !string.IsNullOrEmpty(matched?.Disk.BlockPath) ? matched.Disk.BlockPath : $"PhysicalDrive{disk.Number}";
        var partitions = layout.Partitions.Select(p => string.IsNullOrEmpty(p.BlockPath)
            ? p with { BlockPath = blockPath.StartsWith("/dev/", StringComparison.Ordinal) ? blockPath + (char.IsDigit(blockPath[^1]) ? "p" : "") + p.Number : $"分区 {p.Number}" }
            : p).ToArray();
        var updatedDisk = layout with { BlockPath = blockPath, Partitions = partitions };
        Session.Device = matched != null
            ? matched with { Disk = updatedDisk }
            : new DeviceInfo(disk.Serial, "PKR110", "", "", updatedDisk, Session.Settings.BluetoothAddress, "大容量存储");
        Session.Settings = Session.Settings with
        {
            UserdataBytes = updatedDisk.Partitions.Single(p => p.Name == "userdata").Size,
            EspBytes = updatedDisk.Partitions.SingleOrDefault(p => p.Name.Equals("esp", StringComparison.OrdinalIgnoreCase))?.Size ?? 260L * 1048576,
            BluetoothAddress = matched is { } && FlashSettings.IsBluetoothAddress(matched.BluetoothAddress)
                ? matched.BluetoothAddress : Session.Settings.BluetoothAddress,
        };
        Session.Plan = null; Save();
    }
    public Task CheckAsync() => Run(async () =>
    {
        Require(Stage.New, Stage.Checked);
        Session.Device = await new AndroidService(runner, Session.Settings, scripts).InspectAsync();
        _ = Session.Device.Disk.AdjustableBytes;
        if (Session.Settings.UserdataBytes <= 0)
            Session.Settings = Session.Settings with { UserdataBytes = Session.Device.Disk.Partitions.Single(p => p.Name == "userdata").Size };
        if (Session.Settings.EspBytes <= 0)
            Session.Settings = Session.Settings with { EspBytes = Session.Device.Disk.Partitions.SingleOrDefault(p => string.Equals(p.Name, "esp", StringComparison.OrdinalIgnoreCase))?.Size ?? 260L * 1048576 };
        Session.Settings.ValidateFlash();
        foreach (var p in Session.Device.Disk.Partitions) log($"{p.Name} · {p.BlockPath} · 分区 {p.Number} · {p.Size} 字节 · GUID {p.Guid}");
        log("检查刷入镜像并计算 SHA-256。");
        var locks = await LockInputs(record: true);
        try
        {
            if (Session.Settings.InstallMode != "Remove" && !string.IsNullOrWhiteSpace(Session.Settings.WimPath))
            {
                Session.Settings.ValidateWim();
                Session.ImageBytes = (await windows.CallAsync<ImageInfo>("Preflight", Session.Settings)).ImageBytes;
            }
            log("通过 ADB 只读备份当前槽位的 Android Boot 和本机基带数据。");
            Session.Device = await new AndroidService(runner, Session.Settings, scripts).CaptureModemAsync(Session.Device, Session.RunDirectory);
            if (FlashSettings.IsBluetoothAddress(Session.Device.BluetoothAddress))
                Session.Settings = Session.Settings with { BluetoothAddress = Session.Device.BluetoothAddress };
            log("Android Boot 和本机基带数据已保存，容量和 SHA-256 校验通过。");
            Session.Stage = Stage.Checked;
            log($"检查通过：{Session.Device.Model} / {Session.Device.Version} / 槽位 {Session.Device.Slot.ToUpperInvariant()}。");
        }
        finally { locks.ForEach(h => h.Dispose()); }
    });
    public async Task FlashAsync()
    {
        Require(Stage.Checked);
        Session.Settings.ValidateFlash();
        _ = ModemBackup.Load(Session.Device ?? throw new InvalidOperationException("没有检查过设备。"));
        if (Session.Settings.InstallMode == "Repartition")
            Session.Device!.Disk.WindowsBytes(Session.Settings.UserdataBytes, Session.Settings.EspBytes, Session.RequiredWindowsBytes);
        await Run(async () =>
        {
            var locks = await LockInputs(record: false);
            try
            {
                await Task.Run(() => AndroidRecovery.StageImage(Session.Settings, Session.Device!, Session.RunDirectory));
                Checkpoint(Stage.Flashing);
                await new AndroidService(runner, Session.Settings, scripts).FlashAsync(Session.Device ?? throw new InvalidOperationException("没有检查过设备。"));
                Session.Stage = Stage.Flashed;
                log("当前槽位刷入完成。等待手机进入大容量存储后刷新磁盘。");
            }
            finally { locks.ForEach(h => h.Dispose()); }
        });
    }
    public async Task<DiskInfo[]> ListDisksAsync()
    {
        DiskInfo[] disks = [];
        await Run(async () => disks = (await windows.CallAsync<DiskList>("ListDisks", Session.Settings)).Disks);
        return disks;
    }
    public async Task<PartitionPreview> PreviewAsync(DiskInfo disk)
    {
        Require(Stage.New, Stage.Checked, Stage.Flashed);
        if (Session.Device == null) SelectDisk(disk);
        if (Session.Device!.Disk.GptId != disk.GptId) throw new InvalidOperationException("所选磁盘与设备记录不符。");
        _ = ModemBackup.Load(Session.Device);
        Session.Plan = null;
        Session.Settings.ValidatePartitionSettings();
        if (Session.Settings.InstallMode != "Remove" && !string.IsNullOrWhiteSpace(Session.Settings.WimPath)) Session.Settings.ValidateWim();
        await Run(async () =>
        {
            var preview = await windows.CallAsync<PartitionPreview>("Preview", Session.Settings, disk);
            if (preview.InstallMode != Session.Settings.InstallMode || preview.Disk.Layout is not { } layout ||
                preview.Disk.GptId != disk.GptId || layout.GptId != disk.GptId || preview.Disk.Number != disk.Number ||
                layout.Partitions.Single(p => p.Name == "userdata").Guid != Session.Device.Disk.Partitions.Single(p => p.Name == "userdata").Guid)
                throw new InvalidOperationException("预览结果与所选磁盘不符，请刷新磁盘。");
            Session.Plan = preview;
            Session.ImageBytes = Session.Plan.ImageBytes;
            Session.Stage = Stage.Flashed;
        });
        return Session.Plan!;
    }
    public async Task PrepareAsync()
    {
        Require(Stage.Flashed);
        var plan = Session.Plan ?? throw new InvalidOperationException("请先检查目标磁盘。");
        RequireModemBackup();
        if (plan.InstallMode != Session.Settings.InstallMode) throw new InvalidOperationException("操作已变更，请重新预览。");
        await Run(async () =>
        {
            PayloadFiles.CheckFile(Path.Combine(scripts, AndroidRecovery.ScriptName));
            Session.AndroidBootHash = await Task.Run(() =>
            {
                AndroidRecovery.StageImage(Session.Settings, Session.Device!, Session.RunDirectory);
                return AndroidRecovery.HashImage(Path.Combine(Session.RunDirectory, AndroidRecovery.ImageName));
            });
            if (plan.InstallMode != "Remove") await Task.Run(() => ValidatePayload(Session.Settings));
            Checkpoint(Stage.Partitioning);
            if (plan.InstallMode == "Remove")
            {
                var disk = await windows.CallAsync<DiskInfo>("Remove", Session.Settings, plan.Disk, plan.PlanXml, mutating: true);
                if (disk.GptId != plan.Disk.GptId || disk.Layout is not { } layout ||
                    layout.Partitions.Any(p => p.Name is "als" || p.Name.Equals("esp", StringComparison.OrdinalIgnoreCase)) ||
                    layout.Partitions.Single(p => p.Name == "userdata").Size != plan.UserdataBytes)
                    throw new InvalidOperationException("未能确认恢复后的分区布局。");
                Session.Device = Session.Device! with { Disk = layout with { BlockPath = Session.Device.Disk.BlockPath } };
                Session.Targets = null;
                Session.Stage = Stage.Removed;
                log($"已删除 als 和 esp。userdata 分区已扩大。Android Boot 备份：{Path.Combine(Session.RunDirectory, AndroidRecovery.ImageName)}");
                return;
            }
            Session.Targets = await windows.CallAsync<TargetVolumes>(plan.InstallMode == "Existing" ? "ReadTargets" : "Partition", Session.Settings, planXml: plan.PlanXml, mutating: true);
            Session.Stage = Stage.Partitioned;
            log($"目标卷准备完成：Windows {Session.Targets.WindowsRoot}，EFI {Session.Targets.EspRoot}。");
        });
    }

    public async Task InstallAsync(RecDeployment? local = null, RecDeployment? display = null)
    {
        if (Session.Plan?.InstallMode == "Remove" || !CanInstall(Session.Stage))
        {
            throw new InvalidOperationException("当前阶段不能安装 Windows。");
        }
        RequireModemBackup();
        string recoveryImage = Path.Combine(Session.RunDirectory, AndroidRecovery.ImageName);
        PayloadFiles.CheckFile(recoveryImage);
        PayloadFiles.CheckFile(Path.Combine(scripts, AndroidRecovery.ScriptName));
        if (await Task.Run(() => AndroidRecovery.HashImage(recoveryImage)) != Session.AndroidBootHash)
        {
            throw new InvalidOperationException("暂存的 Android boot 镜像已变化，请重新准备目标卷。");
        }
        if (local == null && display != null)
            await display.FollowAsync(log);
        display ??= local;
        if (Session.Stage is Stage.Partitioned or Stage.Applying)
        {
            if (local == null)
                await InstallStep(display, 1, "正在部署系统镜像",
                    "ApplyImage", Stage.Applying, Stage.ImageApplied, "Windows WIM 部署完成。");
            else await Run(async () =>
            {
                var plan = Session.Plan ?? throw new InvalidOperationException("没有分区记录。");
                Session.Settings.ValidateWim();
                var volumes = await windows.CallAsync<TargetVolumes>("ReadTargets", Session.Settings, planXml: plan.PlanXml, mutating: true);
                await local.ApplyAsync(scripts, Session.Settings, plan, volumes,
                    () => windows.CallAsync<TargetVolumes>("PrepareAls", Session.Settings, planXml: plan.PlanXml, targets: volumes, mutating: true),
                    () => Checkpoint(Stage.ImageApplied), log);
                var restored = await windows.CallAsync<TargetVolumes>("ReadTargets", Session.Settings, planXml: plan.PlanXml, mutating: true);
                if (restored.WindowsGuid != volumes.WindowsGuid || restored.EspGuid != volumes.EspGuid)
                    throw new IOException("重连后分区身份已变化。");
                Session.Targets = restored;
            }, Stage.Applying);
        }
        if (Session.Stage is Stage.ImageApplied or Stage.Configuring)
            await InstallStep(display, 3, "正在创建 Windows 系统引导项",
                "ConfigureBoot", Stage.Configuring, Stage.BootConfigured, "系统还原已禁用，BCD 配置完成。");
        if (Session.Stage is Stage.BootConfigured or Stage.InstallingFirmware)
            await InstallStep(display, 4, "正在安装固件",
                "Firmware", Stage.InstallingFirmware, Stage.FirmwareInstalled, "固件与蓝牙地址安装完成。");
        if (Session.Stage is Stage.FirmwareInstalled or Stage.InstallingDrivers)
            await InstallStep(display, 5, "正在安装驱动",
                "Drivers", Stage.InstallingDrivers, Stage.InstallingAndroidRecovery, "驱动已离线入库，首次登录时将完成指纹与虚拟化设备绑定检查。");
        if (Session.Stage == Stage.InstallingAndroidRecovery)
            await InstallStep(display, 6, "正在复制 Android 启动映像到 als 分区",
                "AndroidRecovery", Stage.InstallingAndroidRecovery, Stage.InstallingApps, "已将 Android boot 镜像放到目标盘根目录。");
        if (Session.Stage == Stage.InstallingApps)
            await InstallStep(display, 7, "正在安装应用",
                "Apps", Stage.InstallingApps, Stage.Complete, "电池、通信、仿真、息屏和 USB 应用已离线安装，快捷方式已加入所有用户的开始菜单，回安卓.cmd 已写入公用桌面，电池应用登录自启已设置。");
    }

    public async Task<bool> DisconnectInstalledDiskAsync()
    {
        Require(Stage.Complete);
        var plan = Session.Plan ?? throw new InvalidOperationException("缺少安装记录。");
        var target = Session.Targets ?? throw new InvalidOperationException("缺少安装卷记录。");
        var disk = await windows.CallAsync<RecDisk>("InstalledDisk", Session.Settings, planXml: plan.PlanXml, targets: target);
        if (disk.Number < 0) return false;
        log($"正在将无线磁盘 {disk.Number} 脱机并断开 iSCSI 会话。");
        await new RecStorage(scripts, log).DisconnectAsync(disk);
        return true;
    }

    private void RequireModemBackup()
    {
        var device = Session.Device ?? throw new InvalidOperationException("没有检查过设备。");
        if (Session.Plan?.Disk.GptId != device.Disk.GptId) throw new InvalidOperationException("目标磁盘与本机基带数据不符。");
        _ = ModemBackup.Load(device);
    }
    private Task InstallStep(RecDeployment? display, byte step, string title, string action, Stage writing,
        Stage completed, string message) => Run(async () =>
    {
        if (display != null) await display.ShowAsync(step, title);
        log(action switch { "ApplyImage" => "开始格式化 als 并部署 Windows 镜像。", "ConfigureBoot" => "开始禁用系统还原并配置 BCD。",
            "Firmware" => "开始安装固件与蓝牙地址。", "Drivers" => "开始通过 DISM 安装全部驱动。",
            "AndroidRecovery" => "开始复制 Android 回刷镜像。", _ => "开始离线安装电池、通信、息屏、仿真和 USB 应用。" });
        if (action == "ApplyImage") Session.Settings.ValidateWim();
        else if (action == "Drivers") PayloadFiles.CheckDrivers(Session.Settings.DriverRoot);
        var plan = Session.Plan ?? throw new InvalidOperationException("没有分区记录。");
        Task<TargetVolumes> ReadTargets() => windows.CallAsync<TargetVolumes>("ReadTargets", Session.Settings, planXml: plan.PlanXml, mutating: true);
        Session.Targets = await ReadTargets();
        if (action == "Firmware")
        {
            await Task.Run(() => new RuntimeInstaller(log).Install(Session.Settings.FirmwareRoot, Session.Settings.DriverRoot,
                Path.Combine(Session.Targets.WindowsRoot, "Windows"), Session.Settings.BluetoothAddress));
            Session.Targets = await ReadTargets();
            ModemBackup.Install(Session.Device!, Session.Targets.WindowsRoot);
            log("本机 NV、EFS、射频校准和授权已写入目标 Windows，并通过校验。");
        }
        else if (action == "AndroidRecovery")
            await Task.Run(() => AndroidRecovery.Install(Session.RunDirectory, Session.Device!, Session.Targets, Session.AndroidBootHash));
        else if (action == "Apps")
            await Task.Run(() => OfflineApps.Install(AppRoot, Session.Targets.WindowsRoot,
                path => AndroidRecovery.InstallScript(scripts, Session.Device!, Session.Targets, Session.AndroidBootHash, path)));
        else Session.Targets = await windows.CallAsync<TargetVolumes>(action, Session.Settings, planXml: plan.PlanXml, targets: Session.Targets, mutating: true,
            calibrationId: action == "Drivers" ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Session.Device!.Serial))) : null);
        if (action is "Apps" or "AndroidRecovery" or "Firmware")
        {
            var actual = await ReadTargets();
            if (actual != Session.Targets) throw new InvalidOperationException("安装期间目标卷已变化，已停止。");
        }
        Session.Stage = completed;
        log(message);
    }, writing);
}
