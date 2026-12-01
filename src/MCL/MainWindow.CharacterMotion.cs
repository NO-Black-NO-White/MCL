using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace MCL;

public partial class MainWindow
{
    private bool _characterRendering;
    private long _characterFrame;
    private long _characterDragTime;
    private double _characterVelocity;

    private void StopCharacterMotion(bool settle = false)
    {
        if (_characterRendering) CompositionTarget.Rendering -= CharacterFrame;
        _characterRendering = false;
        _characterVelocity = 0;
        // Commit the effective pose before removing clocks, so a new drag never jumps.
        var yaw = settle ? (double)CharacterYaw.GetAnimationBaseValue(AxisAngleRotation3D.AngleProperty) : CharacterYaw.Angle;
        var pitch = settle ? (double)CharacterPitch.GetAnimationBaseValue(AxisAngleRotation3D.AngleProperty) : CharacterPitch.Angle;
        CharacterYaw.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
        CharacterPitch.BeginAnimation(AxisAngleRotation3D.AngleProperty, null);
        CharacterYaw.Angle = yaw;
        CharacterPitch.Angle = pitch;
    }

    private void TurnCharacter(double yaw)
    {
        StopCharacterMotion();
        var target = CharacterYaw.Angle + MotionMath.ShortestAngle(CharacterYaw.Angle, yaw);
        Slide(CharacterYaw, AxisAngleRotation3D.AngleProperty, target, AnimatePages, 260);
        Slide(CharacterPitch, AxisAngleRotation3D.AngleProperty, 8, AnimatePages, 260);
    }

    private void BeginCharacterInertia()
    {
        if (!AnimatePages || _currentPage != "Appearance" || _closing || Math.Abs(_characterVelocity) < 4 ||
            Stopwatch.GetElapsedTime(_characterDragTime).TotalMilliseconds > 100) { _characterVelocity = 0; return; }
        _characterFrame = Stopwatch.GetTimestamp();
        if (_characterRendering) return;
        _characterRendering = true;
        CompositionTarget.Rendering += CharacterFrame;
    }

    private void CharacterFrame(object? sender, EventArgs e)
    {
        if (!AnimatePages || _closing || _currentPage != "Appearance" || !IsVisible) { StopCharacterMotion(); return; }
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - _characterFrame) / (double)Stopwatch.Frequency, 0, 0.05);
        _characterFrame = now;
        var decay = Math.Exp(-6.5 * dt);
        CharacterYaw.Angle = (CharacterYaw.Angle + _characterVelocity * (1 - decay) / 6.5) % 360;
        _characterVelocity *= decay;
        if (Math.Abs(_characterVelocity) < 3) StopCharacterMotion();
    }
}
