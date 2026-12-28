using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using MCL.Models;
using MCL.Services;

namespace MCL;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly SettingsStore _store;
    private readonly LogService _log;
    private readonly VersionCatalog _catalog = new();
    private readonly GameLaunchService _launcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _initialVersionId;
    private string _gameDirectory;
    private string _playerName;
    private int _memoryMb;
    private GameVersion? _selectedVersion;
    private bool _isBusy;
    private bool _isGameRunning;
    private LauncherSettings _savedPreferences;
    private bool _loading = true;
    private bool _closing;
    private string _pageTitle = "首页";
    private string _statusMessage = "准备就绪。选择已有的 Minecraft 文件夹，开始你的第一次出发。";
    private string _currentPage = "Home";

    public ObservableCollection<GameVersion> Versions { get; } = [];
    public ObservableCollection<LogEntry> Logs { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    public MainWindow(string? dataDirectory = null, bool offlinePreview = false, IVersionRecycleBin? recycleBin = null,
        IMicrosoftAccountService? accountService = null, IAccountStore? accountStore = null)
    {
        _offlinePreview = offlinePreview;
        _store = new SettingsStore(dataDirectory);
        _versionLaunchProfiles = new VersionLaunchProfileStore(_store.DataDirectory);
        _appearanceStore = new LauncherAppearanceStore(_store.DataDirectory);
        _launcherAppearance = _appearanceStore.Load();
        MotionSettings.Current.SetReduceMotion(ReduceMotion);
        ApplyLauncherTheme();
        _log = new LogService(_store.DataDirectory);
        _log.EntryAdded += OnLogEntry;
        _profileService = accountService ?? new MicrosoftAccountService();
        _profileStore = accountStore ?? new AccountStore(_store.DataDirectory);
        _launcher = new GameLaunchService(_log);
        _launcher.RunningChanged += OnRunningChanged;
        _launcher.GameFailed += OnGameFailed;
        _launcher.LanPortChanged += OnLanPortChanged;
        _versionManager = new VersionManagementService(recycleBin, () => _launcher.IsRunning);
        _modpacks = new ModpackImportService(_downloads);
        _localAppearance = new LocalAppearanceService(_store.DataDirectory, _modpacks);
        var settings = _store.Load();
        _gameDirectory = GameDirectoryResolver.Normalize(settings.GameDirectory);
        _javaPath = settings.JavaPath;
        _autoMatchJava = settings.AutoMatchJava;
        _playerName = settings.PlayerName;
        _memoryMb = Math.Clamp(settings.MemoryMb, 1024, 16384);
        _initialVersionId = settings.SelectedVersionId ?? "";
        _recentLaunches = (settings.RecentLaunches ?? []).Where(entry => entry is not null).Take(24).ToArray();
        _relayEndpoint = string.IsNullOrWhiteSpace(settings.RelayEndpoint) ? DefaultRelayEndpoint() : settings.RelayEndpoint;
        LoadLocalAppearance(settings);
        LoadOnlineProfile(settings.MicrosoftClientId);
        _savedPreferences = CaptureSettings().PreferenceSnapshot();
        InitializeComponent();
        InitializeMotion();
        UpdateCharacterPreview();
        DataContext = this;
        HomeNav.IsChecked = true;
        _loading = false;
        _log.Info($"MCL {AppVersionText} 已打开。");
    }

    public string GameDirectory
    {
        get => _gameDirectory;
        set
        {
            if (!Set(ref _gameDirectory, value)) return;
            NotifySettingsChanged();
            // Prevent launching a stale selection from a different directory.
            if (!_loading) { Versions.Clear(); SelectedVersion = null; UpdateVersionState(); }
        }
    }

    public string PlayerName { get => _playerName; set { if (Set(ref _playerName, value)) { NotifySettingsChanged(); Notify(nameof(SelectedVersionDescription)); } } }
    public int MemoryMb { get => _memoryMb; set { if (Set(ref _memoryMb, value)) { NotifySettingsChanged(); Notify(nameof(MemorySummary), nameof(VersionMemorySummary), nameof(SystemMemorySummary), nameof(MemoryUsagePercent)); NotifyJava(); } } }
    public string MemorySummary => $"{MemoryMb:N0} MB";
    private static long TotalSystemMemoryMb
    {
        get
        {
            var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return bytes > 0 ? Math.Max(2048, bytes / (1024L * 1024L)) : 16384;
        }
    }
    public double MemoryUsagePercent => Math.Clamp(MemoryMb * 100.0 / TotalSystemMemoryMb, 0, 100);
    public string SystemMemorySummary => $"本机可用物理内存 {TotalSystemMemoryMb / 1024.0:0.#} GB · 当前分配约占 {MemoryUsagePercent:0.#}%";
    public bool IsWindowMaximized => WindowState == WindowState.Maximized;
    public string MaximizeToolTip => IsWindowMaximized ? "还原窗口" : "最大化";
    public GameVersion? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (!Set(ref _selectedVersion, value)) return;
            ReadSelectedVersionProfile();
            Notify(nameof(SelectedVersionTitle), nameof(SelectedVersionDescription), nameof(CanLaunch));
            NotifyLaunchProblem();
            NotifyVersionManagement();
            NotifyJava();
            NotifyMultiplayer();
            AnimateVersionArtwork();
            _ = RefreshHomeSavesAsync();
            Notify(nameof(CanPickVersionCover), nameof(CanUseLatestScreenshot));
            _ = RefreshCoverAsync(save: false);
        }
    }

    public string SelectedVersionTitle => SelectedVersion?.DisplayName ?? "选择你的第一个版本";
    public string SelectedVersionDescription => SelectedVersion is null
        ? "下载新版本，或选择已有游戏文件夹。"
        : SelectedVersion.IsValid ? $"{SelectedVersion.Kind} · 本地档案 {PlayerName}" : SelectedVersion.Issue ?? "版本文件需要检查";
    public string VersionCountLabel => $"{Versions.Count} 个";
    public string AppVersionText => typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";
    public string PageTitle { get => _pageTitle; private set => Set(ref _pageTitle, value); }
    public string StatusMessage { get => _statusMessage; private set => Set(ref _statusMessage, value); }
    private bool HasUnsavedSettings => CaptureSettings().PreferenceSnapshot() != _savedPreferences;
    public string SettingsStatus => HasUnsavedSettings ? "有尚未保存的修改" : "当前没有未保存的修改";
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) { Notify(nameof(CanInteract), nameof(CanLaunch), nameof(CanStop), nameof(LaunchButtonText), nameof(ActivityText), nameof(ActivityIsReady), nameof(JavaSummary), nameof(CanEditLocalAppearance)); NotifyDownloadActions(); NotifyVersionManagement(); NotifyPackActions(); NotifyMultiplayer(); NotifyOnlineProfile(); } } }
    public bool CanInteract => !IsBusy;
    public bool CanLaunch => !IsBusy && !IsGameRunning && SelectedVersion is { IsValid: true };
    public bool CanStop => !IsBusy && IsGameRunning;
    public string LaunchButtonText => IsBusy ? "正在准备…" : IsGameRunning ? "游戏运行中" : "▶  启动本地游戏";
    public bool IsGameRunning { get => _isGameRunning; private set { if (Set(ref _isGameRunning, value)) { Notify(nameof(CanLaunch), nameof(CanStop), nameof(LaunchButtonText), nameof(ActivityText), nameof(ActivityIsReady), nameof(CanEditLocalAppearance)); NotifyVersionManagement(); NotifyPackActions(); NotifyMultiplayer(); NotifyOnlineProfile(); } } }
    public bool ActivityIsReady => !PackInProgress && !IsInstalling && !IsBusy && !IsGameRunning && !MultiplayerActive;
    public string ActivityText => PackInProgress
        ? (!PackIndeterminate && PackPercent > 0 ? $"安装整合包 · {PackPercent:0}%" : "正在安装整合包")
        : IsInstalling
        ? (!InstallIndeterminate && InstallPercent > 0 ? $"安装游戏 · {InstallPercent:0}%" : "正在安装游戏")
        : MultiplayerActive ? "好友联机中"
        : IsBusy ? "正在处理"
        : IsGameRunning ? "游戏运行中" : "就绪";

    public async Task InitializeAsync()
    {
        _loading = true;
        try
        {
            await RunBusyAsync(async () =>
            {
                await ScanVersionsAsync(_initialVersionId);
                await ScanJavaAsync(_lifetime.Token);
                StatusMessage = Versions.Count == 0 ? "欢迎使用 MCL。可以下载一个新版本，或选择已有的游戏文件夹。" : $"发现 {Versions.Count} 个本地版本。选择完整原版后即可尝试启动。";
            });
        }
        finally { _loading = false; }
        if (_currentPage == "Downloads" && !_catalogLoaded && !_offlinePreview && !_closing) await LoadRemoteVersionsAsync();
    }

    private async Task ScanVersionsAsync(string? preferredId = null)
    {
        var directory = GameDirectory.Trim();
        var desiredId = preferredId ?? SelectedVersion?.Id;
        var versions = await _catalog.ScanAsync(directory, _lifetime.Token);
        var wasLoading = _loading;
        _loading = true;
        try
        {
            Versions.Clear();
            foreach (var version in versions) Versions.Add(version);
            SelectedVersion = Versions.FirstOrDefault(version => version.Id == desiredId)
                ?? Versions.FirstOrDefault(version => version.IsValid && version.Kind == "原版")
                ?? Versions.FirstOrDefault();
        }
        finally { _loading = wasLoading; }
        UpdateVersionState();
        QueueDefaultAvatarLoad();
        _log.Info($"扫描完成，发现 {Versions.Count} 个本地版本。");
    }

    private void UpdateVersionState()
    {
        Notify(nameof(VersionCountLabel), nameof(RecentGames));
        Notify(nameof(HostRoomVersions), nameof(HostRoomVersion), nameof(CanHostRoom), nameof(LanRoomStatus));
        if (EmptyVersions is not null) EmptyVersions.Visibility = Versions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (VersionsWorkspace is not null) VersionsWorkspace.Visibility = Versions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RevealSelectedVersion();
    }

    private async void Navigation_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string page } && HomePage is not null)
        {
            Navigate(page);
            if (page == "Downloads" && !_catalogLoaded) await LoadRemoteVersionsAsync();
        }
    }

    private void Navigate(string page)
    {
        var changed = _currentPage != page;
        _pageDirection = Array.IndexOf(NavigationOrder, page) >= Array.IndexOf(NavigationOrder, _currentPage) ? 1 : -1;
        if (changed && _currentPage == ManageModsRoute) CloseModManagerPage();
        _currentPage = page;
        MoveNavigationMarker();
        NotifyLaunchProblem();
        HomePage.Visibility = page == "Home" ? Visibility.Visible : Visibility.Collapsed;
        VersionsPage.Visibility = page == "Versions" ? Visibility.Visible : Visibility.Collapsed;
        ModsPage.Visibility = page == ManageModsRoute ? Visibility.Visible : Visibility.Collapsed;
        DownloadsPage.Visibility = page == "Downloads" ? Visibility.Visible : Visibility.Collapsed;
        ModpacksPage.Visibility = page == "Modpacks" ? Visibility.Visible : Visibility.Collapsed;
        MultiplayerPage.Visibility = page == "Multiplayer" ? Visibility.Visible : Visibility.Collapsed;
        AppearancePage.Visibility = page == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        LauncherSettingsPage.Visibility = page == "LauncherSettings" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = page == "Logs" ? Visibility.Visible : Visibility.Collapsed;
        FooterSaveButton.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        var fillsViewport = page is "Versions" or ManageModsRoute or "Logs";
        PageScroll.VerticalScrollBarVisibility = fillsViewport ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        PageTitle = page switch { "Versions" => "游戏版本", ManageModsRoute => "管理模组", "Downloads" => "下载游戏", "Modpacks" => "导入整合包", "Multiplayer" => "好友联机", "Appearance" => "本地角色", "Settings" => "全局设置", "LauncherSettings" => "启动器设置", "Logs" => "运行日志", _ => "首页" };
        if (changed)
        {
            ClearThemeReveal();
            ClearCoverTransitions();
            CancelCopyFeedback();
            StopCharacterMotion();
            SmoothScroll.Stop(PageScroll);
            PageScroll.ScrollToTop();
            AnimatePage();
            RevealSelectedVersion();
            _ = RefreshHomeSavesAsync();
        }
        if (page == "Logs" && Logs.Count > 0) LogList.ScrollIntoView(Logs[^1]);
    }

    private void AnimatePage()
    {
        if (!IsLoaded || _offlinePreview || !AnimatePages) return;
        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        PageContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0.58, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
        PageShift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(_pageDirection * 10, 0, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void ShowVersions_Click(object sender, RoutedEventArgs e) => OpenVersions();
    private void ShowModpacks_Click(object sender, RoutedEventArgs e) => OpenModpacks();
    private void ShowAppearance_Click(object sender, RoutedEventArgs e) => AppearanceNav.IsChecked = true;
    private void ActivityPill_Click(object sender, RoutedEventArgs e)
    {
        if (PackInProgress) OpenModpacks();
        else if (IsInstalling) OpenDownloads();
        else if (MultiplayerActive) OpenMultiplayer();
        else LogsNav.IsChecked = true;
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (RootLayout is not null)
            RootLayout.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        Notify(nameof(IsWindowMaximized), nameof(MaximizeToolTip));
    }

    private async void BrowseGame_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        var dialog = new OpenFolderDialog { Title = "选择 Minecraft 游戏文件夹（其中应包含 versions 文件夹）", Multiselect = false };
        if (Directory.Exists(GameDirectory)) dialog.InitialDirectory = GameDirectory;
        if (dialog.ShowDialog(this) != true) return;
        var selected = GameDirectoryResolver.Normalize(dialog.FolderName);
        GameDirectory = selected;
        await RunBusyAsync(async () =>
        {
            await ScanVersionsAsync();
            SaveCurrentSettings();
            StatusMessage = Versions.Count == 0 ? "这个文件夹中没有发现版本，请确认选择的是包含 versions 的游戏目录。" : $"游戏目录已保存，发现 {Versions.Count} 个版本。";
            VersionsNav.IsChecked = true;
        });
    }

    private async void RefreshVersions_Click(object sender, RoutedEventArgs e)
        => await RunBusyAsync(async () => { await ScanVersionsAsync(); StatusMessage = $"已刷新版本列表，共 {Versions.Count} 个版本。"; });

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        => await RunBusyAsync(async () =>
        {
            SaveCurrentSettings();
            await ScanVersionsAsync();
            await ScanJavaAsync(_lifetime.Token);
            // Scanning may choose a default version; persist that choice too.
            SaveCurrentSettings();
            StatusMessage = "设置已保存。下次打开 MCL 时会自动恢复。";
        });

    private LauncherSettings CaptureSettings() => new()
    {
        GameDirectory = GameDirectory.Trim().Trim('"'),
        JavaPath = JavaPath.Trim().Trim('"'),
        AutoMatchJava = AutoMatchJava,
        PlayerName = PlayerName,
        MemoryMb = MemoryMb,
        SelectedVersionId = SelectedVersion?.Id,
        RecentLaunches = _recentLaunches,
        MicrosoftClientId = MicrosoftClientId.Trim(),
        RelayEndpoint = RelayEndpoint.Trim(),
        ApplyLocalAppearance = ApplyLocalAppearance,
        LocalSkin = _localSkin,
        LocalCape = _localCape,
        LocalSkinModel = UseSlimSkin ? "slim" : "default"
    };

    private LauncherSettings SnapshotSettings() => ValidateSettings(CaptureSettings());

    private static LauncherSettings ValidateSettings(LauncherSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.GameDirectory)) throw new InvalidDataException("请先填写或选择游戏文件夹。");
        if (!MinecraftMetadata.IsValidLocalPlayerName(settings.PlayerName)) throw new InvalidDataException("玩家名称需要使用 1–16 位英文字母、数字或下划线。");
        if (settings.MemoryMb is < 1024 or > 16384) throw new InvalidDataException("请把最大游戏内存设置在 1024–16384 MB 之间。");
        return settings with { GameDirectory = GameDirectoryResolver.Normalize(settings.GameDirectory) };
    }

    private void SaveCurrentSettings()
    {
        var settings = CaptureSettings();
        _store.Save(ValidateSettings(settings));
        _savedPreferences = settings.PreferenceSnapshot();
        NotifySettingsChanged();
        _log.Info("全局设置已保存。");
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (!CanLaunch || SelectedVersion is not { } version) return;
        await RunBusyAsync(async () =>
        {
            try { await LaunchGameAsync(version, _lifetime.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!_closing) { _log.Error($"游戏启动失败：{ex}"); StatusMessage = "游戏启动失败。"; }
            }
        });
    }

    private async Task LaunchGameAsync(GameVersion version, CancellationToken ct, bool joiningFriend = false)
    {
        if (_launchFailure?.Directory == version.VersionDirectory)
        {
            _launchFailure = null;
            NotifyLaunchProblem();
        }
        try { await LaunchGameCoreAsync(version, ct, joiningFriend); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            OnGameFailed(version, ex is GameLaunchProblemException known ? known.Problem : new LaunchProblem(ex.Message, LaunchFix.Logs));
            throw;
        }
    }

    private async Task LaunchGameCoreAsync(GameVersion version, CancellationToken ct, bool joiningFriend)
    {
        var settings = SnapshotSettings();
        var (profile, arguments) = ReadVersionLaunch(version);
        settings.MemoryMb = profile.EffectiveMemory(settings.MemoryMb);
        StatusMessage = "正在检查 Java 和本地游戏文件…";
        var java = await ResolveJavaForLaunchAsync(version, profile, settings.MemoryMb, ct);
        _log.Info($"版本 {version.Id} 使用 {DescribeJava(java)}（{java.Path}）。");
        SaveCurrentSettings();
        LocalAppearanceLaunch? appearance = null;
        if (settings.ApplyLocalAppearance && (settings.LocalSkin is not null || settings.LocalCape is not null) && version.Kind != "Forge 整合包")
        {
            if (LocalAppearanceService.Supports(version))
            {
                StatusMessage = "正在准备本地皮肤和披风，首次使用需要下载外观组件…";
                appearance = await Task.Run(() => _localAppearance.PrepareAsync(settings, version, ct), ct);
            }
            else _log.Info($"版本 {version.Id} 暂不兼容本地皮肤和披风，使用游戏默认外观启动。");
        }
        ct.ThrowIfCancellationRequested();
        _runningGame = version;
        _runningForGuest = joiningFriend;
        BeginScreenshotSession(version);
        try
        {
            await _launcher.LaunchVersionAsync(settings, version, java, arguments, appearance, ct, joiningFriend);
        }
        catch { _runningGame = null; _runningForGuest = false; _screenshotSession = null; throw; }
        RememberLaunch(settings.GameDirectory, version.Id);
        StatusMessage = "启动命令已执行。游戏输出会显示在运行日志中。";
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStop) return;
        if (MessageBox.Show(this, "强制停止可能丢失尚未保存的游戏进度。建议先在游戏中保存并退出。\n\n仍要停止当前游戏吗？", "停止游戏", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { _launcher.Stop(); StatusMessage = "已请求停止当前游戏。"; }
        catch (Exception ex) { ReportError("停止失败", ex); }
    }

    private void CopyLogs_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(string.Join(Environment.NewLine, Logs.Select(entry => entry.ToString()))); StatusMessage = "日志已复制。"; ShowCopyFeedback(sender); }
        catch (Exception ex) { ReportError("复制失败", ex); }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(_log.LogFilePath)!;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) { ReportError("无法打开日志文件夹", ex); }
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (IsBusy || _closing) return;
        IsBusy = true;
        try { await action(); }
        catch (OperationCanceledException) { if (!_closing) StatusMessage = "操作已取消。"; }
        catch (Exception ex) { if (!_closing) ReportError("操作未能完成", ex); }
        finally { IsBusy = false; }
    }

    public void ReportError(string title, Exception ex)
    {
        _log.Error($"{title}：{ex}");
        StatusMessage = ex.Message;
        if (IsVisible && !_offlinePreview) MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnLogEntry(LogEntry entry)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnLogEntry(entry)); return; }
        Logs.Add(entry);
        while (Logs.Count > 600) Logs.RemoveAt(0);
        if (_currentPage == "Logs") LogList.ScrollIntoView(entry);
    }

    private void OnRunningChanged(bool running)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnRunningChanged(running)); return; }
        IsGameRunning = running;
        if (!running)
        {
            _runningGame = null;
            _runningForGuest = false;
            _lanPort = null;
            if (_hostingRoom || _guestUsesGame) EndMultiplayer("游戏已退出，联机已结束。");
            NotifyMultiplayer();
            _ = RefreshHomeSavesAsync();
            _ = CompleteScreenshotSessionAsync();
            StatusMessage = "游戏进程已结束，详细信息可在运行日志中查看。";
        }
        Notify(nameof(HostRoomVersions), nameof(HostRoomVersion));
    }

    private void NotifySettingsChanged() => Notify(nameof(SettingsStatus));

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_modInstallCancellation is { } modInstall)
        {
            e.Cancel = true;
            modInstall.Cancel();
            StatusMessage = "正在取消模组安装，请稍候再关闭。";
            return;
        }
        if (IsDownloadingUpdate)
        {
            e.Cancel = true;
            LauncherSettingsNav.IsChecked = true;
            return;
        }
        if (_isDeletingVersion) { e.Cancel = true; StatusMessage = "正在将版本移入回收站，请稍候再关闭。"; return; }
        if (PackInProgress) { e.Cancel = true; OpenModpacks(); StatusMessage = "正在安装整合包，请完成安装或取消后再关闭。"; return; }
        if (IsInstalling && IsVisible && MessageBox.Show(this, "关闭 MCL 会取消当前下载。已下载并校验完成的文件会保留。\n\n现在关闭吗？", "正在下载游戏", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        { e.Cancel = true; return; }
        if (IsVisible && HasUnsavedSettings)
        {
            var dialog = new SaveSettingsDialog { Owner = this };
            dialog.ShowDialog();
            if (dialog.Choice == SettingsExitChoice.Cancel) { e.Cancel = true; return; }
            if (dialog.Choice == SettingsExitChoice.Save)
            {
                try { SaveCurrentSettings(); }
                catch (Exception ex) { ReportError("设置未保存", ex); e.Cancel = true; return; }
            }
        }
        if (!StartPreparedUpdate()) { e.Cancel = true; return; }
        _closing = true;
        CloseModManagerPage();
        MotionSettings.Current.Changed -= MotionPolicyChanged;
        CancelCopyFeedback();
        StopCharacterMotion();
        ClearCoverTransitions();
        ClearThemeReveal();
        _installCancellation?.Cancel();
        _previewCancellation?.Cancel();
        _multiplayerCancellation?.Cancel();
        _lifetime.Cancel();
        _log.EntryAdded -= OnLogEntry;
        _launcher.RunningChanged -= OnRunningChanged;
        _launcher.GameFailed -= OnGameFailed;
        _launcher.LanPortChanged -= OnLanPortChanged;
        _launcher.Dispose();
        _modpacks.Dispose();
        _downloads.Dispose();
        if (_profileService is IDisposable profileService) profileService.Dispose();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e) => ApplyWindowCaption(this);

    internal static void ApplyWindowCaption(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            var darkMode = Application.Current.Resources.MergedDictionaries[0].Source.OriginalString.EndsWith("Amethyst.xaml", StringComparison.Ordinal) ? 1 : 0;
            var captionColor = CaptionColor("SidebarBrush");
            var captionTextColor = CaptionColor("TextBrush");
            var cornerPreference = 2; // DWMWCP_ROUND on Windows 11
            DwmSetWindowAttribute(handle, 20, ref darkMode, sizeof(int));
            DwmSetWindowAttribute(handle, 33, ref cornerPreference, sizeof(int));
            DwmSetWindowAttribute(handle, 35, ref captionColor, sizeof(int));
            DwmSetWindowAttribute(handle, 36, ref captionTextColor, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static int CaptionColor(string key)
    {
        var color = ((System.Windows.Media.SolidColorBrush)Application.Current.FindResource(key)).Color;
        return color.R | (color.G << 8) | (color.B << 16);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public async Task ValidateUiAsync()
    {
        if (IsBusy) throw new InvalidOperationException("UI initialization is still busy.");
        if (HasUnsavedSettings) throw new InvalidOperationException("Loading existing settings must not mark them as edited.");
        IsBusy = true;
        SettingsPage.UpdateLayout();
        if (SettingsPage.IsEnabled || HomeVersionPicker.IsEnabled || HomeVersionSettingsButton.IsEnabled
            || VersionList.IsEnabled || RemoteVersionList.IsEnabled || LaunchSelectedVersionButton.IsEnabled
            || CanStop || CanInstall) throw new InvalidOperationException("Input must be disabled while a task is active.");
        IsBusy = false;
        foreach (var page in new[] { "Versions", "Downloads", "Modpacks", "Multiplayer", "Appearance", "Settings", "LauncherSettings", "Logs", "Home" })
        {
            SelectSmokePage(page);
            var visible = new[] { HomePage, VersionsPage, ModsPage, DownloadsPage, ModpacksPage, MultiplayerPage, AppearancePage, SettingsPage, LauncherSettingsPage, LogsPage }.Count(panel => panel.Visibility == Visibility.Visible);
            if (visible != 1) throw new InvalidOperationException("Navigation did not select exactly one page.");
        }
        if (HomeVersionPicker.Items.Count != Versions.Count || HomeVersionPicker.IsEnabled != (Versions.Count > 0))
            throw new InvalidOperationException("Home version picker must show the installed versions.");
        if (HomeVersionSettingsButton.IsEnabled != (SelectedVersion is not null))
            throw new InvalidOperationException("Home version settings must require a selected version.");
        if (SelectedVersion is { } homeSelection && Versions.FirstOrDefault(version => version != homeSelection) is { } homeAlternative)
        {
            HomeVersionPicker.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, homeAlternative);
            if (SelectedVersion != homeAlternative || !Equals(VersionList.SelectedItem, homeAlternative) || CanLaunch != homeAlternative.IsValid)
                throw new InvalidOperationException("Choosing a version on Home must update the selected version and launch action.");
            if (HasUnsavedSettings) throw new InvalidOperationException("Choosing a version must not mark launch settings as edited.");
            HomeVersionPicker.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, homeSelection);
        }
        SelectSmokePage("Versions");
        if ((Versions.Count == 0) != (EmptyVersions.Visibility == Visibility.Visible)
            || (Versions.Count > 0) != (VersionsWorkspace.Visibility == Visibility.Visible))
            throw new InvalidOperationException("The list and empty version views must be mutually exclusive.");
        if (SelectedVersion is { } selected && Versions.FirstOrDefault(version => version != selected) is { } other)
        {
            VersionList.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, other);
            if (SelectedVersion != other || ManagedMinecraftVersion != (other.ModpackMinecraft ?? other.Id)
                || VersionManagementCard.Visibility != Visibility.Visible || LaunchSelectedVersionButton.IsEnabled != other.IsValid)
                throw new InvalidOperationException("Version details and actions must follow the current selection.");
            VersionList.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, selected);
        }
        if (SelectedVersion is { } launchVersion)
        {
            OnGameFailed(launchVersion, new LaunchProblem("Smoke: Java is missing.", LaunchFix.Java, 21));
            if (!ShowLaunchProblem || LaunchProblemAction != "安装 Java 21")
                throw new InvalidOperationException("A launch failure with a known Java version must offer to install it.");
            if (SupportsRepair(launchVersion))
            {
                OnGameFailed(launchVersion, new LaunchProblem("Smoke: a game file is missing.", LaunchFix.Repair));
                if (!CanRepairVersion || LaunchProblemAction != "检查并修复")
                    throw new InvalidOperationException("Missing official files must offer to repair the selected game.");
            }
            DismissLaunchProblem_Click(this, new RoutedEventArgs());
        }
        SelectSmokePage("Multiplayer");
        GuestRoleButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        if (GuestRoleButton.IsChecked != true || HostRoleButton.IsChecked != false
            || GuestRoomCard.Visibility != Visibility.Visible || HostRoomCard.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Joining must show only the guest setup.");
        InviteInput = "smoke-invite";
        if (!JoinRoomButton.IsEnabled || !Equals(JoinRoomButton.Content, "加入并启动"))
            throw new InvalidOperationException("Joining with no game running must offer to start it.");
        JoinRoom_Click(this, new RoutedEventArgs());
        if (!HasRoomDiagnostic || !RoomDiagnosticDetails.Contains("邀请码有误", StringComparison.Ordinal))
            throw new InvalidOperationException("An invalid invite must leave a safe diagnostic on the multiplayer page.");
        var runningGame = new GameVersion("1.21.11", "", "", "原版", null, true, null);
        _runningGame = runningGame;
        IsGameRunning = true;
        if (!JoinRoomButton.IsEnabled || !Equals(JoinRoomButton.Content, "加入房间")
            || CanChooseHostVersion || !ReferenceEquals(HostRoomVersion, runningGame)
            || !ReferenceEquals(await ResolveJoiningVersionAsync(Describe(runningGame), runningGame, _lifetime.Token), runningGame))
            throw new InvalidOperationException("Multiplayer must reuse the running game and lock the host version picker.");
        var rejectedMismatch = false;
        try { await ResolveJoiningVersionAsync(Describe(runningGame) with { Pack = "Smoke Pack", PackVersion = "1" }, runningGame, _lifetime.Token); }
        catch (InvalidDataException) { rejectedMismatch = true; }
        if (!rejectedMismatch) throw new InvalidOperationException("Joining must reject a mismatched running game.");
        _runningGame = null;
        IsGameRunning = false;
        InviteInput = "";
        HostRoleButton.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        if (HostRoleButton.IsChecked != true || GuestRoleButton.IsChecked != false
            || HostRoomCard.Visibility != Visibility.Visible || GuestRoomCard.Visibility != Visibility.Collapsed
            || RoomLatencyCard.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Hosting must show only the host setup.");
        if (HostVersionList.Items.Count != Versions.Count(IsHostable) || !Equals(HostVersionList.SelectedItem, HostRoomVersion))
            throw new InvalidOperationException("The host version picker must show the available multiplayer versions.");
        if (HostRoomVersions.FirstOrDefault(version => version != HostRoomVersion) is { } otherHost)
        {
            var previous = SelectedVersion;
            HostVersionList.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, otherHost);
            if (SelectedVersion != otherHost || HostRoomVersion != otherHost || !CanHostRoom)
                throw new InvalidOperationException("Selecting a host version must change the launch target.");
            SelectedVersion = previous;
        }
        Ipv6DirectOption.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        if (!UseIpv6Direct || CanChooseSharedRelay || !HostTransportHint.Contains("IPv6"))
            throw new InvalidOperationException("IPv6 hosting must select direct mode and disable manual relay selection.");
        Ipv6DirectOption.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
        var oldPlayer = PlayerName;
        var smokePlayer = oldPlayer == "MCL_Smoke" ? "MCL_Test" : "MCL_Smoke";
        PlayerName = smokePlayer;
        if (!HasUnsavedSettings) throw new InvalidOperationException("Editing the player name must mark settings as edited.");
        PlayerName = oldPlayer;
        if (HasUnsavedSettings) throw new InvalidOperationException("Reverting the edit must clear unsaved settings.");
        PlayerName = smokePlayer;
        SaveCurrentSettings();
        if (HasUnsavedSettings || _store.Load().PlayerName != smokePlayer) throw new InvalidOperationException("Settings did not persist.");
        PlayerName = oldPlayer;
        SaveCurrentSettings();
        await ScanVersionsAsync();
        if (HasUnsavedSettings) throw new InvalidOperationException("Refreshing the local versions must not mark settings as edited.");
        HomeNav.IsChecked = true;
        Navigate("Home");
        await _defaultAvatarTask;
        if (!Equals(SidebarAvatarImage.Source, SidebarAvatar))
            throw new InvalidOperationException("The sidebar must display the local skin avatar or the available default.");
        await RefreshHomeSavesAsync();
        if (HomeSavePicker.Items.Count != HomeSaves.Count || !Equals(HomeSavePicker.SelectedItem, SelectedHomeSave))
            throw new InvalidOperationException("Home save picker must display the selected game's worlds.");
        if (HomeSaves.Count > 1 && SelectedHomeSave is { } firstSave)
        {
            var launchTarget = SelectedVersion;
            var otherSave = HomeSaves.First(save => save != firstSave);
            HomeSavePicker.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, otherSave);
            if (SelectedHomeSave != otherSave || SelectedVersion != launchTarget)
                throw new InvalidOperationException("Changing the save preview must leave the launch target unchanged.");
            HomeSavePicker.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, firstSave);
        }
    }

    public void WriteSmokeResult(string text)
    {
        Directory.CreateDirectory(_store.DataDirectory);
        File.WriteAllText(Path.Combine(_store.DataDirectory, "ui-smoke-result.txt"), text);
    }

    public void SelectSmokePage(string page)
    {
        var button = page switch { "Versions" => VersionsNav, "Downloads" => DownloadsNav, "Modpacks" => ModpacksNav, "Multiplayer" => MultiplayerNav, "Appearance" => AppearanceNav, "Settings" => SettingsNav, "LauncherSettings" => LauncherSettingsNav, "Logs" => LogsNav, _ => HomeNav };
        button.IsChecked = true;
        Navigate(page);
    }
}
