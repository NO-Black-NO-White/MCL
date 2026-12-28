using System.Windows;
using Microsoft.Win32;
using MCL.Models;
using MCL.Services;

namespace MCL;

public partial class MainWindow
{
    private readonly JavaDiscovery _javaDiscovery = new();
    private IReadOnlyList<JavaInstallation> _installedJava = [];
    private JavaInstallation? _configuredJava;
    private bool _autoMatchJava;
    private string _javaPath;

    public bool AutoMatchJava
    {
        get => _autoMatchJava;
        set
        {
            if (!Set(ref _autoMatchJava, value)) return;
            NotifySettingsChanged();
            NotifyJava();
        }
    }

    public string JavaPath
    {
        get => _javaPath;
        set
        {
            if (!Set(ref _javaPath, value)) return;
            _configuredJava = null;
            NotifySettingsChanged();
            NotifyJava();
        }
    }

    public string JavaSummary => SelectedVersion is { IsValid: true } ? VersionJavaText : "选择游戏版本后匹配";

    public bool VersionNeedsJava => SelectedVersion is { IsValid: true } version
        && _selectedLaunchProfile.JavaMode != VersionJavaMode.Custom && FindVersionJava(version) is null;
    public string VersionJavaText => SelectedVersion is { IsValid: true } version
        ? _selectedLaunchProfile.JavaMode == VersionJavaMode.Custom ? "使用版本指定的 Java"
            : FindVersionJava(version) is { } installation ? DescribeJava(installation) : $"缺少 Java {version.RequiredJava}"
        : "—";
    public string InstallJavaButtonText => SelectedVersion is { } version ? $"安装 Java {version.RequiredJava}" : "安装 Java";

    public string JavaDetail
    {
        get
        {
            if (!AutoMatchJava) return _configuredJava is { } configured
                ? $"手动选择：{DescribeJava(configured)}"
                : "选择 java.exe，或开启自动匹配。";
            var majors = _installedJava.Append(_configuredJava).OfType<JavaInstallation>()
                .Where(java => java.Is64Bit).Select(java => java.MajorVersion).Distinct().Order();
            var detected = string.Join("、", majors);
            return detected.Length == 0 ? "尚未检测到 64 位 Java。" : $"已检测到 64 位 Java {detected}。";
        }
    }

    private static string DescribeJava(JavaInstallation java) => $"Java {java.MajorVersion} · {(java.Is64Bit ? "64" : "32")} 位";

    private JavaInstallation? FindVersionJava(GameVersion version) => FindMatchingJava(version.RequiredJava,
        _selectedLaunchProfile.JavaMode == VersionJavaMode.Automatic || AutoMatchJava, _selectedLaunchProfile.EffectiveMemory(MemoryMb));

    private JavaInstallation? FindMatchingJava(int required) => FindMatchingJava(required, AutoMatchJava, MemoryMb);

    private JavaInstallation? FindMatchingJava(int required, bool automatic, int memoryMb) => automatic
        ? JavaDiscovery.Matches(_configuredJava, required) ? _configuredJava
            : _installedJava.FirstOrDefault(candidate => JavaDiscovery.Matches(candidate, required))
        : _configuredJava is { } configured && VersionLaunchProfile.FitsJava(configured, required, memoryMb) ? configured
            : _installedJava.FirstOrDefault(candidate => JavaDiscovery.Matches(candidate, required)
                && candidate.Path.Equals(JavaRuntimeInstaller.Executable(ManagedJavaRoot, required), StringComparison.OrdinalIgnoreCase));

    private string ManagedJavaRoot => JavaRuntimeInstaller.RuntimeRoot(_store.DataDirectory);

    private void NotifyJava()
    {
        Notify(nameof(JavaSummary), nameof(JavaDetail), nameof(VersionNeedsJava), nameof(VersionJavaText), nameof(InstallJavaButtonText));
        if (_selectedInstallInfo is { } info) RemoteJava = FormatRemoteJava(info.RequiredJava);
    }

    private async Task ScanJavaAsync(CancellationToken ct)
    {
        var scan = _javaDiscovery.FindAsync(ct, ManagedJavaRoot);
        var configured = _javaDiscovery.InspectAsync(JavaPath, ct);
        await Task.WhenAll(scan, configured);
        _installedJava = await scan;
        _configuredJava = await configured;
        NotifyJava();
    }

