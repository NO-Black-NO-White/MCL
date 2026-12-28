using System.Windows;
using System.Windows.Controls;
using MCL.Models;
using MCL.Services;

namespace MCL;

public partial class ModManagerDialog : Window
{
    private readonly string _runtime;
    private readonly bool _forge;
    private readonly Func<bool> _isReadOnly;
    private readonly CancellationTokenSource _lifetime = new();
    private List<InstalledMod> _mods = [];
    private bool _loaded;
    public bool AllowChanges { get; }

    internal ModManagerDialog(GameVersion version, string runtime, Func<bool> isReadOnly)
    {
        _runtime = runtime;
        _forge = version.ModpackLoader?.StartsWith("Forge ", StringComparison.Ordinal) == true;
        _isReadOnly = isReadOnly;
        AllowChanges = !isReadOnly();
        _target = ModrinthTarget.For(version);
        InitializeComponent();
        PackTitle.Text = version.DisplayName;
        InstanceLabel.Text = $"Minecraft {version.ModpackMinecraft} · {(_forge ? version.ModpackLoader : $"Fabric {version.ModpackLoader}")}";
        OnlineTab.IsEnabled = _target is not null;
        _onlineReady = true;
    }

    private async void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        Query.Focus();
        var ct = _lifetime.Token;
        try
        {
            if (CanWriteOnline)
                await Task.Run(() => ModInstallTransaction.RecoverIfNeeded(_runtime), ct);
            await ReloadAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { EmptyText.Text = "无法读取模组"; Summary.Text = ex.Message; }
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
        var enabled = _mods.Count(mod => mod.Enabled);
        Summary.Text = $"已启用 {enabled}  ·  已停用 {_mods.Count - enabled}"
            + (AllowChanges ? "" : "  ·  游戏或联机进行中，仅可查看");
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: InstalledMod mod }) return;
        if (_onlineWork is not null) { Summary.Text = "请先完成或取消在线下载操作。"; return; }
        var index = _mods.IndexOf(mod);
        if (index < 0) return;
        try
        {
            _mods[index] = InstalledMods.Toggle(_runtime, mod, !AllowChanges || _isReadOnly());
            Filter();
            ModList.SelectedItem = _mods[index];
            ModList.ScrollIntoView(_mods[index]);
        }
        catch (Exception ex) { Summary.Text = ex.Message; }
    }

    private void Query_Changed(object sender, TextChangedEventArgs e) => Filter();

    private void Dialog_Closed(object? sender, EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
