using System.Text.Json;
using System.Windows;
using MCL.Models;
using MCL.Services;

namespace MCL;

public partial class MainWindow
{
    private readonly VersionLaunchProfileStore _versionLaunchProfiles;
    private VersionLaunchProfile _selectedLaunchProfile = VersionLaunchProfile.Inherited;
    private string? _versionProfileReadError;

    public string VersionMemorySummary => $"{_selectedLaunchProfile.EffectiveMemory(MemoryMb):N0} MB";
    public bool CanEditVersionLaunch => !IsBusy && SelectedVersion is not null;

    private void ReadSelectedVersionProfile()
    {
        _selectedLaunchProfile = VersionLaunchProfile.Inherited;
        _versionProfileReadError = null;
        if (SelectedVersion is { } version)
        {
            try { _selectedLaunchProfile = _versionLaunchProfiles.Load(version); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _versionProfileReadError = "无法读取旧的版本设置。保存会重新写入此版本的设置。";
                _log.Warn($"无法读取版本 {version.Id} 的启动设置：{ex.Message}");
            }
        }
        Notify(nameof(VersionMemorySummary));
    }

    private void EditVersionLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (CanEditVersionLaunch && SelectedVersion is { } version) EditVersionLaunch(version);
    }

    private void EditVersionLaunch(GameVersion version)
    {
        ReadSelectedVersionProfile();
        var dialog = new VersionLaunchDialog(version, _selectedLaunchProfile, MemoryMb, _javaDiscovery,
            profile => _versionLaunchProfiles.Save(version, profile), _versionProfileReadError) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        ReadSelectedVersionProfile();
        NotifyJava();
        if (_launchFailure is { } failure && failure.Directory == version.VersionDirectory
            && failure.Problem.Fix is LaunchFix.VersionSettings or LaunchFix.Java or LaunchFix.Memory)
        {
            _launchFailure = null;
            NotifyLaunchProblem();
        }
        StatusMessage = $"「{version.DisplayName}」的版本设置已保存，下次启动生效。";
    }

    private (VersionLaunchProfile Profile, VersionLaunchArguments Arguments) ReadVersionLaunch(GameVersion version)
    {
        try
        {
            var profile = _versionLaunchProfiles.Load(version);
            return (profile, profile.ParseArguments());
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new GameLaunchProblemException("版本启动设置无法使用，请打开「独立版本设置」检查并重新保存。",
                LaunchFix.VersionSettings, inner: ex);
        }
    }
}
