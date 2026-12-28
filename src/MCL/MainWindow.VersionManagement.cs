using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Animation;
using MCL.Services;

namespace MCL;

public partial class MainWindow
{
    private const string ManageModsRoute = "ManageMods";
    private readonly VersionManagementService _versionManager;
    private bool _isDeletingVersion;
    private CancellationTokenSource? _modInstallCancellation;
    internal string? CurseForgeApiKey { get; set; }
    internal bool CanModifyManagedMods => !IsBusy && CanWriteManagedMods;
    private bool CanWriteManagedMods => !_closing && !IsGameRunning && !_launcher.IsRunning
        && !MultiplayerActive && !IsInstalling && !PackInProgress && !IsDownloadingUpdate;
    public bool CanOpenVersionFolder => !IsBusy && SelectedVersion is not null;
    public bool CanDeleteVersion => !IsBusy && !_isDeletingVersion && !IsGameRunning && !_launcher.IsRunning && SelectedVersion is not null;
    public string ManagedVersionTitle => SelectedVersion?.DisplayName ?? "选择一个版本";
    public string ManagedMinecraftVersion => SelectedVersion?.ModpackMinecraft ?? SelectedVersion?.Id ?? "";
    public string ManagedVersionArtwork => (SelectedVersion?.ModpackName, ManagedMinecraftVersion) switch
    {
        ("Closing Song1.6.8", "1.20.1") => "/MCL;component/Assets/closing-song-twilight.jpg",
        (_, "26.3") => "/MCL;component/Assets/autumn-camp.jpg",
        (_, "1.21.11") => "/MCL;component/Assets/canyon-riders.jpg",
        (_, "1.20.1") => "/MCL;component/Assets/cherry-trails.jpg",
        (_, "1.19.4") => "/MCL;component/Assets/wild-marsh.jpg",
        (_, "1.16.3") => "/MCL;component/Assets/nether-cavern.jpg",
        _ => "/MCL;component/Assets/spring-valley.jpg"
    };
    public string ManagedVersionLoader => SelectedVersion?.ModpackLoader ?? SelectedVersion?.Kind ?? "";
    public bool ManagedVersionNeedsAttention => SelectedVersion is { IsValid: false };
    public bool ManagedVersionIsModpack => SelectedVersion?.ModpackName is not null;
    public bool ManagedVersionHasModsLoader => SelectedVersion is { IsValid: true, ModpackName: not null, ModpackLoader: not null };
    public string SaveScopeHint => ManagedVersionIsModpack
        ? "仅备份和恢复这个整合包的存档。"
        : "此游戏文件夹下的原版共用同一个存档目录。";
    public bool ManagedVersionHasPackVersion => SelectedVersion?.ModpackVersion is { Length: > 0 } version
        && !version.StartsWith("ZIP-", StringComparison.Ordinal);
    public string ManagedVersionPath => SelectedVersion is { } version
        ? version.ModpackName is null ? version.VersionDirectory : Path.Combine(version.VersionDirectory, "game") : "";
    public string VersionManagementHint => IsGameRunning || _launcher.IsRunning ? "游戏运行中，退出游戏后可以删除版本。" : "删除前会显示确认窗口，所选版本文件夹将移入回收站。";

