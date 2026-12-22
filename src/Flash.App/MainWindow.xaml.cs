using Flash.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Concurrent;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Microsoft.Windows.Storage.Pickers;

namespace Flash.App;

public sealed partial class MainWindow : Window
{
    const long MiB = 1L << 20, GiB = 1L << 30;
    static readonly string Home = AppContext.BaseDirectory;
    static readonly string Runs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flash", "runs");
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly ConcurrentQueue<string> pending = new();
    readonly Session session = new() { RunDirectory = Path.Combine(Runs, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}") };
    readonly Workflow flow;
    DiskInfo[] disks = [];
    bool busy, ready;
    RecDisk? rec;
    string lastAddress = "";
    string? recPassword;
    bool localApplying;
    bool Wireless => rec != null && Selected?.Number == rec.Number;
    string FinishHint = "Windows 已安装，正在检查目标磁盘。";
    FlashSettings Settings { get => session.Settings; set => session.Settings = value; }
    string ActionMode => ExistingMode.IsChecked == true ? "Existing" : RemoveMode.IsChecked == true ? "Remove" : "Repartition";
    string Scripts => Path.Combine(session.RunDirectory, "scripts");
    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);
    DiskInfo? Selected => DiskBox.SelectedIndex < 0 ? null : disks[DiskBox.SelectedIndex];
    static string Units(long bytes, long unit = GiB) => (bytes / (decimal)unit).ToString("0.##");
    static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    public MainWindow()
    {
        InitializeComponent();
        Title = "易刷";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(1180 * scale), area.Width);
        var height = Math.Min((int)(885 * scale), area.Height);
        AppWindow.MoveAndResize(new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(width, (int)(530 * scale));
            presenter.PreferredMinimumHeight = Math.Min(height, (int)(520 * scale));
        }
        flow = new(session, new ProcessRunner(Write), Scripts, Write);
        AppWindow.Closing += (_, e) => e.Cancel = busy;
        timer.Tick += (_, _) => Flush();
        timer.Start();
        Closed += (_, _) =>
        {
            timer.Stop();
            while (!pending.IsEmpty) Flush();
            foreach (var stream in resources)
            {
                stream.Dispose();
                File.Delete(stream.Name);
            }
            if (Directory.Exists(Scripts) && !Directory.EnumerateFileSystemEntries(Scripts).Any()) Directory.Delete(Scripts);
        };
    }

    readonly List<FileStream> resources = [];

    void LoadScripts()
    {
        Directory.CreateDirectory(Scripts);
        var assembly = typeof(MainWindow).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("scripts/", StringComparison.Ordinal)))
        {
            using var source = assembly.GetManifestResourceStream(name)!;
            var path = Path.Combine(Scripts, Path.GetFileName(name));
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) source.CopyTo(output);
            var file = File.OpenRead(path);
            resources.Add(file);
            source.Position = 0;
            if (!System.Security.Cryptography.SHA256.HashData(source).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(file)))
                throw new InvalidDataException("脚本校验失败：" + name);
        }
        if (resources.Count == 0) throw new InvalidDataException("未找到内置脚本。");
    }

    void ResizeLayout(object sender, SizeChangedEventArgs args)
    {
        bool narrow = args.NewSize.Width < 950;
        MainScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        LeftScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        RightWidth.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(RightColumn, narrow ? 0 : 1);
        Grid.SetRow(RightColumn, narrow ? 1 : 0);
        RightColumn.Height = narrow ? 520 : double.NaN;
        RightColumn.Margin = narrow ? new Thickness(0,14,0,0) : new Thickness(16,0,0,0);
        StepRow.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        var showArt = !narrow || args.NewSize.Width >= 660;
        Art.Visibility = showArt ? Visibility.Visible : Visibility.Collapsed;
        Description.Margin = new Thickness(0,0,showArt ? 120 : 0,0);
    }
    private void ToggleBoot_Click(object sender, RoutedEventArgs args) =>
        BootFields.Visibility = BootFields.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (ready) return;
        DeviceMessage.Text = "连接已 root 的 Android 并授权 ADB，备份当前槽位的 Boot 和本机基带。已有备份时可直接刷新磁盘。";
        try
        {
            LoadScripts();
            Settings = JsonFiles.Read<FlashSettings>(Path.Combine(Home, "config.json")).Resolve(Home);
            UefiBox.Text = Settings.UefiPath;
            BootBox.Text = Settings.BootPath;
            WimBox.Text = Settings.WimPath;
            IndexBox.Text = Settings.ImageIndex.ToString();
            AndroidBootBox.Text = Settings.AndroidBootPath;
            (Settings.InstallMode switch { "Existing" => ExistingMode, "Remove" => RemoveMode, _ => RepartitionMode }).IsChecked = true;
            Fill();
            ready = true;
            Update();
            StartMotion();
            var detector = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            detector.Tick += async (_, _) =>
            {
                detector.Stop();
                await Detect();
                if (session.Stage == Stage.New && !closed) detector.Start();
            };
            Closed += (_, _) => { closed = true; detector.Stop(); };
            await Detect();
            if (!closed) detector.Start();
        }
        catch (Exception ex) { Root.IsHitTestVisible = false; ActionHint.Text = ex.Message; Write(ex.Message); }
    }

    bool closed;
    bool CanDetect => !closed && !busy && session.Stage == Stage.New;
    async Task Detect()
    {
        if (!CanDetect) return;
        try
        {
            var android = new AndroidService(new ProcessRunner(_ => { }), Settings, Scripts);
            var (transport, props) = await android.ReadPropertiesAsync();
            if (CanDetect)
                ShowDevice(AndroidService.MatchModel(props), AndroidService.BuildVersion(props), AndroidService.ParseSlot(props.GetValueOrDefault("ro.boot.slot_suffix", "")), transport);
        }
        catch (Exception)
        {
            if (!CanDetect) return;
            if (DeviceFields.Visibility == Visibility.Visible) Reveal(Description);
            DeviceText.Text = "连接一加 Ace 5 Pro";
            DeviceMessage.Visibility = Visibility.Visible;
            DeviceFields.Visibility = Visibility.Collapsed;
        }
    }

    void ShowDevice(string model, string version, string slot, string transport)
    {
        DeviceText.Text = $"一加 Ace 5 Pro（{model}）";
        var fields = string.Join("  ·  ", new[] { transport, version, slot.Length == 0 ? "" : "槽位 " + slot.ToUpperInvariant() }.Where(v => v.Length > 0));
        if (DeviceFields.Visibility != Visibility.Visible || fields != DeviceFields.Text) Reveal(Description);
        DeviceFields.Text = fields;
        DeviceFields.Visibility = Visibility.Visible;
        DeviceMessage.Visibility = Visibility.Collapsed;
    }

    void Write(string line) => pending.Enqueue(line);

    Stage? lastProgressStage;

    void Flush()
    {
        if (pending.IsEmpty) return;
        List<string> batch = [];
        while (batch.Count < 100 && pending.TryDequeue(out var line))
        {
            if (CommandProgress.TryParse(line, out var percent))
            {
                lastProgressStage = session.Stage;
                InstallProgressBar.IsIndeterminate = false;
                InstallProgressBar.Value = percent;
                InstallProgressText.Text = $"{(localApplying && session.Stage == Stage.Applying ? "发送 WIM" : StageLabel)} · {percent:0.#}%";
                continue;
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (localApplying && session.Stage == Stage.Applying && line.StartsWith("EFR 已打开镜像", StringComparison.Ordinal))
            {
                InstallProgressBar.IsIndeterminate = true;
                InstallProgressText.Text = "EFR 加速安装";
            }
            if (InstallProgressPanel.Visibility == Visibility.Visible && lastProgressStage != session.Stage)
            {
                lastProgressStage = session.Stage;
                InstallProgressBar.IsIndeterminate = true;
                InstallProgressText.Text = StageLabel;
                Reveal(InstallProgressText);
            }
            batch.Add(line);
        }
        if (batch.Count == 0) return;
        if (EmptyLog.Visibility == Visibility.Visible)
        {
            EmptyLog.Visibility = Visibility.Collapsed;
            Reveal(LogBox);
        }
        foreach (var chunk in batch.Chunk(8))
        {
            LogBox.Items.Add(string.Join(Environment.NewLine, chunk));
        }
        try { File.AppendAllLines(Path.Combine(session.RunDirectory, "operations.log"), batch); }
        catch (IOException ex) { LogBox.Items.Add(ex.Message); }
    }

    void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        LogBox.Items.Clear();
        EmptyLog.Visibility = Visibility.Visible;
    }

    void Fill()
    {
        UserdataBox.Text = Settings.UserdataBytes > 0 ? Units(Settings.UserdataBytes) : "";
        EspBox.Text = Settings.EspBytes > 0 ? Units(Settings.EspBytes, MiB) : "";
        BluetoothBox.Text = Settings.BluetoothAddress;
        if (session.Device is not { } d) return;
        ShowDevice(d.Model, d.Version, d.Slot, Selected == null ? d.AdbTransport : Wireless ? "WLAN · iSCSI" : "大容量存储");
        ActualLayoutText.Text = $"{d.Disk.BlockPath} · {Units(d.Disk.Size)} GiB\n" +
            string.Join("\n", d.Disk.Partitions.Select(p => $"{p.Number} · {p.Name} · {Units(p.Size, MiB)} MiB")) + $"\nGPT {d.Disk.GptId}";
    }

    static long Bytes(string text, long unit, long original)
    {
        if (text == Units(original, unit)) return original;
        if (!decimal.TryParse(text, out var number) || number <= 0) throw new InvalidOperationException("请输入有效容量。");
        return checked((long)Math.Round(number * unit / 4096) * 4096);
    }

    FlashSettings Read(bool sizes = true) => (Settings with
    {
        InstallMode = ActionMode, UefiPath = UefiBox.Text.Trim(), BootPath = BootBox.Text.Trim(),
        AndroidBootPath = AndroidBootBox.Text.Trim(), WimPath = ActionMode == "Remove" ? "" : WimBox.Text.Trim(),
        ImageIndex = int.TryParse(IndexBox.Text, out var index) ? index : 0,
        BluetoothAddress = BluetoothBox.Text.Trim(),
        UserdataBytes = sizes && ActionMode == "Repartition" ? Bytes(UserdataBox.Text, GiB, Settings.UserdataBytes) : Settings.UserdataBytes,
        EspBytes = sizes && ActionMode == "Repartition" ? Bytes(EspBox.Text, MiB, Settings.EspBytes) : Settings.EspBytes
    }).Resolve(Home);

    string StageLabel => session.Stage switch
    {
        Stage.Applying => "部署镜像", Stage.Configuring => "配置启动", Stage.InstallingFirmware => "安装固件",
        Stage.InstallingDrivers => "安装驱动", Stage.InstallingAndroidRecovery => "写入回刷镜像",
        Stage.InstallingApps => "安装应用", Stage.Partitioning => "正在写入分区", Stage.Flashing => "正在刷入启动镜像",
        Stage.Complete => "安装完成", _ => "正在处理，请保持连接"
    };

    void Update()
    {
        if (!ready) return;
        var previousTitle = PageTitle.Text;
        var previousHint = ActionHint.Text;
        var stage = session.Stage;
        var editable = !busy && Workflow.CanPrepare(stage);
        var remove = ActionMode == "Remove";
        var existing = ActionMode == "Existing";
        var disk = Selected != null;
        var backup = File.Exists(session.Device?.ModemBackupPath);
        var captured = File.Exists(session.Device?.CapturedBootPath);
        var legacy = backup && string.IsNullOrEmpty(session.Device!.CapturedBootSha256);
        var bootReady = captured || legacy && File.Exists(AndroidBootBox.Text);
        var install = Workflow.CanInstall(stage);
        PageTitle.Text = remove ? "恢复 Android 分区" : "安装 Windows";
        StepTitle.Text = remove ? "归还空间" : "安装系统";
        SetStep(StepDevice, backup ? "\uE73E" : "\uE8EA");
        SetStep(StepStorage, install || stage is Stage.Complete or Stage.Removed ? "\uE73E" : "\uEDA2");
        SetStep(StepInstall, stage is Stage.Complete or Stage.Removed ? "\uE73E" : remove ? "\uE74D" : "\uE896");
        AndroidOptionsPanel.Visibility = Show(!disk || !backup);
        AndroidBootStatus.Visibility = Show(captured);
        AndroidRecoveryPanel.Visibility = Show(legacy);
        RecButton.IsEnabled = !busy;
        LocalApply.Visibility = Show(Wireless && (editable || stage is Stage.Partitioned or Stage.Applying));
        LocalApply.IsEnabled = !busy;
        RecLabel.Text = rec == null ? "无线连接" : "无线管理";
        AndroidBootBox.IsEnabled = RecoveryBrowse.IsEnabled = DiskBox.IsEnabled = RefreshButton.IsEnabled = editable;
        ExistingMode.IsEnabled = RepartitionMode.IsEnabled = RemoveMode.IsEnabled = UserdataBox.IsEnabled = EspBox.IsEnabled = editable;
        WimBox.IsEnabled = WimBrowse.IsEnabled = IndexBox.IsEnabled = BluetoothBox.IsEnabled = editable || !busy && stage is Stage.Partitioned or Stage.Applying;
        CheckButton.IsEnabled = BootSettingsPanel.IsEnabled = editable && stage is Stage.New or Stage.Checked;
        if (disk || stage is not (Stage.New or Stage.Checked)) BootFields.Visibility = Visibility.Collapsed;
        RepartitionOptions.Visibility = Show(!existing && !remove);
        ImageCard.Visibility = ApplyButton.Visibility = Show(!remove);
        PlanPanel.Visibility = Show(!existing);
        PrepareButton.Content = remove ? "删除并归还空间" : "重建分区";
        PreviewButton.Content = remove ? "预览删除方案" : "预览分区方案";
        WarningText.Text = ActionMode switch
        {
            "Remove" => "永久删除 als 和 esp，将空间归还 userdata。不会扩展 Android 文件系统或回刷 Boot，请先备份。",
            "Existing" => "保留分区布局、ESP 和 Android 数据。安装前会格式化 als，删除其中所有文件。",
            _ => "重建 esp 和 als，请先备份 Android 数据。若刷入后无法启动 Android，请自行fastboot -w。"
        };
        var valid = existing || remove || Project();
        FlashButton.IsEnabled = !busy && stage == Stage.Checked && captured && valid;
        PreviewButton.IsEnabled = editable && disk && valid && backup;
        PrepareButton.IsEnabled = editable && session.Plan != null && valid && bootReady;
        ApplyButton.IsEnabled = !busy && !remove && backup && bootReady && !string.IsNullOrWhiteSpace(WimBox.Text) && (install || existing && disk && editable);
        ApplyLabel.Text = stage == Stage.Complete ? "安装完成" : install && stage != Stage.Partitioned ? "继续安装" : "开始安装";
        ActionHint.Text = stage switch
        {
            Stage.Complete => FinishHint,
            Stage.Removed => "已归还分区空间。请使用已备份的 Android Boot 恢复启动，检查文件系统容量。",
            _ when busy => StageLabel,
            Stage.Checked => "Android Boot 和基带已备份，可以刷入启动镜像。",
            _ when !disk => "先连接设备或选择目标磁盘。",
            _ when !backup => "请先在 Android 模式检查设备，自动备份 Android Boot 和本机基带数据。",
            _ when !bootReady => "请补齐本机 Android Boot 备份。",
            _ when install => "目标卷已就绪",
            _ when remove => "请核对目标磁盘并预览删除方案。此操作不会安装 Windows。",
            _ => existing ? "选择 Windows 镜像，直接安装到已有 als。" : "先预览并重建分区，再开始安装。"
        };
        if (previousTitle != PageTitle.Text) Reveal(PageTitle);
        if (previousHint != ActionHint.Text) Reveal(ActionHint);
        ShowActivity();
    }

    bool Project()
    {
        ProjectedLayoutText.Visibility = Visibility.Collapsed;
        if (session.Device is not { } device) return false;
        try
        {
            var s = Read();
            var disk = device.Disk;
            CapacityLimitText.Text = $"可分配空间 {Units(disk.AdjustableBytes)} GiB · userdata 上限 {Units(disk.MaxUserdataBytes(s.EspBytes, session.RequiredWindowsBytes))} GiB";
            ProjectedLayoutText.Text = $"Windows als 将获得 {Units(disk.WindowsBytes(s.UserdataBytes, s.EspBytes, session.RequiredWindowsBytes))} GiB。";
            ProjectedLayoutText.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception ex) { CapacityLimitText.Text = ex.Message; return false; }
    }

    void Invalidate()
    {
        if (!ready || !Workflow.CanPrepare(session.Stage)) return;
        session.Plan = null;
        PlanText.Text = "预览并确认分区方案后再写入。";
        Update();
    }

    void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Invalidate();
        Reveal(WarningText);
    }
    void Settings_Changed(object sender, TextChangedEventArgs e) => Invalidate();

    async Task Run(Func<Task> action, bool install = false)
    {
        if (busy || !ready) return;
        busy = true;
        InstallProgressPanel.Visibility = Show(install);
        Update();
        lastProgressStage = null;
        InstallProgressBar.IsIndeterminate = install;
        InstallProgressText.Text = StageLabel;
        try { await action(); }
        catch (Exception ex)
        {
            Write("已停止 · " + ex.Message);
            PlanText.Text = ex.Message;
            Reveal(PlanText);
        }
        finally
        {
            busy = false;
            InstallProgressPanel.Visibility = Visibility.Collapsed;
            Update();
        }
    }

    async Task<bool> Confirm(string title, string detail) =>
        await new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = detail,
            PrimaryButtonText = title, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close }.ShowAsync() == ContentDialogResult.Primary;

    async void Browse_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (sender is not Button { Tag: string name } || Root.FindName(name) is not TextBox field) return;
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(field == WimBox ? ".wim" : ".img");
        if (await picker.PickSingleFileAsync() is { } file) field.Text = file.Path;
    });

    async void Check_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        Settings = Read(false);
        session.Stage = Stage.New;
        await flow.CheckAsync();
        Fill();
    });

    async void Flash_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        Settings = Read();
        if (await Confirm("刷入并重启", $"{DeviceFields.Text}\n将覆盖当前槽位的 UEFI 和 Boot。请确认镜像兼容并保留备份。"))
            await flow.FlashAsync();
    });

    void RecMessage(string message)
    {
        RecStatus.Text = message;
        RecStatus.Visibility = Show(message.Length != 0);
    }

    void SetRec(RecDisk? disk)
    {
        if (disk?.Id != rec?.Id) recPassword = null;
        rec = disk;
        if (disk == null) { RecMessage(""); return; }
        lastAddress = disk.Address;
        var status = disk.Offline ? "脱机" : disk.ReadOnly ? "只读，无法安装" : "读写";
        RecMessage($"易刷 REC · {disk.Address}:3260 · 磁盘 {disk.Number} · {status}");
    }

    async Task RefreshDisks(bool wirelessOnly = false)
    {
        SpinRefresh();
        DiskBox.Items.Clear();
        Invalidate();
        disks = await flow.ListDisksAsync();
        foreach (var disk in disks) DiskBox.Items.Add(disk.ToString());
        if (wirelessOnly)
        {
            var index = Array.FindIndex(disks, d => d.Number == rec?.Number && d.Serial.Trim() == "ACE5PRO000000001");
            if (index >= 0) DiskBox.SelectedIndex = index;
            else RecMessage($"无线磁盘 {rec?.Number} 已连接，但未通过安装条件检查。请核对读写模式和 GPT 布局。");
        }
        else if (disks.Length == 1) DiskBox.SelectedIndex = 0;
        if (disks.Length == 0) Write("未找到符合条件的手机磁盘。");
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        try { SetRec(await new RecStorage(Scripts, Write).StatusAsync()); }
        catch (Exception ex) { SetRec(null); Write("无线状态检查失败：" + ex.Message); }
        await RefreshDisks();
    });

    async void Rec_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var storage = new RecStorage(Scripts, Write);
        try
        {
            RecMessage("正在检查易刷 REC 会话…");
            var previous = rec;
            SetRec(await storage.StatusAsync());
            if (previous != null && rec?.Id != previous.Id && Selected?.Number == previous.Number)
                DiskBox.Items.Clear();
            if (rec == null)
            {
                var ip = new TextBox { Header = "手机 IPv4 地址", PlaceholderText = "例如 192.168.3.157", Text = lastAddress };
                var key = new PasswordBox { Header = "CHAP 连接密码", PlaceholderText = "手机显示的 16 位密码", MaxLength = 16 };
                var panel = new StackPanel { Spacing = 14, MinWidth = 320 };
                panel.Children.Add(new TextBlock { Text = "手机进入易刷 REC，连接同一可信局域网后自动开启读写导出。请填写手机显示的 IP 和连接密码。", TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(ip);
                panel.Children.Add(key);
                panel.Children.Add(new TextBlock { Text = "仅在可信局域网使用。密码不保存，磁盘传输未加密。", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
                var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "无线连接", Content = panel,
                    PrimaryButtonText = "连接", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
                dialog.IsPrimaryButtonEnabled = false;
                void Validate() => dialog.IsPrimaryButtonEnabled = key.Password.Length == 16 && ip.Text.Trim().Length >= 7;
                ip.TextChanged += (_, _) => Validate();
                key.PasswordChanged += (_, _) => Validate();
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                lastAddress = ip.Text.Trim();
                RecMessage("正在连接易刷 REC 并核对 LUN 0…");
                try
                {
                    var password = key.Password.Trim().ToUpperInvariant();
                    SetRec(await storage.ConnectAsync(lastAddress, password));
                    if (rec != null) recPassword = password;
                }
                finally { key.Password = ""; }
            }
            else
            {
                var current = rec;
                var manage = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "易刷 REC 已连接",
                    Content = $"{RecStatus.Text}\n关闭磁盘上的文件后再断开。断开前会先将这块磁盘脱机。",
                    PrimaryButtonText = current.Offline ? "联机磁盘" : "使用此磁盘",
                    IsPrimaryButtonEnabled = current.Offline || (!current.ReadOnly && Workflow.CanPrepare(session.Stage)),
                    SecondaryButtonText = "脱机并断开", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                var choice = await manage.ShowAsync();
                if (choice == ContentDialogResult.None) return;
                if (choice == ContentDialogResult.Secondary)
                {
                    if (!await Confirm("脱机并断开", $"仅断开 {current.Address} 的磁盘 {current.Number}。请确认所有写入已完成。")) return;
                    await storage.DisconnectAsync(current);
                    if (disks.Any(d => d.Number == current.Number))
                    {
                        DiskBox.Items.Clear();
                        disks = [];
                        Invalidate();
                    }
                    SetRec(null);
                    RecMessage("已断开无线磁盘，可以在手机上停止导出。");
                    Write(RecStatus.Text);
                    return;
                }
            }
            if (rec is { Offline: true } offline)
            {
                if (!await Confirm("联机磁盘", $"易刷 REC 磁盘 {offline.Number} 当前脱机。是否联机以访问已有分区？")) return;
                SetRec(await storage.OnlineAsync(offline));
            }
            if (rec is { ReadOnly: false, Offline: false } && Workflow.CanPrepare(session.Stage))
                await RefreshDisks(true);
            Write(RecStatus.Text);
        }
        catch (Exception ex)
        {
            RecMessage(ex.Message);
            throw;
        }
    });

    IEnumerable<DeviceInfo> History()
    {
        foreach (var dir in Directory.GetDirectories(Runs).OrderDescending())
        {
            DeviceInfo? device;
            try { device = JsonFiles.Read<Session>(Path.Combine(dir, "session.json")).Device; }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException) { continue; }
            if (device != null) yield return device;
        }
    }

    void Disk_Changed(object sender, SelectionChangedEventArgs e)
    {
        Invalidate();
        try
        {
            if (Selected is { } disk)
            {
                Settings = Settings with { BluetoothAddress = "" };
                flow.SelectDisk(disk, History());
                session.Stage = Stage.Flashed;
                Fill();
            }
        }
        catch (Exception ex) { DiskBox.SelectedIndex = -1; Write(ex.Message); }
        Update();
    }

    async void Preview_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        Settings = Read();
        var p = await flow.PreviewAsync(Selected!);
        Reveal(PlanText);
        PlanText.Text = $"userdata {Units(p.UserdataBytes)} GiB · esp {Units(p.EspBytes)} GiB · als {Units(p.WindowsBytes)} GiB";
    });

    async void Prepare_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (await Confirm((string)PrepareButton.Content, $"{Selected}\n{PlanText.Text}\n{WarningText.Text}"))
        {
            await flow.PrepareAsync();
            PlanText.Text = session.Stage == Stage.Removed ? "空间已归还，请恢复 Android Boot。" : "分区已就绪，请安装 Windows。";
            if (session.Stage == Stage.Removed) Fill();
        }
    });

    async void Apply_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var direct = !Workflow.CanInstall(session.Stage);
        if (direct && ActionMode != "Existing") return;
        var format = direct || session.Stage is Stage.Partitioned or Stage.Applying;
        if (format)
        {
            Settings = Read();
            Settings.ValidateWim();
            if (!FlashSettings.IsBluetoothAddress(Settings.BluetoothAddress)) throw new InvalidOperationException("请填写有效的原厂蓝牙地址。");
            await Task.Run(() => Workflow.ValidatePayload(Settings));
        }
        if (direct) await flow.PreviewAsync(Selected!);
        RecDeployment? deployment = null;
        if (format && Wireless && LocalApply.IsChecked == true)
        {
            var password = recPassword;
            if (password == null)
            {
                var key = new PasswordBox { Header = "EFR 当前的 16 位连接密码", MaxLength = 16 };
                var prompt = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "EFR 加速安装", Content = key,
                    PrimaryButtonText = "继续", CloseButtonText = "取消" };
                if (await prompt.ShowAsync() != ContentDialogResult.Primary) return;
                password = key.Password.Trim().ToUpperInvariant();
                key.Password = "";
                if (password.Length != 16) throw new InvalidOperationException("连接密码应为 16 位。");
            }
            deployment = new RecDeployment(rec!, password, disk =>
            {
                SetRec(disk);
                if (disk != null) recPassword = password;
            });
        }
        var warning = format ? "将格式化 als 并清空全部文件。" : "将从上次停止的步骤继续。";
        if (deployment != null)
            warning = "将 WIM 传入手机内存，断开 iSCSI 后由 EFR 快速格式化并清空 als，再本地部署 Windows。完成后自动重新联机。请关闭任务管理器和目标盘上的文件。";
        if (Wireless && (deployment != null || recPassword != null)) warning += "安装完成并安全断开磁盘后，手机将自动重启。";
        if (await Confirm("安装 Windows", $"{session.Plan!.Disk}\n{Settings.WimPath} · 索引 {Settings.ImageIndex}\n{warning}"))
        {
            if (direct) await flow.PrepareAsync();
            if (format) localApplying = deployment != null;
            using var display = deployment ?? (Wireless && recPassword != null
                ? new RecDeployment(rec!, recPassword, SetRec) : null);
            try
            {
                await flow.InstallAsync(deployment, display);
            }
            catch
            {
                if (display != null) await display.ShowAsync(11, "安装中断，请查看电脑");
                throw;
            }
            if (display != null) await display.ShowAsync(8, "正在脱机并断开磁盘");
            bool disconnected = false;
            try
            {
                disconnected = await flow.DisconnectInstalledDiskAsync();
                if (disconnected)
                {
                    SetRec(null);
                    DiskBox.Items.Clear();
                    disks = [];
                    FinishHint = display != null && await display.RestartAsync()
                        ? "Windows 安装完成，磁盘已安全断开，手机正在重新启动。"
                        : "Windows 安装完成，磁盘已安全断开。若手机未重启，请在 EFR 停止导出并手动重启。";
                }
                else FinishHint = "Windows 安装完成，可以断开大容量存储并重启手机。";
            }
            catch (Exception ex)
            {
                FinishHint = "Windows 已安装，未能确认安全断开。请检查无线管理中的会话后再停止导出。";
                Write(ex.Message);
            }
            if (!disconnected && display != null) await display.ShowAsync(10, "请检查磁盘脱机状态");
            Write(FinishHint);
            PlanText.Text = FinishHint;
        }
    }, true);
}
