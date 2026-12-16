using Avalonia;
using FloatingMediaController.Platform;
using Xunit;

namespace FloatingMediaController.Tests.App;

public class BlurRegionTests
{
    [Fact]
    public void RoundedRegion_CoversTheRectangleWithoutTheCorners()
    {
        var bounds = new PixelRect(10, 20, 100, 60);
        var rects = X11.RoundedRegion(bounds, 12);

        // Every strip stays inside the bounds, and they tile it row by row with no gaps or overlaps.
        Assert.All(rects, r => Assert.True(bounds.Contains(r), r.ToString()));
        var rows = rects.SelectMany(r => Enumerable.Range(r.Y, r.Height)).OrderBy(y => y).ToList();
        Assert.Equal(Enumerable.Range(20, 60), rows);

        // The corner pixel is left out, the middle of an edge is kept, and the region is symmetric.
        Assert.DoesNotContain(rects, r => r.Contains(new PixelPoint(10, 20)));
        Assert.Contains(rects, r => r.Contains(new PixelPoint(60, 20)));
        Assert.Contains(rects, r => r.Contains(new PixelPoint(10, 50)));
        var top = rects.First();
        var bottom = rects.Last();
        Assert.Equal((top.X, top.Width), (bottom.X, bottom.Width));
        Assert.Equal(12 * 2 + 1, rects.Count); // 12 strips per corner pair, plus the middle
    }

    [Fact]
    public void RoundedRegion_WithoutRadius_IsTheRectangle()
    {
        var bounds = new PixelRect(0, 0, 40, 30);
        Assert.Equal(new[] { bounds }, X11.RoundedRegion(bounds, 0));
    }

    [Fact]
    public void RoundedRegion_ClampsTheRadiusToHalfTheHeight()
    {
        var rects = X11.RoundedRegion(new PixelRect(0, 0, 100, 20), 50); // a pill
        Assert.Equal(20, rects.Count);
        Assert.Equal(Enumerable.Range(0, 20), rects.Select(r => r.Y));
    }
}
