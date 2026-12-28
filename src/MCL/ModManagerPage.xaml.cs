using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MCL.Models;
using MCL.Services;

namespace MCL;

public partial class ModManagerPage : UserControl, INotifyPropertyChanged, IDisposable
{
    private readonly MainWindow _owner;
    private readonly string _runtime;
    private readonly bool _forge;
    private readonly CancellationTokenSource _lifetime = new();
    private List<InstalledMod> _mods = [];
    private bool _loaded;
    private bool _started;
    public bool AllowChanges => CanWriteOnline && _onlineWork is null;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal ModManagerPage(MainWindow owner, GameVersion version, string runtime)
    {
        _owner = owner;
        _runtime = runtime;
        _forge = version.ModpackLoader?.StartsWith("Forge ", StringComparison.Ordinal) == true;
        _target = OnlineModTarget.For(version);
        InitializeComponent();
        PackTitle.Text = version.DisplayName;
        InstanceLabel.Text = $"Minecraft {version.ModpackMinecraft} · {(_forge ? version.ModpackLoader : $"Fabric {version.ModpackLoader}")}";
        OnlineTab.IsEnabled = _target is not null;
        _onlineReady = true;
        _owner.PropertyChanged += OwnerActivityChanged;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started || _lifetime.IsCancellationRequested) return;
        _started = true;
        Query.Focus();
        var ct = _lifetime.Token;
        try
        {
            if (CanWriteOnline)
                await Task.Run(() => ModInstallTransaction.RecoverIfNeeded(_runtime), ct);
            await ReloadAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            EmptyText.Text = "无法读取模组";
            Summary.Text = ex.Message;
        }
    }

    private async Task ReloadAsync(CancellationToken ct)
    {
        _mods = await Task.Run(() => InstalledMods.Read(_runtime, _forge, ct), ct);
        ct.ThrowIfCancellationRequested();
        _loaded = true;
        Filter();
        UpdateOnlineControls();
    }

    private void Filter()
    {
        if (!_loaded) return;
        var query = Query.Text.Trim();
        var visible = _mods.Where(mod => mod.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || mod.JarName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        ModList.ItemsSource = visible;
        EmptyText.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _mods.Count == 0 ? "这个整合包还没有模组" : "没有找到匹配的模组";
        UpdateInstalledSummary();
    }

    private void UpdateInstalledSummary()
    {
        if (!_loaded) return;
        var enabled = _mods.Count(mod => mod.Enabled);
        Summary.Text = $"已启用 {enabled}  ·  已停用 {_mods.Count - enabled}"
            + (CanWriteOnline ? "" : "  ·  游戏、联机或其他任务进行中，仅可查看");
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: InstalledMod mod }) return;
        if (_onlineWork is not null) { Summary.Text = "请先完成或取消在线下载操作。"; return; }
        var index = _mods.IndexOf(mod);
        if (index < 0) return;
        try
        {
            _mods[index] = InstalledMods.Toggle(_runtime, mod, !AllowChanges);
            Filter();
            ModList.SelectedItem = _mods[index];
            ModList.ScrollIntoView(_mods[index]);
        }
        catch (Exception ex) { Summary.Text = ex.Message; }
    }

    private void Query_Changed(object sender, TextChangedEventArgs e) => Filter();

    private void OwnerActivityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindow.ActivityIsReady)) return;
        UpdateInstalledSummary();
        UpdateOnlineControls();
    }

    private void BackToVersions_Click(object sender, RoutedEventArgs e) => _owner.OpenVersions();

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        _owner.PropertyChanged -= OwnerActivityChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
