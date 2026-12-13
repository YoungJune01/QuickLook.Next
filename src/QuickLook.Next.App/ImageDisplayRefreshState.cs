using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// UI-thread state. Display events can race initial decode, navigation and surface delivery.
internal sealed class ImageDisplayRefreshState
{
    private string? _requestId;
    private bool _requestedHdr;
    private ImagePixelSize? _requestedSurface;
    private long _generation;
    private long _displayedGeneration;

    public bool IsPending { get; private set; }

    public void Begin(string requestId, bool hdrEnabled)
    {
        _requestId = requestId;
        _requestedHdr = hdrEnabled;
        _requestedSurface = null;
        _generation = 0;
        _displayedGeneration = 0;
        IsPending = false;
    }

    public void Clear()
    {
        _requestId = null;
        IsPending = false;
    }

    public PreviewImageRefresh? Request(
        string requestId, bool hdrEnabled, ImagePixelLayout? layout = null, ImagePixelSize displayedSurface = default)
    {
        ImagePixelSize? expected = layout?.ExpectedSurface;
        if (_requestId != requestId
            || (_requestedHdr == hdrEnabled
                && (_requestedSurface == expected || (_generation == 0 && expected == displayedSurface))))
        {
            return null;
        }
        _requestedHdr = hdrEnabled;
        _requestedSurface = expected;
        IsPending = true;
        return new PreviewImageRefresh(requestId, ++_generation, hdrEnabled)
        {
            TargetWidth = layout?.DecodeTarget.Width ?? 0,
            TargetHeight = layout?.DecodeTarget.Height ?? 0,
        };
    }

    public bool CanAccept(PreviewSurface surface, bool hdrEnabled)
        => IsPending && surface.RequestId == _requestId
            && surface.ImageGeneration > 0
            && surface.ImageGeneration == _generation
            && surface.ImageGeneration > _displayedGeneration
            && _requestedHdr == hdrEnabled;

    public PreviewImageRefreshClose? Commit(PreviewSurface surface)
    {
        long previous = _displayedGeneration;
        _displayedGeneration = surface.ImageGeneration;
        IsPending = false;
        return previous > 0
            ? new PreviewImageRefreshClose(surface.RequestId, previous)
            : null;
    }

    public bool FinishUnaccepted(string requestId, long generation)
    {
        if (!IsPending || _requestId != requestId || _generation != generation)
            return false;
        IsPending = false;
        return true;
    }
}
