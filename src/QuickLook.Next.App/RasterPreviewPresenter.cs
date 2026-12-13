using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class RasterPreviewPresenter
{
    private const double MinImageZoom = 0.1;
    private const double MaxImageZoom = 12.0;
    private const double InfoRailWidth = 246;
    private const double ToolbarHeight = 162;

    private readonly Border _previewRoot;
    private readonly Image _fallbackImage;
    private readonly TextBlock _zoomText;
    private RasterSurfaceVisual? _surfaceVisual;
    private CompositeTransform? _fallbackTransform;
    private uint _surfaceWidth;
    private uint _surfaceHeight;
    private ImagePixelSize _sourceSize;
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool _isPanning;
    private Windows.Foundation.Point _panStart;
    private double _panStartX;
    private double _panStartY;

    public RasterPreviewPresenter(Border previewRoot, Image fallbackImage, TextBlock zoomText)
    {
        _previewRoot = previewRoot;
        _fallbackImage = fallbackImage;
        _zoomText = zoomText;
    }

    public Action? ZoomChanged { get; init; }
    public Func<bool>? ShouldAnimateZoom { get; init; }
    public TimeSpan RemainingZoomTime => _surfaceVisual?.RemainingZoomTime ?? TimeSpan.Zero;
    public void FinishZoom() => _surfaceVisual?.FinishZoom();
    public ImagePixelSize SurfaceSize => new(_surfaceWidth, _surfaceHeight);

    public ImagePixelLayout? PixelLayout => ImagePixelLayout.Create(
        _sourceSize, _previewRoot.ActualWidth, _previewRoot.ActualHeight,
        _previewRoot.XamlRoot?.RasterizationScale ?? 1, _zoom);

    public bool HasSurface => _surfaceVisual is not null || _fallbackImage.Source is not null;

    public RasterPreviewResult Render(PreviewReady ready, (double Width, double Height) maxContent)
    {
        ResetView(animateZoom: false);

        double w = ready.PreferredWidth;
        double h = ready.PreferredHeight;
        double width;
        double height;
        if (w > 0 && h > 0)
        {
            double imageMaxWidth = Math.Max(1, maxContent.Width - InfoRailWidth);
            double imageMaxHeight = Math.Max(1, maxContent.Height - ToolbarHeight);
            double scale = Math.Min(1.0, Math.Min(imageMaxWidth / w, imageMaxHeight / h));
            width = w * scale + InfoRailWidth;
            height = h * scale + ToolbarHeight;
        }
        else
        {
            width = w + InfoRailWidth;
            height = h + ToolbarHeight;
        }

        return new RasterPreviewResult(UiStrings.BuildPreviewStatus(ready.Kind, ready.Title), width, height);
    }

    public bool AttachSurface(Compositor compositor, PreviewSurface surface, out string? error)
    {
        if (surface.Width == 0 || surface.Height == 0 || !PreviewSurfaceFormats.IsKnown(surface.Format)
            || (surface.IsHdr is { } declaredHdr
                && declaredHdr != PreviewSurfaceFormats.IsHdr(surface.Format)))
        {
            CompositionInterop.CloseSharedHandle((nint)surface.SharedHandle);
            error = "surface format is unsupported or inconsistent";
            return false;
        }

        var (compSurface, hr) = CompositionInterop.CreateSurfaceForHandle(compositor, (nint)surface.SharedHandle);
        if (hr < 0 || compSurface is null)
        {
            error = $"surface failed 0x{hr:X8}";
            return false;
        }

        if (surface.ImageGeneration > 0 && _surfaceVisual is { } existing)
        {
            existing.ReplaceSurface(compSurface, surface.Width, surface.Height);
        }
        else
        {
            var visual = new RasterSurfaceVisual(compositor, compSurface, surface.Width, surface.Height);
            ElementCompositionPreview.SetElementChildVisual(_previewRoot, visual.Visual);
            DisposeSurfaceVisual();
            _surfaceVisual = visual;
            _fallbackImage.Source = null;
            _fallbackImage.Visibility = Visibility.Collapsed;
            _fallbackImage.RenderTransform = null;
            _fallbackImage.Clip = null;
            _fallbackTransform = null;
        }

        _surfaceWidth = surface.Width;
        _surfaceHeight = surface.Height;
        _sourceSize = surface.ImageSourceWidth >= surface.Width && surface.ImageSourceHeight >= surface.Height
            ? new ImagePixelSize(surface.ImageSourceWidth, surface.ImageSourceHeight)
            : default;
        error = null;
        return true;
    }

    public bool AttachBitmap(NativeRasterImage raster)
    {
        if (raster.Width <= 0 || raster.Height <= 0 || raster.Bgra.Length != raster.Width * raster.Height * 4)
            return false;
        ElementCompositionPreview.SetElementChildVisual(_previewRoot, null);
        DisposeSurfaceVisual();
        var bitmap = new WriteableBitmap(raster.Width, raster.Height);
        using (Stream stream = bitmap.PixelBuffer.AsStream())
            stream.Write(raster.Bgra);
        bitmap.Invalidate();
        _fallbackImage.Source = bitmap;
        _fallbackImage.Visibility = Visibility.Visible;
        _fallbackTransform = new CompositeTransform();
        _fallbackImage.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        _fallbackImage.RenderTransform = _fallbackTransform;
        _surfaceWidth = (uint)raster.Width;
        _surfaceHeight = (uint)raster.Height;
        _sourceSize = default;
        UpdateLayout();
        return true;
    }

    public void Clear()
    {
        ElementCompositionPreview.SetElementChildVisual(_previewRoot, null);
        DisposeSurfaceVisual();
        _fallbackImage.Source = null;
        _fallbackImage.Visibility = Visibility.Collapsed;
        _fallbackImage.RenderTransform = null;
        _fallbackImage.Clip = null;
        _fallbackTransform = null;
        _previewRoot.Clip = null;
        _surfaceWidth = 0;
        _surfaceHeight = 0;
        _sourceSize = default;
        ResetView(animateZoom: false);
    }

    public void UpdateLayout(bool animateZoom = false)
    {
        if (!HasSurface || _surfaceWidth == 0 || _surfaceHeight == 0)
            return;

        double availableWidth = Math.Max(1, _previewRoot.ActualWidth);
        double availableHeight = Math.Max(1, _previewRoot.ActualHeight);
        _previewRoot.Clip = new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, availableWidth, availableHeight),
        };
        double fitScale = Math.Min(availableWidth / _surfaceWidth, availableHeight / _surfaceHeight);
        double scale = fitScale * _zoom;
        ImagePixelLayout? pixelLayout = PixelLayout;
        double scaledWidth = pixelLayout is { } pixels ? pixels.Display.Width / pixels.DpiScale : _surfaceWidth * scale;
        double scaledHeight = pixelLayout is { } size ? size.Display.Height / size.DpiScale : _surfaceHeight * scale;

        double maxPanX = Math.Max(0, (scaledWidth - availableWidth) / 2);
        double maxPanY = Math.Max(0, (scaledHeight - availableHeight) / 2);
        _panX = Math.Clamp(_panX, -maxPanX, maxPanX);
        _panY = Math.Clamp(_panY, -maxPanY, maxPanY);

        if (_surfaceVisual is { } visual)
        {
            double x = (availableWidth - scaledWidth) / 2 + _panX;
            double y = (availableHeight - scaledHeight) / 2 + _panY;
            if (pixelLayout is { } aligned)
            {
                var origin = _previewRoot.TransformToVisual(null).TransformPoint(default);
                x = aligned.SnapOffset(x, origin.X);
                y = aligned.SnapOffset(y, origin.Y);
            }
            else
            {
                x = Math.Round(x);
                y = Math.Round(y);
            }

            visual.Update(new Vector2((float)scaledWidth, (float)scaledHeight),
                new Vector2((float)x, (float)y), animateZoom && ShouldAnimateZoom?.Invoke() == true);
        }
        else if (_fallbackTransform is not null)
        {
            _fallbackImage.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, availableWidth, availableHeight),
            };
            _fallbackTransform.ScaleX = _zoom;
            _fallbackTransform.ScaleY = _zoom;
            _fallbackTransform.TranslateX = _panX;
            _fallbackTransform.TranslateY = _panY;
        }
        UpdateZoomLabel();
    }

    public void UpdateZoomLabel()
    {
        if (_zoom == 1.0)
        {
            _zoomText.Text = UiStrings.FitZoom;
            return;
        }

        _zoomText.Text = $"{ActualScale() * 100:0}%";
    }

    public void ResetView(bool animateZoom = true)
    {
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        UpdateLayout(animateZoom);
        UpdateZoomLabel();
        ZoomChanged?.Invoke();
    }

    public void ZoomBy(double factor)
    {
        if (!HasSurface) return;
        _zoom = Math.Clamp(_zoom * factor, MinImageZoom, MaxImageZoom);
        UpdateLayout(animateZoom: true);
        ZoomChanged?.Invoke();
    }

    private void ZoomAt(double factor, Windows.Foundation.Point point)
    {
        if (!HasSurface)
            return;

        double previousZoom = _zoom;
        _zoom = Math.Clamp(_zoom * factor, MinImageZoom, MaxImageZoom);
        double appliedFactor = _zoom / previousZoom;
        double centerX = _previewRoot.ActualWidth / 2;
        double centerY = _previewRoot.ActualHeight / 2;
        _panX = (point.X - centerX) * (1 - appliedFactor) + _panX * appliedFactor;
        _panY = (point.Y - centerY) * (1 - appliedFactor) + _panY * appliedFactor;
        UpdateLayout(animateZoom: true);
        ZoomChanged?.Invoke();
    }

    public void SetZoom(double zoom)
    {
        if (!HasSurface) return;
        double fitScale = PixelLayout?.FitScale ?? FitScale();
        _zoom = Math.Clamp(zoom / Math.Max(0.001, fitScale), MinImageZoom, MaxImageZoom);
        _panX = 0;
        _panY = 0;
        UpdateLayout(animateZoom: true);
        ZoomChanged?.Invoke();
    }

    public void SetActualSize()
        => SetZoom(1.0);

    public void PanBy(double x, double y)
    {
        if (!HasSurface)
            return;
        _panX += x;
        _panY += y;
        UpdateLayout();
    }

    public void OnPointerPressed(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!HasSurface || _previewRoot.Visibility != Visibility.Visible) return;
        if (!e.GetCurrentPoint(_previewRoot).Properties.IsLeftButtonPressed) return;
        _isPanning = true;
        _panStart = e.GetCurrentPoint(_previewRoot).Position;
        _panStartX = _panX;
        _panStartY = _panY;
        _previewRoot.CapturePointer(e.Pointer);
    }

    public void OnPointerMoved(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isPanning) return;
        var p = e.GetCurrentPoint(_previewRoot).Position;
        _panX = _panStartX + (p.X - _panStart.X);
        _panY = _panStartY + (p.Y - _panStart.Y);
        UpdateLayout();
    }

    public void OnPointerReleased(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        _previewRoot.ReleasePointerCapture(e.Pointer);
    }

    public void OnPointerCaptureLost()
        => _isPanning = false;

    public void OnPointerWheelChanged(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!HasSurface || _previewRoot.Visibility != Visibility.Visible)
            return;

        var point = e.GetCurrentPoint(_previewRoot);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;

        OnMouseWheel(delta, point.Position);
        e.Handled = true;
    }

    public void OnMouseWheel(int delta, Windows.Foundation.Point point)
    {
        if (!HasSurface || delta == 0)
            return;
        ZoomAt(delta > 0 ? 1.15 : 1.0 / 1.15, point);
    }

    public void OnDoubleTapped(Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (!HasSurface || _previewRoot.Visibility != Visibility.Visible)
            return;

        ResetView();
        e.Handled = true;
    }

    private void DisposeSurfaceVisual()
    {
        _surfaceVisual?.Dispose();
        _surfaceVisual = null;
    }

    private double FitScale()
    {
        if (_surfaceWidth == 0 || _surfaceHeight == 0)
            return 1.0;

        double availableWidth = Math.Max(1, _previewRoot.ActualWidth);
        double availableHeight = Math.Max(1, _previewRoot.ActualHeight);
        return Math.Min(availableWidth / _surfaceWidth, availableHeight / _surfaceHeight);
    }

    private double ActualScale()
        => (PixelLayout?.FitScale ?? FitScale()) * _zoom;
}

internal readonly record struct RasterPreviewResult(string Status, double Width, double Height);
