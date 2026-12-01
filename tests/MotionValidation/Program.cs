using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using MCL;
using MCL.Models;
using MCL.Services;

internal static class Program
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    [STAThread]
    private static int Main(string[] args)
    {
        var root = Directory.CreateDirectory(Path.GetFullPath(args.FirstOrDefault() ?? "work/motion-validation"));
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        app.Dispatcher.InvokeAsync(async () =>
        {
            MainWindow? main = null;
            Window? host = null;
            try
            {
                Check(MotionMath.ShortestAngle(350, 10) == 20 && MotionMath.ShortestAngle(10, 350) == -20 &&
                    MotionMath.ShortestAngle(-725, 5) == 10, "Shortest turn handles wraparound and negative angles");
                foreach (var hz in new[] { 60, 120, 144, 240 })
                {
                    double sampleOffset = 0;
                    for (var i = 0; i < hz; i++) sampleOffset += (100 - sampleOffset) * MotionMath.Damping(6, 1.0 / hz);
                    Check(Math.Abs(sampleOffset - 100 * (1 - Math.Exp(-6))) < 1e-8, $"Time damping is frame-rate independent at {hz} Hz");
                }
                Check(MotionMath.Damping(24, -1) == 0 && MotionMath.Damping(24, 100) == MotionMath.Damping(24, 0.05), "Invalid and delayed frames are bounded");
                var toggle = new CheckBox { Style = (Style)app.FindResource("ToggleSwitch"), Content = "Motion toggle" };
                var check = new CheckBox { Content = "Motion checkbox" };
                var expander = new Expander { Header = "Expand", Content = new TextBlock { Text = "Content" } };
                var scroll = new ScrollViewer { Height = 100, Content = new Border { Height = 1800 } };
                SmoothScroll.SetIsEnabled(scroll, true);
                var pulse = new Border { Width = 7, Height = 7, Background = Brushes.Pink };
                ControlMotion.SetKind(pulse, "Pulse");
                ControlMotion.SetPulse(pulse, true);
                var stack = new StackPanel();
                foreach (var element in new FrameworkElement[] { toggle, check, expander, scroll, pulse }) stack.Children.Add(element);
                host = new Window { Content = stack, Width = 400, Height = 350, Left = -10000, ShowInTaskbar = false, ShowActivated = false };
                host.Show();
                await Task.Delay(50);
                MotionSettings.Current.SetReduceMotion(false);
                toggle.IsChecked = true;
                check.IsChecked = true;
                expander.IsExpanded = true;
                Wheel(scroll, -120);
                await Task.Delay(30);
                MotionSettings.Current.SetReduceMotion(true);
                var thumb = (FrameworkElement)toggle.Template.FindName("SwitchThumb", toggle);
                var group = (TransformGroup)thumb.RenderTransform;
                Check(((TranslateTransform)group.Children[1]).X == 18 && !group.HasAnimatedProperties &&
                    !((TranslateTransform)group.Children[1]).HasAnimatedProperties, "Reduce motion immediately settles the switch");
                var mark = (FrameworkElement)check.Template.FindName("CheckMark", check);
                Check(mark.Opacity == 1 && !mark.HasAnimatedProperties && pulse.Opacity == 1 && !pulse.HasAnimatedProperties, "Reduce motion removes check and status clocks");
                var offset = scroll.VerticalOffset;
                await Task.Delay(80);
                Check(scroll.VerticalOffset == offset, "Reduce motion stops wheel inertia");
                toggle.IsChecked = false;
                check.IsChecked = false;
                expander.IsExpanded = false;
                Check(((TranslateTransform)group.Children[1]).X == 0 && mark.Opacity == 0, "Reduced controls change without a transition");
                Wheel(scroll, -120);
                await Task.Delay(30);
                Check(scroll.VerticalOffset > offset, "Reduced wheel scrolls immediately");
                MotionSettings.Current.SetReduceMotion(false);
                Wheel(scroll, -120);
                scroll.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(scroll)!, 0, Key.PageDown) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                offset = scroll.VerticalOffset;
                await Task.Delay(60);
                Check(scroll.VerticalOffset == offset, "Keyboard input cancels wheel inertia");
                Wheel(scroll, -120);
                scroll.Visibility = Visibility.Collapsed;
                offset = scroll.VerticalOffset;
                await Task.Delay(60);
                Check(scroll.VerticalOffset == offset, "Hidden lists release the rendering loop");
                host.Close();
                host = null;

                var data = Directory.CreateDirectory(Path.Combine(root.FullName, Guid.NewGuid().ToString("N"))).FullName;
                new SettingsStore(data).Save(new LauncherSettings { GameDirectory = Path.Combine(data, "empty-game") });
                main = new MainWindow(data, offlinePreview: true) { Left = -10000, ShowInTaskbar = false, ShowActivated = false };
                main.Show();
                await main.InitializeAsync();
                // Exercise rendering paths while retaining the initialized offline service fixtures.
                typeof(MainWindow).GetField("_offlinePreview", PrivateInstance)!.SetValue(main, false);
                MotionSettings.Current.SetReduceMotion(false);
                Call(main, "Navigate", "Appearance");
                var yaw = (AxisAngleRotation3D)main.FindName("CharacterYaw");
                yaw.Angle = 350;
                Call(main, "SetCharacterView", 10.0);
                await Task.Delay(320);
                Check((double)yaw.GetAnimationBaseValue(AxisAngleRotation3D.AngleProperty) == 370 && yaw.Angle >= 350 && yaw.Angle <= 370,
                    "Front/back rotation follows the shortest path");
                MotionSettings.Current.SetReduceMotion(true);
                Check(yaw.Angle == 370 && !yaw.HasAnimatedProperties, "Reduced motion settles an interrupted turn at its destination");
                MotionSettings.Current.SetReduceMotion(false);
                typeof(MainWindow).GetField("_characterVelocity", PrivateInstance)!.SetValue(main, 180.0);
                typeof(MainWindow).GetField("_characterDragTime", PrivateInstance)!.SetValue(main, System.Diagnostics.Stopwatch.GetTimestamp());
                Call(main, "BeginCharacterInertia");
                Call(main, "Navigate", "Home");
                Check(!(bool)typeof(MainWindow).GetField("_characterRendering", PrivateInstance)!.GetValue(main)!, "Leaving the character page releases inertia rendering");
                Call(main, "Navigate", "LauncherSettings");
                main.UpdateLayout();
                var card = (RadioButton)main.FindName("AmethystThemeOption");
                Call(main, "SaveLauncherAppearance", new LauncherAppearance("amethyst"), card);
                if (SystemParameters.ClientAreaAnimation)
                    Check(((Image)main.FindName("ThemeRevealLayer")).Source is not null, "Theme change retains the radial reveal");
                Call(main, "SaveLauncherAppearance", new LauncherAppearance("cherry"), main.FindName("CherryThemeOption"));
                Call(main, "SaveLauncherAppearance", new LauncherAppearance("amethyst", true), null);
                Check(((Image)main.FindName("ThemeRevealLayer")).Source is null, "Rapid reverse themes and reduced motion remove the reveal overlay");
                var picker = new ComboBox { Style = (Style)main.FindResource("HomePicker"), ItemsSource = new[] { "one", "two" }, IsEnabled = true };
                host = new Window { Content = picker, Width = 250, Height = 100, Left = -10000, ShowInTaskbar = false, ShowActivated = false };
                host.Show();
                MotionSettings.Current.SetReduceMotion(false);
                picker.IsDropDownOpen = true;
                await Task.Delay(30);
                MotionSettings.Current.SetReduceMotion(true);
                var arrow = (FrameworkElement)picker.Template.FindName("PickerArrow", picker);
                Check(arrow.RenderTransform is RotateTransform { Angle: 180, HasAnimatedProperties: false }, "Reduced motion settles the open picker arrow");
                picker.IsDropDownOpen = false;
                host.Close();
                host = null;
                MotionSettings.Current.SetReduceMotion(false);
                var dialog = new SaveSettingsDialog { Owner = main, ShowActivated = false };
                dialog.Show();
                await Task.Delay(20);
                MotionSettings.Current.SetReduceMotion(true);
                var dialogSurface = (FrameworkElement)dialog.Content;
                Check(dialogSurface.Opacity == 1 && !dialogSurface.HasAnimatedProperties &&
                    dialogSurface.RenderTransform is TransformGroup dialogTransform && !dialogTransform.Children.Any(t => t.HasAnimatedProperties),
                    "Reduced motion settles a dialog entrance");
                dialog.Close();
                MotionSettings.Current.SetReduceMotion(false);
                for (var i = 0; i < 20; i++) Call(main, "Navigate", i % 2 == 0 ? "Home" : "Multiplayer");
                main.ShowGuestSetup = true;
                main.ShowHostSetup = true;
                main.ShowGuestSetup = true;
                Call(main, "SaveLauncherAppearance", new LauncherAppearance { ReduceMotion = true }, null);
                Check(!MotionSettings.Current.IsEnabled && !((TranslateTransform)main.FindName("PageShift")).HasAnimatedProperties &&
                    !((TranslateTransform)main.FindName("RoomTabSlide")).HasAnimatedProperties, "Rapid navigation and tabs settle immediately on reduced motion");
                var button = new Button { Content = "复制日志" };
                Call(main, "ShowCopyFeedback", button);
                Call(main, "ShowCopyFeedback", button);
                Check((string)button.Content == "✓ 已复制", "Repeated copy restarts one confirmation interval");
                await Task.Delay(1600);
                Check((string)button.Content == "复制日志", "Copy confirmation restores the original content");
                Call(main, "ShowCopyFeedback", button);
                Call(main, "Navigate", "Home");
                Check((string)button.Content == "复制日志", "Leaving a page cancels copy confirmation");
                Call(main, "SaveLauncherAppearance", new LauncherAppearance(), null);
                Call(main, "Navigate", "Home");
                var frame = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 60, 100, 200, 255 }, 4);
                Call(main, "SetCover", false, frame);
                await Task.Delay(25);
                Call(main, "SetCover", false, frame);
                Call(main, "SetCover", false, null);
                MotionSettings.Current.SetReduceMotion(true);
                var cover = (Border)main.FindName("PreviousVersionCover");
                Check(cover.Background is null && !cover.HasAnimatedProperties, "Interrupted cover transitions release their snapshots");
                main.Close();
                main = null;
                await Task.Delay(60);
                Console.WriteLine("MOTION_VALIDATION_OK");
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); main?.Close(); host?.Close(); app.Shutdown(1); }
        });
        return app.Run();
    }

    private static object? Call(MainWindow window, string name, params object?[] values) => typeof(MainWindow).GetMethod(name, PrivateInstance)!.Invoke(window, values);
    private static void Wheel(UIElement owner, int delta) => owner.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
