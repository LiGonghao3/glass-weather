using GlassWeather.Core.Display;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class DisplayTests
{
    private const float Full = 600, Least = 240, Compact = 176;

    [Theory]
    [InlineData(1392, 1, 600)]       // 2560×1440
    [InlineData(1032, 1.5, 600)]     // 1920×1080 at 150 %
    [InlineData(996, 1.75, 553)]     // 1920×1080 at 175 %: lower than the screen's 569
    [InlineData(708, 1.25, 550)]     // 1366×768 at 125 %
    [InlineData(300, 2, 240)]        // never lower than what the panel needs to be of use
    public void OpenCardFitsTheWorkArea(int workHeight, float scale, float expected) =>
        Assert.Equal(expected, CardPlacement.OpenHeight(workHeight, scale, Full, Least));

    [Fact]
    public void OpeningMovesUpOnlyAsFarAsNeeded()
    {
        Assert.Equal(100, CardPlacement.OpenTop(100, 600, 0, 1392, 1));
        Assert.Equal(784, CardPlacement.OpenTop(1100, 600, 0, 1392, 1));   // bottom at 1384, 8 above the taskbar
        Assert.Equal(8, CardPlacement.OpenTop(300, 544, 0, 560, 1));
        Assert.Equal(1440 + 12, CardPlacement.OpenTop(1700, 544, 1440, 1440 + 840, 1.5f));   // a screen below another
    }

    [Fact]
    public void ClosingEndsWhereOpeningStarted()
    {
        Assert.Equal(1100, CardPlacement.SlideTop(1100, 784, Compact, Compact, Full));
        Assert.Equal(784, CardPlacement.SlideTop(1100, 784, Full, Compact, Full));
        for (var h = Compact; h <= Full; h++)   // the bottom edge never passes the opened one on the way
            Assert.True(CardPlacement.SlideTop(1100, 784, h, Compact, Full) + h <= 1384.01f);
    }

    // The convention of Microsoft's DXGIDesktopDuplication sample (SetDirtyVert): at 90° an image rectangle lands on the
    // desktop at left = width - bottom, top = left; at 270° at left = top, top = height - right.
    [Fact]
    public void RotatedScreensMapLikeTheDuplicationSample()
    {
        const int w = 1080, h = 1920;
        Assert.Equal((200, 780, 500, 980), ScreenRotation.ToImage(100, 200, 300, 500, w, h, 1));
        Assert.Equal((1420, 100, 1720, 300), ScreenRotation.ToImage(100, 200, 300, 500, w, h, 3));
        Assert.Equal((780, 1420, 980, 1720), ScreenRotation.ToImage(100, 200, 300, 500, w, h, 2));
        Assert.Equal((100, 200, 300, 500), ScreenRotation.ToImage(100, 200, 300, 500, w, h, 0));
        // there and back
        var (l, t, r, b) = ScreenRotation.ToImage(100, 200, 300, 500, w, h, 1);
        Assert.Equal((100, 200, 300, 500), (w - b, l, w - t, r));
        (l, t, r, b) = ScreenRotation.ToImage(100, 200, 300, 500, w, h, 3);
        Assert.Equal((100, 200, 300, 500), (t, h - r, b, h - l));
    }
}
