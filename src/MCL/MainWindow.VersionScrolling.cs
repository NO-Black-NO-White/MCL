using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MCL;

public partial class MainWindow
{
    private void RevealSelectedVersion()
    {
        if (_currentPage != "Versions" || SelectedVersion is null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (!VersionList.IsVisible || SelectedVersion is not { } selected) return;
            SmoothScroll.Stop(VersionList);
            VersionList.ScrollIntoView(selected);
        });
    }

    // Preserve existing XAML entry points; the shared behavior owns wheel input.
    private void VersionList_PreviewMouseWheel(object sender, MouseWheelEventArgs e) { }
    private void VersionList_CancelWheelAnimation(object sender, RoutedEventArgs e) => SmoothScroll.Stop(VersionList);
}

public static class SmoothScroll
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, Attach));
    private static readonly DependencyProperty ControllerProperty = DependencyProperty.RegisterAttached("Controller", typeof(Controller), typeof(SmoothScroll));
    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);
    public static void Stop(DependencyObject d) => (d.GetValue(ControllerProperty) as Controller)?.Stop();
    private static void Attach(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement owner || owner.GetValue(ControllerProperty) is Controller) return;
        var controller = new Controller(owner);
        owner.SetValue(ControllerProperty, controller);
        owner.Loaded += controller.Load;
        owner.Unloaded += controller.Unload;
        if (owner.IsLoaded) controller.Load(owner, new RoutedEventArgs());
    }

    private sealed class Controller(FrameworkElement owner)
    {
        private ScrollViewer? _viewer;
        private bool _loaded;
        private bool _running;
        private double _target;
        private long _lastFrame;

        public void Load(object sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            owner.PreviewMouseWheel += Wheel;
            owner.PreviewMouseDown += Cancel;
            owner.PreviewKeyDown += CancelKey;
            owner.IsVisibleChanged += Visibility;
            owner.IsEnabledChanged += Visibility;
            MotionSettings.Current.Changed += Policy;
        }
        public void Unload(object sender, RoutedEventArgs e)
        {
            Stop();
            if (!_loaded) return;
            _loaded = false;
            owner.PreviewMouseWheel -= Wheel;
            owner.PreviewMouseDown -= Cancel;
            owner.PreviewKeyDown -= CancelKey;
            owner.IsVisibleChanged -= Visibility;
            owner.IsEnabledChanged -= Visibility;
            MotionSettings.Current.Changed -= Policy;
            _viewer = null;
        }
        private void Visibility(object sender, DependencyPropertyChangedEventArgs e) { if (!owner.IsVisible || !owner.IsEnabled) Stop(); }
        private void Policy(object? sender, EventArgs e) { if (!MotionSettings.Current.IsEnabled) Stop(); }
        private void Cancel(object sender, MouseButtonEventArgs e) => Stop();
        private void CancelKey(object sender, KeyEventArgs e) => Stop();
        public void Stop()
        {
            if (_running) CompositionTarget.Rendering -= Frame;
            _running = false;
            _lastFrame = 0;
        }

        private void Wheel(object sender, MouseWheelEventArgs e)
        {
            if (!GetIsEnabled(owner) || e.Handled || e.Delta == 0) return;
            _viewer ??= FindViewer(owner);
            // Nested lists own their input, including when they are at an edge.
            for (var node = e.OriginalSource as DependencyObject; node is not null && node != owner; node = Parent(node))
                if (GetIsEnabled(node) || node is ScrollViewer && !ReferenceEquals(node, _viewer)) return;
            if (_viewer is not { } viewer || viewer.ScrollableHeight <= 0) return;
            var lines = SystemParameters.WheelScrollLines;
            e.Handled = true;
            if (lines == 0) return;
            var distance = -e.Delta / 120.0 * (lines < 0 ? viewer.ViewportHeight : lines * 12);
            var sameDirection = _running && (_target - viewer.VerticalOffset) * distance > 0;
            _target = Math.Clamp((sameDirection ? _target : viewer.VerticalOffset) + distance, 0, viewer.ScrollableHeight);
            if (!MotionSettings.Current.IsEnabled)
            {
                Stop();
                viewer.ScrollToVerticalOffset(_target);
                return;
            }
            if (!_running)
            {
                _running = true;
                _lastFrame = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += Frame;
            }
        }

        private void Frame(object? sender, EventArgs e)
        {
            if (!owner.IsVisible || !owner.IsEnabled || !MotionSettings.Current.IsEnabled || _viewer is not { } viewer) { Stop(); return; }
            var now = Stopwatch.GetTimestamp();
            var dt = (now - _lastFrame) / (double)Stopwatch.Frequency;
            _lastFrame = now;
            _target = Math.Clamp(_target, 0, viewer.ScrollableHeight);
            var remaining = _target - viewer.VerticalOffset;
            if (Math.Abs(remaining) < 0.35) { viewer.ScrollToVerticalOffset(_target); Stop(); return; }
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + remaining * MotionMath.Damping(24, dt));
        }
    }

    private static DependencyObject? Parent(DependencyObject node) => node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
    private static ScrollViewer? FindViewer(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindViewer(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
        return null;
    }
}
