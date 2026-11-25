using Gladhen3.Services;
using Xunit;

namespace Gladhen3.Tests;

/*
 * A model's description sits beside it where anything can edit it.  Every
 * number in it has to be one a picture can be fed with.
 */
public sealed class OrientationModelSpecTests
{
    private static readonly OrientationModelSpec Valid = new();

    [Fact]
    public void DefaultsAreWithinBounds()
    {

        Assert.True(Valid.IsWithinBounds);
    }

    [Theory]
    [InlineData(0, 224)]
    [InlineData(224, -1)]
    [InlineData(OrientationModelSpec.MaxInputEdge + 1, 224)]
    [InlineData(224, int.MaxValue)]
    public void RejectsInputSize(int width, int height)
    {

        Assert.False((Valid with
        {
            Width = width,
            Height = height
        }).IsWithinBounds);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void RejectsCropShare(double share)
    {

        Assert.False((Valid with { CropShare = share }).IsWithinBounds);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(float.NaN)]
    [InlineData(float.NegativeInfinity)]
    public void RejectsScale(float scale)
    {

        Assert.False((Valid with { Scale = scale }).IsWithinBounds);
    }

    /* A zero deviation divides by zero: every input becomes Infinity. */
    [Fact]
    public void RejectsZeroDeviation()
    {

        Assert.False((Valid with
        {
            Std = new[] { 0.2f, 0f, 0.2f }
        }).IsWithinBounds);
    }

    [Fact]
    public void RejectsNaNMean()
    {

        Assert.False((Valid with
        {
            Mean = new[] { 0.5f, float.NaN, 0.5f }
        }).IsWithinBounds);
    }

    [Fact]
    public void RejectsWrongChannelCount()
    {

        Assert.False((Valid with
        {
            Mean = new[] { 0.5f, 0.5f }
        }).IsWithinBounds);
    }

    [Fact]
    public void RejectsUnknownChannelOrder()
    {

        Assert.False((Valid with { Channels = "RGBA" }).IsWithinBounds);
    }

    /*
	 * Finite, but the arithmetic is not: a white pixel times float.MaxValue
	 * is Infinity, as is a large mean over a tiny deviation.
	 */
    [Fact]
    public void RejectsOverflowingScale()
    {

        Assert.False((Valid with
        {
            Scale = float.MaxValue
        }).IsWithinBounds);
    }

    [Fact]
    public void RejectsOverflowingNormalisation()
    {

        Assert.False((Valid with
        {
            Mean = new[] { 3e38f, 0.5f, 0.5f },
            Std = new[] { 1e-5f, 0.2f, 0.2f }
        }).IsWithinBounds);
    }

    [Fact]
    public void NormalisesEveryPixelFinitely()
    {
        int c, v;

        for (c = 0; c < 3; c++)
        {
            for (v = 0; v <= 255; v++)
                Assert.True(float.IsFinite(Valid.Normalise(v, c)));
        }
    }
}
