using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Dpi;

/// <summary>
/// Converts physical screen pixel coordinates (from capture region) to WPF device-independent pixels (DIPs),
/// accounting for capture region origin and monitor DPI scale factor.
///
/// Multi-monitor limitation (documented in README):
/// For the MVP, a capture region should stay within a single monitor so one uniform DPI scale applies.
/// Regions spanning monitors with mixed DPI scales may show slight badge offsets.
/// </summary>
public static class CoordinateMapper
{
    public sealed record DipRect(double Left, double Top, double Width, double Height);

    public static DipRect LocalPixelToOverlayDip(
        PixelRect localItemBounds,
        PixelRect captureRegionScreenPixels,
        double dpiScaleX,
        double dpiScaleY)
    {
        if (dpiScaleX <= 0) dpiScaleX = 1.0;
        if (dpiScaleY <= 0) dpiScaleY = 1.0;

        var screenX = captureRegionScreenPixels.X + localItemBounds.X;
        var screenY = captureRegionScreenPixels.Y + localItemBounds.Y;

        return new DipRect(
            Left: screenX / dpiScaleX,
            Top: screenY / dpiScaleY,
            Width: localItemBounds.Width / dpiScaleX,
            Height: localItemBounds.Height / dpiScaleY);
    }

    public static DipRect ScreenPixelToDip(PixelRect screenPixels, double dpiScaleX, double dpiScaleY)
    {
        if (dpiScaleX <= 0) dpiScaleX = 1.0;
        if (dpiScaleY <= 0) dpiScaleY = 1.0;

        return new DipRect(
            Left: screenPixels.X / dpiScaleX,
            Top: screenPixels.Y / dpiScaleY,
            Width: screenPixels.Width / dpiScaleX,
            Height: screenPixels.Height / dpiScaleY);
    }
}
