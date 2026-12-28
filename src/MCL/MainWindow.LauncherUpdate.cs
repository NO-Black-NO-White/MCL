using System.Windows;
using MCL.Services;

namespace MCL;

public partial class MainWindow
{
    private static readonly LauncherUpdateService Updates = new(LauncherUpdateService.CreateClient());
    private readonly string? _updateExecutable = LauncherUpdateService.PortableExecutable;
    private LauncherRelease? _availableUpdate;
    private bool _checkingUpdate;
    private CancellationTokenSource? _updateDownload;
    private string? _pendingUpdateStage;
    private string? _updateMessage;

    public string LauncherSettingsNavText => _availableUpdate is null ? "启动器设置" : "启动器设置 · 有更新";
    public string UpdateStatus => _updateMessage ?? (_updateExecutable is null
        ? "发布包中的 MCL.exe 支持一键更新。"
        : "启动时检查 GitHub 正式版。");
    public bool CanCheckUpdate => !_offlinePreview && _updateExecutable is not null && !_checkingUpdate && !IsDownloadingUpdate;
    public bool HasLauncherUpdate => _availableUpdate is not null;
    public bool IsDownloadingUpdate => _updateDownload is not null;
    public bool CanInstallUpdate => CanCheckUpdate && HasLauncherUpdate && CanRestartForUpdate;

    private bool CanRestartForUpdate => !IsBusy && !IsGameRunning && !_launcher.IsRunning
        && !IsInstalling && !PackInProgress && !MultiplayerActive && !_isDeletingVersion;

    private void NotifyUpdate() => Notify(nameof(UpdateStatus), nameof(CanCheckUpdate), nameof(HasLauncherUpdate),
        nameof(IsDownloadingUpdate), nameof(CanInstallUpdate), nameof(LauncherSettingsNavText));

    private async void CheckLauncherUpdate_Click(object sender, RoutedEventArgs e) => await CheckLauncherUpdateAsync();

    internal async Task CheckLauncherUpdateAsync(bool automatic = false)
    {
        if (!CanCheckUpdate || _closing) return;
        _checkingUpdate = true;
        _updateMessage = "正在检查 GitHub Release…";
        NotifyUpdate();
        try
        {
            _availableUpdate = await Updates.CheckAsync(LauncherUpdateService.CurrentVersion, _lifetime.Token);
            _updateMessage = _availableUpdate is { } release
                ? $"发现新版本 {release.Version} · {release.Size / 1048576d:0.0} MB。更新后将重新打开 MCL。"
                : "当前已是最新正式版。";
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            _updateMessage = ex is InvalidDataException ? ex.Message : "无法检查更新，请稍后重试。";
            _log.Warn($"启动器检查更新失败：{ex.Message}");
            if (!automatic) StatusMessage = _updateMessage;
        }
        finally
        {
            _checkingUpdate = false;
            if (!_closing) NotifyUpdate();
        }
    }

    private async void InstallLauncherUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!CanInstallUpdate || _availableUpdate is not { } release || _updateExecutable is not { } executable) return;
        string? stage = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateDownload = cancellation;
        IsBusy = true;
        _updateMessage = "正在下载更新…";
        NotifyUpdate();
        try
        {
            stage = LauncherUpdateInstaller.CreateStage(executable);
            var progress = new Progress<int>(percent =>
            {
                if (_updateDownload != cancellation) return;
                _updateMessage = percent == 100 ? "正在校验和解压更新…" : $"正在下载更新 · {percent}%";
                Notify(nameof(UpdateStatus));
            });
            await Task.Run(async () =>
            {
                await Updates.StageAsync(release, stage, progress, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                LauncherUpdateInstaller.CopyHelper(executable, stage);
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _updateDownload = null;
            IsBusy = false;
            _pendingUpdateStage = stage;
            _updateMessage = "更新已准备好。";
            Close();
            if (_closing) stage = null;
            else if (_updateMessage == "更新已准备好。") _updateMessage = "已取消重启，可以再次点击更新。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _updateMessage = "已取消启动器更新。";
        }
        catch (Exception ex)
        {
            _updateMessage = $"无法准备更新：{ex.Message}";
            _log.Warn(_updateMessage);
        }
        finally
        {
            _updateDownload = null;
            _pendingUpdateStage = null;
            if (stage is not null) LauncherUpdateInstaller.TryClean(stage);
            if (!_closing)
            {
                IsBusy = false;
                NotifyUpdate();
            }
        }
    }

    private void CancelLauncherUpdate_Click(object sender, RoutedEventArgs e) => _updateDownload?.Cancel();

    private bool StartPreparedUpdate()
    {
        if (_pendingUpdateStage is not { } stage) return true;
        if (!CanRestartForUpdate)
        {
            _updateMessage = "请等待当前任务结束，并关闭游戏和联机房间后重试。";
            return false;
        }
        try
        {
            LauncherUpdateInstaller.StartHelper(stage, _store.DataDirectory);
            return true;
        }
        catch (Exception ex)
        {
            _updateMessage = $"无法启动更新助手：{ex.Message}";
            _log.Warn(_updateMessage);
            return false;
        }
    }
}
