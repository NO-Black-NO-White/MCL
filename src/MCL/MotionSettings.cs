using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;

namespace MCL;

/// <summary>One live policy for templates, rendering loops and code animations.</summary>
public sealed class MotionSettings : INotifyPropertyChanged
{
    public static MotionSettings Current { get; } = new();
    private bool _reduceMotion;
    public bool IsEnabled => !_reduceMotion && SystemParameters.ClientAreaAnimation;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? Changed;

    private MotionSettings() => SystemParameters.StaticPropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) Publish();
    };

    public void SetReduceMotion(bool value)
    {
        if (_reduceMotion == value) return;
        _reduceMotion = value;
        Publish();
    }

    private void Publish()
    {
        PropertyChanged?.Invoke(this, new(nameof(IsEnabled)));
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

internal static class MotionMath
{
    public static double ShortestAngle(double from, double to) => ((to - from) % 360 + 540) % 360 - 180;
    public static double Damping(double rate, double dt) => 1 - Math.Exp(-rate * Math.Clamp(dt, 0, 0.05));
}
