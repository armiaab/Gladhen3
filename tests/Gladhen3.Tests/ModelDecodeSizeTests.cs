using System;
using Gladhen3.Services;
using Xunit;

namespace Gladhen3.Tests;

/*
 * A model is fed from a picture decoded near its input size.  The crop
 * share and the source's shape both stretch that picture; it must stay
 * within a bitmap a lane can hold.
 */
public sealed class ModelDecodeSizeTests
{
    private static readonly OrientationModelSpec Spec = new();

    private static void AssertBounded(int width, int height)
    {

        Assert.InRange(width, 1, BgraPicture.MaxDecodeEdge);
        Assert.InRange(height, 1, BgraPicture.MaxDecodeEdge);
        Assert.True((long)width * height <= BgraPicture.MaxDecodePixels);
    }

    /* An A4 scan at 300 dpi: short side to 256, as the model expects. */
    [Fact]
    public void LeavesOrdinaryPagesAlone()
    {
        int w, h;

        (w, h) = BgraPicture.DecodeSize(2480, 3508, Spec);
        Assert.Equal(256, w);
        Assert.Equal(362, h);
    }

    /*
	 * The review's case: 0.001 asked for 224,000 pixels a side, about
	 * 200 GB as BGRA.
	 */
    [Theory]
    [InlineData(1000, 1000)]
    [InlineData(2480, 3508)]
    public void BoundsTinyCropShares(int width, int height)
    {
        int w, h;

        (w, h) = BgraPicture.DecodeSize(width, height,
            Spec with { CropShare = 0.001 });
        AssertBounded(w, h);
    }

    [Theory]
    [InlineData(ModelResize.Crop, 100, 1_000_000)]
    [InlineData(ModelResize.Crop, 1_000_000, 1)]
    [InlineData(ModelResize.Stretch, 10, 60_000)]
    [InlineData(ModelResize.Fit, 60_000, 60_000)]
    public void BoundsExtremeShapes(ModelResize resize, int width, int height)
    {
        int w, h;

        (w, h) = BgraPicture.DecodeSize(width, height,
            Spec with { Resize = resize });
        AssertBounded(w, h);
    }

    /* Every picture still keeps its shape, within a pixel. */
    [Fact]
    public void KeepsTheAspectRatio()
    {
        int w, h;

        (w, h) = BgraPicture.DecodeSize(100, 1_000_000, Spec);
        Assert.Equal(BgraPicture.MaxDecodeEdge, h);
        Assert.InRange(w, 0, 2);
    }
}
