using QuickLook.Next.App;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class ImagePixelLayoutTests
{
    [Theory]
    [InlineData(519, 665, 1.0, 299, 665)]
    [InlineData(346, 443.6, 1.5, 299, 665)]
    [InlineData(415.2, 532, 1.25, 299, 665)]
    public void Fit_decodes_to_the_same_size_the_sprite_displays(
        double widthDip, double heightDip, double dpi, uint width, uint height)
    {
        var layout = ImagePixelLayout.Create(new(1200, 2670), widthDip, heightDip, dpi, zoom: 1)!.Value;
        Assert.Equal(new ImagePixelSize(width, height), layout.Display);
        Assert.Equal(layout.Display, layout.ExpectedSurface);
        const double visualOrigin = 14.25;
        double screenX = (visualOrigin + layout.SnapOffset(24.6, visualOrigin)) * dpi;
        Assert.Equal(Math.Round(screenX), screenX, precision: 8);
    }

    [Fact]
    public void Zoom_updates_display_size_without_requesting_pixels_beyond_source_or_decoder_limits()
    {
        var source = new ImagePixelSize(1200, 2670);
        var fit = ImagePixelLayout.Create(source, 519, 665, 1, zoom: 1)!.Value;
        var enlarged = ImagePixelLayout.Create(source, 519, 665, 1, zoom: 2)!.Value;
        Assert.Equal(new ImagePixelSize(598, 1330), enlarged.Display);
        Assert.Equal(enlarged.Display, enlarged.ExpectedSurface);

        var actual = ImagePixelLayout.Create(source, 519, 665, 1, zoom: 1 / fit.FitScale)!.Value;
        Assert.Equal(source, actual.Display);
        Assert.Equal(new ImagePixelSize(920, 2048), actual.ExpectedSurface);

        var small = ImagePixelLayout.Create(new(80, 160), 519, 665, 1.5, zoom: 2)!.Value;
        Assert.Equal(new ImagePixelSize(160, 320), small.Display);
        Assert.Equal(new ImagePixelSize(80, 160), small.ExpectedSurface);
    }

    [Theory]
    [InlineData(0, 1200, 1.0)]
    [InlineData(519, 0, 1.0)]
    [InlineData(519, 665, 0)]
    [InlineData(double.NaN, 665, 1.0)]
    [InlineData(519, double.PositiveInfinity, 1.0)]
    public void Rejects_unmeasured_or_invalid_viewport(double width, double height, double dpi)
        => Assert.Null(ImagePixelLayout.Create(new(1200, 2670), width, height, dpi, zoom: 1));

    [Theory]
    [InlineData(0u, 0u, true)]
    [InlineData(519u, 665u, true)]
    [InlineData(2048u, 2048u, true)]
    [InlineData(0u, 665u, false)]
    [InlineData(519u, 0u, false)]
    [InlineData(2049u, 665u, false)]
    [InlineData(519u, uint.MaxValue, false)]
    public void Refresh_request_requires_both_bounded_dimensions_or_legacy_defaults(uint width, uint height, bool valid)
        => Assert.Equal(valid, PreviewImageRefresh.IsValidTarget(width, height));

    [Fact]
    public void Only_changed_resolution_refreshes_and_failure_does_not_retry_the_same_target()
    {
        var state = new ImageDisplayRefreshState();
        state.Begin("current", hdrEnabled: false);
        var fit = ImagePixelLayout.Create(new(1200, 2670), 519, 665, 1, 1)!.Value;
        var larger = ImagePixelLayout.Create(new(1200, 2670), 519, 665, 1, 2)!.Value;
        Assert.Null(state.Request("current", false, fit, new(299, 665)));

        var first = Assert.IsType<PreviewImageRefresh>(state.Request("current", false, fit, new(294, 654)));
        Assert.True(state.IsPending);
        Assert.Equal(519u, first.TargetWidth);
        Assert.Equal(665u, first.TargetHeight);
        Assert.Equal(first, Assert.IsType<PreviewImageRefresh>(ProtocolJson.Deserialize(ProtocolJson.Serialize(first))));
        Assert.False(state.FinishUnaccepted("older-request", first.ImageGeneration));
        Assert.True(state.FinishUnaccepted("current", first.ImageGeneration));
        Assert.False(state.IsPending);
        Assert.Null(state.Request("current", false, fit, new(294, 654)));

        var next = Assert.IsType<PreviewImageRefresh>(state.Request("current", false, larger, new(294, 654)));
        Assert.Equal(first.ImageGeneration + 1, next.ImageGeneration);
        Assert.False(state.FinishUnaccepted("current", first.ImageGeneration));
        state.Clear();
        Assert.False(state.IsPending);
        Assert.False(state.FinishUnaccepted("current", next.ImageGeneration));
    }
}
