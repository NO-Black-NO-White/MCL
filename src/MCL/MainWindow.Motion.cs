using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MCL;

public partial class MainWindow
{
    private static readonly string[] NavigationOrder = ["Home", "Versions", ManageModsRoute, "Downloads", "Modpacks", "Multiplayer", "Appearance", "Settings", "LauncherSettings", "Logs"];
    private int _pageDirection = 1;
    private readonly Dictionary<Button, (object? Content, CancellationTokenSource Timer)> _copyFeedback = [];
    private readonly HashSet<Button> _copyFades = [];
    public bool ActivityIsPulsing => PackInProgress || IsInstalling || MultiplayerActive;

    private void InitializeMotion()
    {
        MotionSettings.Current.Changed += MotionPolicyChanged;
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ActivityIsReady)) Notify(nameof(ActivityIsPulsing)); };
    }

    private void MotionPolicyChanged(object? sender, EventArgs e)
    {
        if (MotionSettings.Current.IsEnabled || _closing) return;
        ClearThemeReveal();
        PageContent.BeginAnimation(OpacityProperty, null);
        PageContent.Opacity = 1;
        PageShift.BeginAnimation(TranslateTransform.YProperty, null);
        PageShift.Y = 0;
        VersionArtwork.BeginAnimation(Brush.OpacityProperty, null);
        StopCharacterMotion(settle: true);
        MoveNavigationMarker();
        UpdateRoomMotion(animate: false);
        ClearCoverTransitions();
        ClearCopyFades();
    }

    private static void Slide(Animatable target, DependencyProperty property, double to, bool animate, int ms = 240, double? from = null, bool spring = false)
    {
        var start = from ?? (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        target.SetValue(property, to);
        if (!animate || !MotionSettings.Current.IsEnabled) return;
        target.BeginAnimation(property, new DoubleAnimation(start, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = spring ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 } : new QuarticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void NavigationHost_Loaded(object sender, RoutedEventArgs e) => MoveNavigationMarker(animate: false);
    private void MoveNavigationMarker(bool animate = true)
    {
        if (NavigationHost is null || !NavigationHost.IsLoaded) return;
        var section = _currentPage == ManageModsRoute ? "Versions" : _currentPage;
        var button = new[] { HomeNav, VersionsNav, DownloadsNav, ModpacksNav, MultiplayerNav, AppearanceNav, SettingsNav, LauncherSettingsNav, LogsNav }
            .FirstOrDefault(nav => (string)nav.Tag == section);
        if (button is null) return;
        var y = button.TranslatePoint(new Point(0, button.ActualHeight / 2 - ConnectedNavMarker.Height / 2), NavigationHost).Y;
        Slide(NavSlide, TranslateTransform.YProperty, y, animate && !_offlinePreview, spring: true);
        Slide(NavStretch, ScaleTransform.ScaleYProperty, 1, animate && !_offlinePreview, from: animate ? 1.28 : 1, spring: true);
    }

    private void RoomTabs_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRoomMotion(animate: false);
    private void UpdateRoomMotion(bool animate = true)
    {
        if (RoomTabs is null || !RoomTabs.IsLoaded) return;
        foreach (var surface in new FrameworkElement[] { HostRoomCard, GuestRoomCard })
        {
            surface.BeginAnimation(OpacityProperty, null);
            surface.Opacity = 1;
            if (surface.RenderTransform is TranslateTransform translation)
            {
                translation.BeginAnimation(TranslateTransform.XProperty, null);
                translation.X = 0;
            }
        }
        var button = ShowHostSetup ? HostRoleButton : GuestRoleButton;
        var x = button.TranslatePoint(new Point(button.ActualWidth / 2 - RoomTabMarker.Width / 2, 0), RoomTabs).X;
        Slide(RoomTabSlide, TranslateTransform.XProperty, x, animate && !_offlinePreview, 210);
        FrameworkElement card = ShowHostSetup ? HostRoomCard : GuestRoomCard;
        if (card.RenderTransform is not TranslateTransform shift) card.RenderTransform = shift = new TranslateTransform();
        Slide(shift, TranslateTransform.XProperty, 0, animate && !_offlinePreview, 210, ShowHostSetup ? -10 : 10);
        card.BeginAnimation(OpacityProperty, null);
        card.Opacity = 1;
        if (animate && AnimatePages && !_offlinePreview)
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(210)) { FillBehavior = FillBehavior.Stop }, HandoffBehavior.SnapshotAndReplace);
    }

    private async void ShowCopyFeedback(object sender)
    {
        if (sender is not Button button || _closing) return;
        object? original = button.Content;
        if (_copyFeedback.Remove(button, out var previous)) { original = previous.Content; previous.Timer.Cancel(); }
        var timer = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _copyFeedback[button] = (original, timer);
        button.SetCurrentValue(ContentControl.ContentProperty, "✓ 已复制");
        FadeCopyFeedback(button);
        try
        {
            await Task.Delay(1500, timer.Token);
            if (!_closing && _copyFeedback.TryGetValue(button, out var current) && current.Timer == timer)
            {
                button.SetCurrentValue(ContentControl.ContentProperty, original);
                FadeCopyFeedback(button);
                _copyFeedback.Remove(button);
            }
        }
        catch (OperationCanceledException) { }
        finally { timer.Dispose(); }
    }

    private void CancelCopyFeedback()
    {
        ClearCopyFades();
        foreach (var (button, feedback) in _copyFeedback)
        {
            feedback.Timer.Cancel();
            button.BeginAnimation(OpacityProperty, null);
            button.SetCurrentValue(ContentControl.ContentProperty, feedback.Content);
        }
        _copyFeedback.Clear();
    }

    private void FadeCopyFeedback(Button button)
    {
        if (!AnimatePages) return;
        _copyFades.Add(button);
        var fade = new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(100)) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => { _copyFades.Remove(button); button.BeginAnimation(OpacityProperty, null); };
        button.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private void ClearCopyFades()
    {
        foreach (var button in _copyFades) button.BeginAnimation(OpacityProperty, null);
        _copyFades.Clear();
    }
}
