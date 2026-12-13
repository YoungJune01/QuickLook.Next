using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal readonly record struct ImagePixelSize(uint Width, uint Height);

// One physical-pixel layout drives both the Composition sprite and the bounded decode request.
internal readonly record struct ImagePixelLayout(
    ImagePixelSize Display, ImagePixelSize DecodeTarget, ImagePixelSize ExpectedSurface,
    double FitScale, double DpiScale)
{
    public static ImagePixelLayout? Create(
        ImagePixelSize source, double widthDip, double heightDip, double dpi, double zoom)
    {
        if (source.Width == 0 || source.Height == 0 || !double.IsFinite(dpi) || dpi <= 0
            || !double.IsFinite(zoom) || zoom <= 0)
            return null;

        double fitWidth = Math.Floor(widthDip * dpi + 1e-7);
        double fitHeight = Math.Floor(heightDip * dpi + 1e-7);
        if (!double.IsFinite(fitWidth) || !double.IsFinite(fitHeight) || fitWidth < 1 || fitHeight < 1)
            return null;

        double fit = Math.Min(fitWidth / source.Width, fitHeight / source.Height);
        if (fit >= 1)
        {
            // Fit never enlarges a small image; explicit zoom can still enlarge it.
            fit = 1;
            fitWidth = source.Width;
            fitHeight = source.Height;
        }

        uint width = (uint)Math.Clamp(Math.Floor(fitWidth * zoom + 1e-7), 1, uint.MaxValue);
        uint height = (uint)Math.Clamp(Math.Floor(fitHeight * zoom + 1e-7), 1, uint.MaxValue);
        var target = new ImagePixelSize(
            Math.Min(width, PreviewImageRefresh.MaxTargetDimension),
            Math.Min(height, PreviewImageRefresh.MaxTargetDimension));
        return new ImagePixelLayout(
            FitWithin(source, width, height, double.PositiveInfinity),
            target, FitWithin(source, target.Width, target.Height, 1), fit, dpi);
    }

    public double SnapOffset(double offsetDip, double originDip)
        => Math.Round((originDip + offsetDip) * DpiScale) / DpiScale - originDip;

    private static ImagePixelSize FitWithin(ImagePixelSize source, uint width, uint height, double maxScale)
    {
        double scale = Math.Min(maxScale, Math.Min(width / (double)source.Width, height / (double)source.Height));
        return new ImagePixelSize(
            (uint)Math.Clamp(Math.Round(source.Width * scale), 1, width),
            (uint)Math.Clamp(Math.Round(source.Height * scale), 1, height));
    }
}
