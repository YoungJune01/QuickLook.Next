using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;

namespace QuickLook.Next.App;

// Animate a stable container. Each shared swap chain gets its own brush and sprite, sized
// to the actual buffer. Reusing a brush with a different-sized swap chain can leave its
// content mapped at the old size (blank space when shrinking, cropping when enlarging).
internal sealed class RasterSurfaceVisual : IDisposable
{
    private static readonly TimeSpan ZoomDuration = TimeSpan.FromMilliseconds(160);
    private readonly ContainerVisual _container;
    private readonly Vector2 _basis;
    private SpriteVisual? _sprite;
    private CompositionSurfaceBrush? _brush;
    private CompositionAnimationGroup? _zoomGroup;
    private Vector3KeyFrameAnimation? _scaleAnimation;
    private Vector3KeyFrameAnimation? _offsetAnimation;
    private Vector3? _scale;
    private Vector3 _offset;
    private long? _zoomStartedAt;

    public RasterSurfaceVisual(Compositor compositor, ICompositionSurface surface, uint width, uint height)
    {
        _basis = new Vector2(width, height);
        _container = compositor.CreateContainerVisual();
        _container.Size = _basis;
        ReplaceSurface(surface, width, height);
    }

    public Visual Visual => _container;

    public TimeSpan RemainingZoomTime
    {
        get
        {
            if (_zoomStartedAt is not { } started)
                return TimeSpan.Zero;
            TimeSpan remaining = ZoomDuration - Stopwatch.GetElapsedTime(started);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void ReplaceSurface(ICompositionSurface surface, uint width, uint height)
    {
        Compositor compositor = _container.Compositor;
        var size = new Vector2(width, height);
        CompositionSurfaceBrush brush = compositor.CreateSurfaceBrush(surface);
        brush.Stretch = CompositionStretch.Fill;
        SpriteVisual sprite = compositor.CreateSpriteVisual();
        sprite.Size = size;
        sprite.Scale = new Vector3(_basis / size, 1);
        sprite.Brush = brush;

        // Swap the fully configured child in the same compositor update. The parent's
        // displayed bounds, including any in-flight animation, are unchanged.
        _container.Children.InsertAtTop(sprite);
        RemoveSurface();
        _sprite = sprite;
        _brush = brush;
    }

    public void Update(Vector2 size, Vector2 position, bool animateZoom)
    {
        var scale = new Vector3(size / _basis, 1);
        var offset = new Vector3(position, 0);
        if (_scale == scale && _offset == offset)
            return;

        if (animateZoom && _scale is not null)
        {
            EnsureZoomAnimations();
            _scaleAnimation!.SetVector3Parameter("targetValue", scale);
            _offsetAnimation!.SetVector3Parameter("targetValue", offset);
            _container.StartAnimationGroup(_zoomGroup!);
            _zoomStartedAt = Stopwatch.GetTimestamp();
        }
        else
        {
            ApplyTransform(scale, offset);
        }
        _scale = scale;
        _offset = offset;
    }

    public void FinishZoom()
    {
        if (_zoomStartedAt is not null && _scale is { } scale)
            ApplyTransform(scale, _offset);
    }

    private void ApplyTransform(Vector3 scale, Vector3 offset)
    {
        if (_zoomStartedAt is not null)
        {
            _container.StopAnimation(nameof(Visual.Scale));
            _container.StopAnimation(nameof(Visual.Offset));
        }
        _container.Scale = scale;
        _container.Offset = offset;
        _zoomStartedAt = null;
    }

    private void EnsureZoomAnimations()
    {
        if (_zoomGroup is not null)
            return;

        Compositor compositor = _container.Compositor;
        using CubicBezierEasingFunction easing = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.18f, 0.75f), new Vector2(0.28f, 1.0f));
        _scaleAnimation = CreateZoomAnimation(nameof(Visual.Scale));
        _offsetAnimation = CreateZoomAnimation(nameof(Visual.Offset));
        _zoomGroup = compositor.CreateAnimationGroup();
        _zoomGroup.Add(_scaleAnimation);
        _zoomGroup.Add(_offsetAnimation);

        Vector3KeyFrameAnimation CreateZoomAnimation(string target)
        {
            Vector3KeyFrameAnimation animation = compositor.CreateVector3KeyFrameAnimation();
            animation.Target = target;
            animation.Duration = ZoomDuration;
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            animation.InsertExpressionKeyFrame(1, "targetValue", easing);
            return animation;
        }
    }

    private void RemoveSurface()
    {
        if (_sprite is { } sprite)
        {
            _container.Children.Remove(sprite);
            sprite.Dispose();
        }
        _brush?.Dispose();
    }

    public void Dispose()
    {
        RemoveSurface();
        _container.Dispose();
        _zoomGroup?.Dispose();
        _scaleAnimation?.Dispose();
        _offsetAnimation?.Dispose();
    }
}
