// SPDX-License-Identifier: AGPL-3.0-only

using GameTranslator.Core;

namespace GameTranslator.Core.Tests;

public class BubbleColorTests
{
    private const int W = 200, H = 100;

    /// <summary>BGRA kare: zemin <paramref name="bg"/>, içine bir dikdörtgen <paramref name="fill"/>.</summary>
    private static byte[] Frame((byte r, byte g, byte b) bg, ScreenBox? box = null, (byte r, byte g, byte b)? fill = null, (byte, byte, byte)? text = null)
    {
        var buf = new byte[W * H * 4];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var c = bg;
                if (box is { } bx && fill is { } f && x >= bx.MinX * W && x < bx.MaxX * W && y >= bx.MinY * H && y < bx.MaxY * H) c = f;
                var o = (y * W + x) * 4;
                buf[o] = c.b; buf[o + 1] = c.g; buf[o + 2] = c.r; buf[o + 3] = 255;
            }
        return buf;
    }

    [Theory]
    [InlineData(10, 120, 255, true)]
    [InlineData(0, 122, 255, true)]
    [InlineData(255, 255, 255, false)]
    [InlineData(235, 235, 240, false)]
    [InlineData(30, 30, 30, false)]
    [InlineData(0, 0, 0, false)]
    [InlineData(120, 120, 130, false)]
    public void IsBlue_Rule(double r, double g, double b, bool expected) => Assert.Equal(expected, BubbleColor.IsBlue(r, g, b));

    [Fact]
    public void BlueBubbleOnWhiteBackground_DetectedByDominantColor()
    {
        var box = new ScreenBox(0.5, 0.3, 0.3, 0.1);
        var buf = Frame((240, 240, 240), box, (10, 120, 255));
        Assert.True(BubbleColor.IsBlueBubble(buf, W * 4, W, H, box));
        Assert.False(BubbleColor.IsBlueBubble(buf, W * 4, W, H, new ScreenBox(0.05, 0.6, 0.3, 0.1)));
    }

    [Fact]
    public void TextPixelsAreMinority()
    {
        // Mavi zeminde beyaz yazı çizgileri: baskın renk yine mavi.
        var box = new ScreenBox(0.5, 0.3, 0.3, 0.1);
        var buf = Frame((240, 240, 240), box, (10, 120, 255));
        for (var x = 105; x < 160; x += 3)
            for (var y = 33; y < 37; y++)
            {
                var o = (y * W + x) * 4;
                buf[o] = buf[o + 1] = buf[o + 2] = 255;
            }
        Assert.True(BubbleColor.IsBlueBubble(buf, W * 4, W, H, box));
    }

    [Fact]
    public void UnreadableRegion_ReturnsNull()
    {
        var buf = Frame((240, 240, 240));
        Assert.Null(BubbleColor.IsBlueBubble(buf, W * 4, W, H, new ScreenBox(2, 2, 0.1, 0.1)));
        Assert.Null(BubbleColor.IsBlueBubble(buf, W * 4, W, H, new ScreenBox(0.1, 0.1, 0.0001, 0.0001)));
    }

    [Fact]
    public void ForFrame_FeedsAnalyze()
    {
        var buf = Frame((240, 240, 240), new ScreenBox(0.5, 0.3, 0.3, 0.1), (10, 120, 255));
        var hint = BubbleColor.ForFrame(buf, W * 4, W, H);
        Assert.True(hint(new ScreenBox(0.5, 0.3, 0.3, 0.1)));
        Assert.False(hint(new ScreenBox(0.05, 0.6, 0.3, 0.1)));
    }

    [Fact]
    public void MirrorColors_BackgroundAndContrastingTextColor()
    {
        // Koyu zemin, ortada beyaz yazı şeridi (bölgenin %6'sı): zemin "#1e1e1e", yazı "#ffffff".
        var buf = Frame((30, 30, 30));
        for (var y = 40; y < 50; y++)
            for (var x = 60; x < 140; x++)
            {
                var o = (y * W + x) * 4;
                buf[o] = buf[o + 1] = buf[o + 2] = 255;
            }
        var c = BubbleColor.MirrorColors(buf, W * 4, W, H, new ScreenBox(0.1, 0.1, 0.8, 0.8));
        Assert.Equal(("#1e1e1e", "#ffffff"), c!.Value);
    }

    [Fact]
    public void MirrorColors_NoContrastFallsBackToWhiteOrBlack()
    {
        Assert.Equal(("#f0f0f0", "#000000"), BubbleColor.MirrorColors(Frame((240, 240, 240)), W * 4, W, H, new ScreenBox(0.1, 0.1, 0.5, 0.5))!.Value);
        Assert.Equal(("#0a0a0a", "#ffffff"), BubbleColor.MirrorColors(Frame((10, 10, 10)), W * 4, W, H, new ScreenBox(0.1, 0.1, 0.5, 0.5))!.Value);
        Assert.Null(BubbleColor.MirrorColors(Frame((10, 10, 10)), W * 4, W, H, new ScreenBox(2, 2, 0.1, 0.1)));
    }

    [Fact]
    public void IsSolidCard_UniformIsCardGradientIsNot()
    {
        Assert.True(BubbleColor.IsSolidCard(Frame((200, 40, 40)), W * 4, W, H, new ScreenBox(0.1, 0.1, 0.5, 0.5)));
        var gradient = new byte[W * H * 4];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var o = (y * W + x) * 4;
                gradient[o] = gradient[o + 1] = gradient[o + 2] = (byte)(x * 255 / (W - 1));
                gradient[o + 3] = 255;
            }
        Assert.False(BubbleColor.IsSolidCard(gradient, W * 4, W, H, new ScreenBox(0, 0, 1, 1)));
        // Okunamayan bölge: kart sayılır (Mac ile aynı).
        Assert.True(BubbleColor.IsSolidCard(gradient, W * 4, W, H, new ScreenBox(2, 2, 0.1, 0.1)));
    }
}
