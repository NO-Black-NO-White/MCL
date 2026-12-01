using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MCL;

/// <summary>Template motion uses only transforms and opacity. Loaded lifetimes own all subscriptions.</summary>
public static class ControlMotion
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached("Kind", typeof(string), typeof(ControlMotion), new PropertyMetadata(null, Attach));
    public static string? GetKind(DependencyObject d) => (string?)d.GetValue(KindProperty);
    public static void SetKind(DependencyObject d, string value) => d.SetValue(KindProperty, value);
    public static readonly DependencyProperty PrimaryProperty = DependencyProperty.RegisterAttached("Primary", typeof(bool), typeof(ControlMotion));
    public static bool GetPrimary(DependencyObject d) => (bool)d.GetValue(PrimaryProperty);
    public static void SetPrimary(DependencyObject d, bool value) => d.SetValue(PrimaryProperty, value);
    public static readonly DependencyProperty PulseProperty = DependencyProperty.RegisterAttached("Pulse", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, PulseChanged));
    public static bool GetPulse(DependencyObject d) => (bool)d.GetValue(PulseProperty);
    public static void SetPulse(DependencyObject d, bool value) => d.SetValue(PulseProperty, value);
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(State), typeof(ControlMotion));

    private static void PulseChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => (d.GetValue(StateProperty) as State)?.Refresh();
    private static void Attach(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || element.GetValue(StateProperty) is State) return;
        var state = new State(element);
        element.SetValue(StateProperty, state);
        element.Loaded += state.Load;
        element.Unloaded += state.Unload;
        if (element.IsLoaded) state.Load(element, new RoutedEventArgs());
    }

    private sealed class State(FrameworkElement owner)
    {
        private bool _loaded;
        private bool _instant;
        private readonly List<(DependencyPropertyDescriptor Property, EventHandler Handler)> _watched = [];
        private readonly Dictionary<(Animatable Target, DependencyProperty Property), double> _targets = [];
        private readonly Dictionary<FrameworkElement, double> _opacityTargets = [];
        private bool _wasChecked;
        private bool _wasOpen;

        public void Load(object sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            _instant = false;
            if (owner is Control control) control.ApplyTemplate();
            MotionSettings.Current.Changed += PolicyChanged;
            owner.MouseEnter += Input;
            owner.MouseLeave += Input;
            owner.IsVisibleChanged += Visible;
            if (owner is ButtonBase) Watch(ButtonBase.IsPressedProperty);
            if (owner is ToggleButton) Watch(ToggleButton.IsCheckedProperty);
            if (owner is Expander) Watch(Expander.IsExpandedProperty);
            if (owner is ComboBox) Watch(ComboBox.IsDropDownOpenProperty);
            if (GetKind(owner) == "Dialog") Entrance(owner, 160, scale: true);
            else Refresh(instant: true);
        }

        private void Watch(DependencyProperty property)
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(property, owner.GetType());
            EventHandler handler = (_, _) => Refresh();
            descriptor.AddValueChanged(owner, handler);
            _watched.Add((descriptor, handler));
        }

        public void Unload(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            _loaded = false;
            MotionSettings.Current.Changed -= PolicyChanged;
            owner.MouseEnter -= Input;
            owner.MouseLeave -= Input;
            owner.IsVisibleChanged -= Visible;
            foreach (var (property, handler) in _watched) property.RemoveValueChanged(owner, handler);
            _watched.Clear();
            Finish();
            _targets.Clear();
            _opacityTargets.Clear();
        }

        private void PolicyChanged(object? sender, EventArgs e) { Finish(); Refresh(instant: true); }
        private void Input(object sender, MouseEventArgs e) => Refresh();
        private void Visible(object sender, DependencyPropertyChangedEventArgs e) => Refresh(instant: !owner.IsVisible);
        private object? Part(string name) => owner is Control c ? c.Template?.FindName(name, c) : null;

        private void Finish()
        {
            foreach (var (element, value) in _opacityTargets)
            {
                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.Opacity = value;
            }
            foreach (var ((target, property), value) in _targets)
            {
                target.BeginAnimation(property, null);
                target.SetValue(property, value);
            }
        }

        private void Move(Animatable? target, DependencyProperty property, double value, int ms = 170, double? from = null, bool spring = false)
        {
            if (target is null) return;
            _targets[(target, property)] = value;
            var start = from ?? (double)target.GetValue(property);
            target.BeginAnimation(property, null);
            target.SetValue(property, value);
            if (_instant || !MotionSettings.Current.IsEnabled || !owner.IsVisible) return;
            target.BeginAnimation(property, new DoubleAnimation(start, value, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = spring ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 } : new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            }, HandoffBehavior.SnapshotAndReplace);
        }

        private void Fade(FrameworkElement? element, double to, int ms = 170, double? from = null)
        {
            if (element is null) return;
            _opacityTargets[element] = to;
            var start = from ?? element.Opacity;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = to;
            if (_instant || !MotionSettings.Current.IsEnabled || !owner.IsVisible) return;
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(start, to, TimeSpan.FromMilliseconds(ms)) { FillBehavior = FillBehavior.Stop }, HandoffBehavior.SnapshotAndReplace);
        }

        private static TransformGroup Transforms(FrameworkElement element)
        {
            if (element.RenderTransform is TransformGroup existing && !existing.IsFrozen) return existing;
            var group = new TransformGroup();
            group.Children.Add(element.RenderTransform is ScaleTransform scale && !scale.IsFrozen ? scale : new ScaleTransform());
            group.Children.Add(new TranslateTransform());
            element.RenderTransform = group;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            return group;
        }

        private void Entrance(FrameworkElement element, int ms, bool scale = false)
        {
            var group = Transforms(element);
            Fade(element, 1, ms, 0);
            if (scale)
            {
                Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleXProperty, 1, ms, 0.96);
                Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleYProperty, 1, ms, 0.96);
            }
            else Move((TranslateTransform)group.Children[1], TranslateTransform.YProperty, 0, ms, -6);
        }

        public void Refresh(bool instant = false)
        {
            _instant = instant;
            var kind = GetKind(owner);
            if (kind == "Button" && owner is ButtonBase button && Part("ButtonSurface") is FrameworkElement surface)
            {
                var group = Transforms(surface);
                var pressed = button.IsPressed;
                var scale = GetPrimary(owner) ? 0.965 : 0.972;
                Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleXProperty, pressed ? scale : 1, pressed ? 60 : 170, spring: !pressed);
                Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleYProperty, pressed ? scale : 1, pressed ? 60 : 170, spring: !pressed);
                Move((TranslateTransform)group.Children[1], TranslateTransform.YProperty, pressed ? 1 : GetPrimary(owner) && owner.IsMouseOver ? -1 : 0, pressed ? 60 : 170, spring: !pressed);
            }
            if (kind is "Button" or "Hover") Fade(Part("HoverLayer") as FrameworkElement, owner.IsMouseOver ? 1 : 0, owner.IsMouseOver ? 90 : 160);
            if (kind == "Switch" && owner is ToggleButton toggle && Part("SwitchThumb") is FrameworkElement thumb)
            {
                var group = Transforms(thumb);
                Move((TranslateTransform)group.Children[1], TranslateTransform.XProperty, toggle.IsChecked == true ? 18 : 0, spring: true);
                Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleXProperty, toggle.IsPressed ? 1.18 : 1, toggle.IsPressed ? 60 : 170, spring: !toggle.IsPressed);
            }
            if (kind == "Check" && owner is ToggleButton check)
            {
                var on = check.IsChecked == true;
                Fade(Part("CheckMark") as FrameworkElement, on ? 1 : 0, 130);
                if (Part("CheckBoxBorder") is FrameworkElement box)
                {
                    var group = Transforms(box);
                    Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleXProperty, 1, from: on && !_wasChecked ? 0.88 : null, spring: true);
                    Move((ScaleTransform)group.Children[0], ScaleTransform.ScaleYProperty, 1, from: on && !_wasChecked ? 0.88 : null, spring: true);
                }
                _wasChecked = on;
            }
            if (kind == "Chevron" && owner is ToggleButton header && Part("Chevron") is FrameworkElement chevron) Rotate(chevron, header.IsChecked == true);
            if (kind == "Expander" && owner is Expander expander && Part("ExpandSite") is FrameworkElement content)
            {
                if (expander.IsExpanded && !_wasOpen) Entrance(content, 180);
                if (instant) { content.BeginAnimation(UIElement.OpacityProperty, null); content.Opacity = 1; }
                _wasOpen = expander.IsExpanded;
            }
            if (kind == "Picker" && owner is ComboBox picker)
            {
                if (Part("PickerArrow") is FrameworkElement arrow) Rotate(arrow, picker.IsDropDownOpen);
                if (Part("PopupPanel") is FrameworkElement panel)
                {
                    if (picker.IsDropDownOpen && !_wasOpen)
                    {
                        Entrance(panel, 130);
                        Move((TranslateTransform)Transforms(panel).Children[1], TranslateTransform.YProperty, 0, 130, -4);
                    }
                    if (instant || !picker.IsDropDownOpen) { panel.BeginAnimation(UIElement.OpacityProperty, null); panel.Opacity = 1; }
                }
                _wasOpen = picker.IsDropDownOpen;
            }
            if (kind == "Dialog" && instant) { owner.BeginAnimation(UIElement.OpacityProperty, null); owner.Opacity = 1; }
            if (kind == "Pulse")
            {
                owner.BeginAnimation(UIElement.OpacityProperty, null);
                owner.Opacity = 1;
                if (GetPulse(owner) && MotionSettings.Current.IsEnabled && owner.IsVisible)
                    owner.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.38, TimeSpan.FromMilliseconds(1050)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() }, HandoffBehavior.SnapshotAndReplace);
            }
        }

        private void Rotate(FrameworkElement element, bool open)
        {
            if (element.RenderTransform is not RotateTransform rotation || rotation.IsFrozen)
            {
                rotation = new RotateTransform();
                element.RenderTransform = rotation;
                element.RenderTransformOrigin = new Point(0.5, 0.5);
            }
            Move(rotation, RotateTransform.AngleProperty, open ? 180 : 0, 180);
        }
    }
}