    private void NotifyVersionManagement()
    {
        Notify(nameof(CanOpenVersionFolder), nameof(CanEditVersionLaunch), nameof(CanDeleteVersion), nameof(CanManageSaves), nameof(CanShareModpack), nameof(ManagedVersionTitle), nameof(ManagedVersionPath),
            nameof(CanRepairVersion), nameof(ManagedVersionHasModsLoader),
            nameof(ManagedMinecraftVersion), nameof(ManagedVersionArtwork), nameof(ManagedVersionLoader), nameof(ManagedVersionHasPackVersion),
            nameof(ManagedVersionNeedsAttention), nameof(ManagedVersionIsModpack), nameof(SaveScopeHint), nameof(VersionManagementHint), nameof(CanInstallUpdate));
        if (VersionManagementCard is not null) VersionManagementCard.Visibility = SelectedVersion is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AnimateVersionArtwork()
    {
        if (_currentPage != "Versions" || _loading || IsBusy || SelectedVersion is null
            || !IsLoaded || _offlinePreview || !AnimatePages) return;

        VersionArtwork.BeginAnimation(System.Windows.Media.Brush.OpacityProperty,
            new DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private async void DeleteSelectedVersion_Click(object sender, RoutedEventArgs e)
    {
        if (!CanDeleteVersion || SelectedVersion is not { } version) return;
        var directory = GameDirectoryResolver.Normalize(GameDirectory);
        await RunBusyAsync(async () =>
        {
            var info = await _versionManager.InspectAsync(directory, version, _lifetime.Token);
            var dialog = new VersionDeleteDialog(info) { Owner = this };
            if (dialog.ShowDialog() != true) { StatusMessage = "已取消删除版本。"; return; }
            _isDeletingVersion = true;
            NotifyVersionManagement();
            StatusMessage = $"正在将版本 {version.Id} 移入回收站…";
            try
            {
                await _versionManager.DeleteAsync(info, _lifetime.Token);
                await ScanVersionsAsync();
                try
                {
                    SaveCurrentSettings();
                    StatusMessage = $"版本 {version.Id} 已移入回收站，版本列表已刷新。";
                }
                catch (Exception ex)
                {
                    _log.Warn("版本已移除，但启动设置未保存：" + ex.Message);
                    StatusMessage = "版本已移入回收站，启动设置暂未保存，可在设置中重试。";
                }
                _log.Info($"已将版本 {version.Id} 移入回收站。");
            }
            finally { _isDeletingVersion = false; NotifyVersionManagement(); }
        });
    }

    private void ManageMods_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || !ManagedVersionHasModsLoader || SelectedVersion is not { } version) return;
        try
        {
            var runtime = LocalContentArchive.RuntimeDirectory(GameDirectoryResolver.Normalize(GameDirectory), version);
            VersionsNav.IsChecked = true;
            CloseModManagerPage();
            ModManagerContent.Content = new ModManagerPage(this, version, runtime);
            Navigate(ManageModsRoute);
        }
        catch (Exception ex) { ReportError("无法打开模组管理", ex); }
    }

    private void CloseModManagerPage()
    {
        if (ModManagerContent?.Content is not ModManagerPage page) return;
        ModManagerContent.Content = null;
        page.Dispose();
    }

    internal async Task InstallManagedModsAsync(IOnlineModSource client, string runtime, ModInstallPlan plan,
        IProgress<string> progress, CancellationToken ct)
    {
        if (!CanModifyManagedMods) throw new InvalidOperationException("请等待游戏、联机或当前任务结束后再安装模组。");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        _modInstallCancellation = cancellation;
        IsBusy = true;
        try
        {
            await Task.Run(() => ModInstallTransaction.InstallAsync(client, runtime, plan, () => CanWriteManagedMods,
                progress, cancellation.Token), cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closing) StatusMessage = "已取消模组安装。";
            throw;
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested && !_closing)
        {
            _log.Warn($"取消模组安装后未能恢复：{ex.Message}");
            StatusMessage = ex.Message;
            throw;
        }
        finally
        {
            _modInstallCancellation = null;
            IsBusy = false;
        }
    }

    private void OpenVersionFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!CanOpenVersionFolder || SelectedVersion is not { } version) return;
        try
        {
            var root = GameDirectoryResolver.Normalize(GameDirectory);
            var expected = Path.GetFullPath(Path.Combine(root, "versions", version.Id));
            if (!string.Equals(Path.GetDirectoryName(expected), Path.Combine(root, "versions"), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(expected, Path.GetFullPath(version.VersionDirectory), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("版本目录已改变，请刷新列表后重试。");
            var folder = version.ModpackName is null ? expected : ModpackPaths.SafeTarget(expected, "game");
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("版本文件夹已不存在，请刷新列表。");
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) { ReportError("无法打开版本文件夹", ex); }
    }

    public void OpenVersions()
    {
        if (_currentPage == ManageModsRoute) Navigate("Versions");
        else VersionsNav.IsChecked = true;
    }
}
