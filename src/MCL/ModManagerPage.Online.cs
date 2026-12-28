using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MCL.Services;

namespace MCL;

public partial class ModManagerPage
{
    private readonly OnlineModTarget? _target;
    private IOnlineModSource? _online = ModrinthClient.Shared;
    private CancellationTokenSource? _onlineWork;
    private ModInstallPlan? _onlinePlan;
    private bool _onlineReady;
    private bool _onlineVisited;
    private string _searchedQuery = "";
    private int _offset;
    private int _totalHits;
    private bool CanWriteOnline => _owner.CanModifyManagedMods;

    private async void ManagerTabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_onlineReady || e.Source != ManagerTabs || ManagerTabs.SelectedItem != OnlineTab || _onlineVisited || _target is null) return;
        _onlineVisited = true;
        await SearchOnlineAsync("", 0);
        if (!_lifetime.IsCancellationRequested && ManagerTabs.SelectedItem == OnlineTab) OnlineQuery.Focus();
    }

    private async void SearchOnline_Click(object sender, RoutedEventArgs e) => await SearchOnlineAsync(OnlineQuery.Text.Trim(), 0);

    private async void OnlineSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_onlineReady || e.Source != OnlineSource || _onlineWork is not null) return;
        var curseForge = OnlineSource.SelectedIndex == 1;
        var key = _owner.CurseForgeApiKey ?? Environment.GetEnvironmentVariable("MCL_CURSEFORGE_API_KEY")?.Trim();
        _online = curseForge ? CurseForgeClient.ValidKey(key) ? CurseForgeClient.Create(key!) : null : ModrinthClient.Shared;
        CurseForgeKeyPanel.Visibility = curseForge ? Visibility.Visible : Visibility.Collapsed;
        SearchOnlineButton.Content = curseForge ? "搜索 CurseForge" : "搜索 Modrinth";
        ResetOnlineResults();
        if (_online is null)
        {
            OnlineStatus.Text = "输入 CurseForge API Key 后可搜索。密钥仅保留在本次启动器会话。";
            CurseForgeKey.Focus();
        }
        else await SearchOnlineAsync(OnlineQuery.Text.Trim(), 0);
    }

    private async void UseCurseForgeKey_Click(object sender, RoutedEventArgs e) => await UseCurseForgeKeyAsync();

    private async void CurseForgeKey_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await UseCurseForgeKeyAsync();
    }

    private async Task UseCurseForgeKeyAsync()
    {
        if (OnlineSource.SelectedIndex != 1 || _onlineWork is not null) return;
        var key = CurseForgeKey.Password.Trim();
        CurseForgeKey.Clear();
        if (!CurseForgeClient.ValidKey(key))
        {
            OnlineStatus.Text = "请输入有效格式的 CurseForge API Key。";
            return;
        }
        _owner.CurseForgeApiKey = key;
        _online = CurseForgeClient.Create(key);
        ResetOnlineResults();
        await SearchOnlineAsync(OnlineQuery.Text.Trim(), 0);
    }

    private async void OnlineQuery_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchOnlineAsync(OnlineQuery.Text.Trim(), 0);
    }

    private async void PreviousResults_Click(object sender, RoutedEventArgs e) =>
        await SearchOnlineAsync(_searchedQuery, Math.Max(0, _offset - OnlineModSearch.PageSize));

    private async void NextResults_Click(object sender, RoutedEventArgs e) =>
        await SearchOnlineAsync(_searchedQuery, _offset + OnlineModSearch.PageSize);

    private async Task SearchOnlineAsync(string query, int offset)
    {
        if (_target is not { } target || _online is not { } source) return;
        await RunOnlineAsync($"正在搜索 {source.Name}…", async ct =>
        {
            var page = await source.SearchAsync(target, query, offset, ct);
            ct.ThrowIfCancellationRequested();
            _searchedQuery = query;
            _offset = offset;
            _totalHits = page.TotalHits;
            OnlineResults.ItemsSource = page.Hits;
            ClearOnlineProject();
            SearchPage.Text = page.TotalHits == 0 ? "" : $"第 {offset / OnlineModSearch.PageSize + 1} 页";
            OnlineStatus.Text = page.Hits.Length == 0 ? "本页没有匹配当前实例的客户端模组。" : "选择一个模组查看兼容版本。";
            if (!CanWriteOnline) OnlineStatus.Text += " 游戏或联机进行中，仅可浏览。";
        });
    }

    private async void OnlineResults_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_onlineReady || _onlineWork is not null || _target is not { } target || _online is not { } source
            || OnlineResults.SelectedItem is not OnlineModProject project) return;
        ClearOnlineProject();
        OnlineProjectTitle.Text = project.Title;
        await RunOnlineAsync("正在检查兼容版本…", async ct =>
        {
            var versions = await source.VersionsAsync(target, project.ProjectId, ct);
            ct.ThrowIfCancellationRequested();
            OnlineVersions.ItemsSource = versions;
            OnlineVersions.SelectedIndex = versions.Length == 0 ? -1 : 0;
            OnlineStatus.Text = versions.Length == 0 ? "没有找到适配此实例的版本。" : CanWriteOnline
                ? "选择版本后检查必需前置和已知冲突。" : "请结束游戏或联机后再安装。";
        });
    }

    private void OnlineVersion_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_onlineReady) return;
        ClearPlan();
        UpdateOnlineControls();
    }

    private async void PlanOnline_Click(object sender, RoutedEventArgs e)
    {
        if (!CanWriteOnline || _target is not { } target || _online is not { } source
            || OnlineVersions.SelectedItem is not OnlineModVersion version) return;
        await RunOnlineAsync("正在核对必需前置和已安装模组…", async ct =>
        {
            ClearPlan();
            var planner = new OnlineModPlanner(source, target, _runtime);
            var plan = await Task.Run(() => planner.PlanAsync(version, ct), ct);
            ct.ThrowIfCancellationRequested();
            _onlinePlan = plan;
            var lines = plan.Entries.Select(entry => entry.Description).ToList();
            if (plan.Conflicts.Count > 0)
            {
                lines.Add("");
                lines.Add("需要先处理");
                lines.AddRange(plan.Conflicts);
            }
            InstallPlanText.Text = string.Join(Environment.NewLine, lines);
            OnlineStatus.Text = plan.Conflicts.Count != 0 ? "请先处理清单中的冲突。" : plan.Downloads.Any()
                ? "确认清单后点击「安装」。提交前还会核对 JAR 中的模组 ID。" : "清单中的模组均已启用。";
        });
    }

    private async void InstallOnline_Click(object sender, RoutedEventArgs e)
    {
        if (!CanWriteOnline || _online is not { } source || _onlinePlan is not { Conflicts.Count: 0 } plan || !plan.Downloads.Any()) return;
        await RunOnlineAsync("正在准备安装…", async ct =>
        {
            var progress = new Progress<string>(message =>
            {
                if (_onlineWork is { } active && active.Token == ct && !ct.IsCancellationRequested) OnlineStatus.Text = message;
            });
            try
            {
                await _owner.InstallManagedModsAsync(source, _runtime, plan, progress, ct);
                if (!_lifetime.IsCancellationRequested)
                {
                    await ReloadAsync(_lifetime.Token);
                    OnlineStatus.Text = $"已安装 {plan.Downloads.Count()} 个模组，可在「已安装」中查看。";
                }
            }
            finally { if (!_lifetime.IsCancellationRequested) ClearPlan(); }
        });
    }

    private void CancelOnline_Click(object sender, RoutedEventArgs e) => _onlineWork?.Cancel();

    private async Task RunOnlineAsync(string status, Func<CancellationToken, Task> action)
    {
        if (_onlineWork is not null || _lifetime.IsCancellationRequested) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _onlineWork = cancellation;
        OnlineStatus.Text = status;
        UpdateOnlineControls();
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_lifetime.IsCancellationRequested) OnlineStatus.Text = "操作已取消。";
        }
        catch (OperationCanceledException) { if (!_lifetime.IsCancellationRequested) OnlineStatus.Text = $"{_online?.Name} 请求超时，请重试。"; }
        catch (HttpRequestException ex) { if (!_lifetime.IsCancellationRequested) OnlineStatus.Text = $"无法访问 {_online?.Name}：{ex.Message}"; }
        catch (Exception ex)
        {
            if (!_lifetime.IsCancellationRequested) OnlineStatus.Text = ex.Message;
        }
        finally
        {
            _onlineWork = null;
            if (!_lifetime.IsCancellationRequested) UpdateOnlineControls();
        }
    }

    private void ResetOnlineResults()
    {
        _searchedQuery = "";
        _offset = _totalHits = 0;
        SearchPage.Text = "";
        OnlineResults.ItemsSource = null;
        ClearOnlineProject();
        UpdateOnlineControls();
    }

    private void ClearOnlineProject()
    {
        OnlineProjectTitle.Text = "选择一个模组";
        OnlineVersions.ItemsSource = null;
        ClearPlan();
    }

    private void ClearPlan()
    {
        _onlinePlan = null;
        InstallPlanText.Text = "";
    }

    private void UpdateOnlineControls()
    {
        var idle = _onlineWork is null;
        var connected = idle && _online is not null;
        OnlineSource.IsEnabled = CurseForgeKey.IsEnabled = UseCurseForgeKey.IsEnabled = idle;
        OnlineQuery.IsEnabled = idle;
        SearchOnlineButton.IsEnabled = OnlineResults.IsEnabled = connected;
        OnlineVersions.IsEnabled = connected && OnlineVersions.Items.Count > 0;
        PreviousResults.IsEnabled = connected && _offset > 0;
        NextResults.IsEnabled = connected && _offset + OnlineModSearch.PageSize < _totalHits;
        PlanButton.IsEnabled = connected && _loaded && CanWriteOnline && OnlineVersions.SelectedItem is OnlineModVersion;
        InstallButton.IsEnabled = connected && CanWriteOnline && _onlinePlan is { Conflicts.Count: 0 } plan && plan.Downloads.Any();
        CancelOnlineButton.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        PropertyChanged?.Invoke(this, new(nameof(AllowChanges)));
    }
}