    private async Task<JavaInstallation> ResolveJavaForLaunchAsync(GameVersion version, VersionLaunchProfile profile,
        int memoryMb, CancellationToken ct)
    {
        if (profile.JavaMode == VersionJavaMode.Custom)
        {
            var java = await _javaDiscovery.InspectAsync(profile.JavaPath, ct);
            if (java is not null && VersionLaunchProfile.FitsJava(java, version.RequiredJava, memoryMb)) return java;
            throw new GameLaunchProblemException($"指定的 Java 无法用于此版本。请核对路径、Java {version.RequiredJava} 要求和 32 位 Java 的 1536 MB 上限。",
                LaunchFix.VersionSettings);
        }
        return await FindUsableJavaAsync(version.RequiredJava, ct, profile.JavaMode == VersionJavaMode.Automatic || AutoMatchJava, memoryMb)
            ?? throw new GameLaunchProblemException($"「{version.DisplayName}」需要 Java {version.RequiredJava}。请安装对应版本或检查 Java 设置。", LaunchFix.Java, version.RequiredJava);
    }

    private async Task<JavaInstallation?> FindUsableJavaAsync(int major, CancellationToken ct, bool automatic, int memoryMb)
    {
        if (!automatic)
        {
            _configuredJava = await _javaDiscovery.InspectAsync(JavaPath, ct);
            NotifyJava();
            if (_configuredJava is { } configured && VersionLaunchProfile.FitsJava(configured, major, memoryMb)) return configured;
        }

        var candidate = FindMatchingJava(major, automatic, memoryMb);
        if (candidate is not null && await _javaDiscovery.InspectAsync(candidate.Path, ct) is { } verified
            && JavaDiscovery.Matches(verified, major))
            return verified;

        await ScanJavaAsync(ct);
        return FindMatchingJava(major, automatic, memoryMb);
    }

    private async Task<JavaInstallation> EnsureJavaAsync(int major, IProgress<string> progress, CancellationToken ct,
        VersionLaunchProfile? profile = null)
    {
        if (await FindUsableJavaAsync(major, ct, profile?.JavaMode == VersionJavaMode.Automatic || AutoMatchJava,
            profile?.EffectiveMemory(MemoryMb) ?? MemoryMb) is { } existing) return existing;
        var installer = new JavaRuntimeInstaller(_store.DataDirectory, _javaDiscovery);
        var installed = await Task.Run(() => installer.InstallAsync(major, progress, ct), ct);
        _installedJava = _installedJava.Where(item => !item.Path.Equals(installed.Path, StringComparison.OrdinalIgnoreCase))
            .Prepend(installed).ToArray();
        NotifyJava();
        return installed;
    }

    private async void InstallVersionJava_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || !VersionNeedsJava || SelectedVersion is not { } version) return;
        await InstallJavaForVersionAsync(version, version.RequiredJava);
    }

    private async Task InstallJavaForVersionAsync(GameVersion version, int major)
    {
        await RunBusyAsync(async () =>
        {
            var progress = new Progress<string>(message => { if (!_closing && IsBusy) StatusMessage = message; });
            StatusMessage = $"正在检查 64 位 Java {major}…";
            var java = await EnsureJavaAsync(major, progress, _lifetime.Token, _versionLaunchProfiles.Load(version));
            if (_launchFailure is { } failure && failure.Directory == version.VersionDirectory && failure.Problem.Fix == LaunchFix.Java)
            {
                _launchFailure = null;
                NotifyLaunchProblem();
            }
            StatusMessage = $"{DescribeJava(java)} 已就绪，可以启动 {version.DisplayName}。";
        });
    }

    private async void DetectJava_Click(object sender, RoutedEventArgs e) => await RunBusyAsync(async () =>
    {
        StatusMessage = "正在查找本机 Java…";
        await ScanJavaAsync(_lifetime.Token);
        StatusMessage = JavaDetail;
    });

    private async void BrowseJava_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择 Java 程序",
            Filter = "Java 程序 (java.exe;javaw.exe)|java.exe;javaw.exe",
            CheckFileExists = true
        };
        if (File.Exists(JavaPath)) dialog.InitialDirectory = Path.GetDirectoryName(JavaPath);
        if (dialog.ShowDialog(this) != true) return;
        await RunBusyAsync(async () =>
        {
            var installation = await _javaDiscovery.InspectAsync(dialog.FileName, _lifetime.Token)
                ?? throw new InvalidDataException("这个程序未能返回有效的 Java 版本，请选择可用的 java.exe。");
            JavaPath = installation.Path;
            _configuredJava = installation;
            NotifyJava();
            StatusMessage = "已检查 Java 路径，点击「保存设置」应用。";
        });
    }
}
