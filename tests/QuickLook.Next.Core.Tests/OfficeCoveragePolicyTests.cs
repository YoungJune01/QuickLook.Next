using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class OfficeCoveragePolicyTests
{
    [Fact]
    public void Complete_page_coverage_can_still_be_partial_for_truncated_content()
    {
        OfficeCoverage coverage = OfficeCoveragePolicy.Evaluate(1, 1, 1, 6, 16, contentTruncated: true);

        Assert.True(coverage.IsPartial);
        Assert.True(coverage.IsContentTruncated);
        Assert.Equal(1, coverage.RepresentedPages);
        Assert.Equal(1, coverage.TotalPages);
    }

    [Fact]
    public void Complete_untruncated_coverage_is_not_partial()
    {
        OfficeCoverage coverage = OfficeCoveragePolicy.Evaluate(2, 2, 2, 6, 16, contentTruncated: false);

        Assert.False(coverage.IsPartial);
        Assert.False(coverage.IsContentTruncated);
    }
}
