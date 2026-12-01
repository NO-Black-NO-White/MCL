using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MCL;

public partial class MainWindow
{
    private BitmapSource? CaptureCoverFrame(bool save)
    {
        var layer = save ? SaveCoverLayers : VersionCoverLayers;
        if (!AnimatePages || _offlinePreview || layer is null || !layer.IsVisible || layer.ActualWidth < 1 || layer.ActualHeight < 1) return null;
        var dpi = VisualTreeHelper.GetDpi(layer);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(layer.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(layer.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(layer);
        bitmap.Freeze();
        return bitmap;
    }

    private void FadeCoverFrame(bool save, BitmapSource? frame)
    {
        var overlay = save ? PreviousSaveCover : PreviousVersionCover;
        if (overlay is null) return;
        overlay.BeginAnimation(OpacityProperty, null);
        overlay.Background = null;
        overlay.Opacity = 0;
        if (frame is null || !AnimatePages || _closing) return;
        var brush = new ImageBrush(frame) { Stretch = Stretch.Fill };
        overlay.Background = brush;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => { if (ReferenceEquals(overlay.Background, brush)) overlay.Background = null; };
        overlay.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private void ClearCoverTransitions()
    {
        foreach (var overlay in new[] { PreviousSaveCover, PreviousVersionCover })
        {
            if (overlay is null) continue;
            overlay.BeginAnimation(OpacityProperty, null);
            overlay.Opacity = 0;
            overlay.Background = null;
        }
    }
}
