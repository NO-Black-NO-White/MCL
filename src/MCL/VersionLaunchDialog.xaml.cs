using System.Globalization;
using System.Windows;
using Microsoft.Win32;
using MCL.Models;
using MCL.Services;

namespace MCL;

public partial class VersionLaunchDialog : Window
{
    private readonly JavaDiscovery _discovery;
    private readonly int _requiredJava;
    private readonly int _globalMemory;
    private readonly Action<VersionLaunchProfile> _save;
    private CancellationTokenSource? _validation;

    internal VersionLaunchDialog(GameVersion version, VersionLaunchProfile profile, int globalMemory,
        JavaDiscovery discovery, Action<VersionLaunchProfile> save, string? loadError)
    {
        _discovery = discovery;
        _requiredJava = version.RequiredJava;
        _globalMemory = globalMemory;
        _save = save;
        InitializeComponent();
        VersionTitle.Text = version.DisplayName;
        MemoryHint.Text = $"留空沿用全局的 {globalMemory} MB。";
        JavaHint.Text = $"此版本需要 Java {_requiredJava}。";
        JvmInput.MaxLength = GameInput.MaxLength = VersionLaunchProfile.MaxArgumentLength;
        LoadFields(profile);
        ValidationMessage.Text = loadError ?? "";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        MainWindow.ApplyWindowCaption(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _validation?.Cancel();
        base.OnClosed(e);
    }

    private void LoadFields(VersionLaunchProfile profile)
    {
        MemoryInput.Text = profile.MemoryMb?.ToString(CultureInfo.InvariantCulture) ?? "";
        JavaPathInput.Text = profile.JavaPath;
        var radio = profile.JavaMode switch
        {
            VersionJavaMode.Automatic => AutoJava,
            VersionJavaMode.Custom => CustomJava,
            _ => InheritJava
        };
        radio.IsChecked = true;
        JvmInput.Text = profile.JvmArguments;
        GameInput.Text = profile.GameArguments;
    }

    private void BrowseJava_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "为此版本选择 Java",
            Filter = "Java 程序 (java.exe;javaw.exe)|java.exe;javaw.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) JavaPathInput.Text = dialog.FileName;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        LoadFields(VersionLaunchProfile.Inherited);
        ValidationMessage.Text = "点击「保存」应用默认设置。";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_validation is not null) return;
        using var validation = new CancellationTokenSource();
        _validation = validation;
        Fields.IsEnabled = SaveButton.IsEnabled = ResetButton.IsEnabled = false;
        try
        {
            var memory = VersionLaunchProfile.ParseMemory(MemoryInput.Text);
            var mode = CustomJava.IsChecked == true ? VersionJavaMode.Custom
                : AutoJava.IsChecked == true ? VersionJavaMode.Automatic : VersionJavaMode.Inherit;
            var path = mode == VersionJavaMode.Custom ? JavaPathInput.Text.Trim().Trim('"') : "";
            var profile = new VersionLaunchProfile(memory, mode, path, JvmInput.Text.Trim(), GameInput.Text.Trim());
            profile.ParseArguments();
            if (mode == VersionJavaMode.Custom)
            {
                if (path.Length == 0) throw new InvalidDataException("请选择此版本的 Java 程序，或切换 Java 模式。");
                ValidationMessage.Text = "正在检查指定的 Java…";
                var java = await _discovery.InspectAsync(path, validation.Token);
                validation.Token.ThrowIfCancellationRequested();
                if (java is null) throw new InvalidDataException("指定路径未返回有效的 Java 版本，请选择可用的 java.exe。");
                if (!VersionLaunchProfile.FitsJava(java, _requiredJava, profile.EffectiveMemory(_globalMemory)))
                    throw new InvalidDataException($"需要 Java {_requiredJava} 或更高版本。使用 32 位 Java 时，最大内存不能超过 1536 MB。");
            }
            _save(profile);
            DialogResult = true;
        }
        catch (OperationCanceledException) when (validation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ValidationMessage.Text = ex.Message;
        }
        finally
        {
            _validation = null;
            if (!validation.IsCancellationRequested)
                Fields.IsEnabled = SaveButton.IsEnabled = ResetButton.IsEnabled = true;
        }
    }
}
