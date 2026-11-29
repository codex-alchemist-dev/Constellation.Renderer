using Cdax.Constellation.Renderer.Core;
using Xunit;

namespace Cdax.Constellation.Renderer.Tests;

public sealed class SpatialOrderTests
{
    private static readonly TileBounds _box2D = new(-100f, -100f, 0f, 100f, 100f, 0f);
    private static readonly TileBounds _box3D = new(-100f, -100f, -100f, 100f, 100f, 100f);

    [Fact]
    public void MortonCode_2D_CornersAndKnownInterleave()
    {
        Assert.Equal(0UL, SpatialOrder.MortonCode(0f, 0f, 0f, 2));
        Assert.Equal((1UL << 62) - 1, SpatialOrder.MortonCode(1f, 1f, 0f, 2));
        // x bits sit at odd positions, y bits at even positions.
        Assert.Equal(2UL * (((1UL << 62) - 1) / 3), SpatialOrder.MortonCode(1f, 0f, 0f, 2));
        Assert.Equal(((1UL << 62) - 1) / 3, SpatialOrder.MortonCode(0f, 1f, 0f, 2));
        // One cell in from the origin: qx = 1 (x bit 0 at position 1) and qy = 2 (y bit 1 at position 2) give 2 + 4.
        float cell = MathF.ScaleB(1f, -SpatialOrder.Bits2D);
        Assert.Equal(6UL, SpatialOrder.MortonCode(cell, 2f * cell, 0f, 2));
    }

    [Fact]
    public void MortonCode_3D_CornersAndAxisOrder()
    {
        Assert.Equal(0UL, SpatialOrder.MortonCode(0f, 0f, 0f, 3));
        Assert.Equal((1UL << 63) - 1, SpatialOrder.MortonCode(1f, 1f, 1f, 3));
        ulong unit = ((1UL << 63) - 1) / 7; // one bit per level: 1 + 8 + 64 + ... for each axis
        Assert.Equal(4UL * unit, SpatialOrder.MortonCode(1f, 0f, 0f, 3));
        Assert.Equal(2UL * unit, SpatialOrder.MortonCode(0f, 1f, 0f, 3));
        Assert.Equal(1UL * unit, SpatialOrder.MortonCode(0f, 0f, 1f, 3));
    }

    [Fact]
    public void MortonCode_TopBitsGiveChildIndex()
    {
        Assert.Equal(4UL, SpatialOrder.MortonCode(0.6f, 0.1f, 0.1f, 3) >> 60);
        Assert.Equal(2UL, SpatialOrder.MortonCode(0.1f, 0.6f, 0.1f, 3) >> 60);
        Assert.Equal(1UL, SpatialOrder.MortonCode(0.1f, 0.1f, 0.6f, 3) >> 60);
        Assert.Equal(2UL, SpatialOrder.MortonCode(0.6f, 0.1f, 0f, 2) >> 60);
        Assert.Equal(1UL, SpatialOrder.MortonCode(0.1f, 0.6f, 0f, 2) >> 60);
    }

    [Fact]
    public void MortonCode_ClampsOutOfRangeValues()
    {
        Assert.Equal(0UL, SpatialOrder.MortonCode(-5f, -5f, -5f, 3));
        Assert.Equal((1UL << 63) - 1, SpatialOrder.MortonCode(2f, 2f, 2f, 3));
        Assert.Equal((1UL << 62) - 1, SpatialOrder.MortonCode(2f, 2f, 0f, 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void MortonCode_RejectsOtherDimensions(int dimensions)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SpatialOrder.MortonCode(0.5f, 0.5f, 0.5f, dimensions));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void MortonOrder_IsPermutationSortedWithStableTies(int dimensions)
    {
        var rng = new Random(11 + dimensions);
        const int count = 5000;
        var positions = new float[count * dimensions];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = (float)((rng.NextDouble() * 200.0) - 100.0);
        }

        // Copy some points onto others so equal codes (ties) are certain.
        for (int i = 0; i < 500; i++)
        {
            int src = rng.Next(count) * dimensions;
            int dst = rng.Next(count) * dimensions;
            for (int a = 0; a < dimensions; a++)
            {
                positions[dst + a] = positions[src + a];
            }
        }

        TileBounds bounds = dimensions == 3 ? _box3D : _box2D;
        int[] order = SpatialOrder.MortonOrder(positions, dimensions, bounds, out ulong[] codes);

        Assert.Equal(count, order.Length);
        Assert.Equal(Enumerable.Range(0, count), order.OrderBy(i => i));
        for (int r = 1; r < count; r++)
        {
            Assert.True(codes[r - 1] <= codes[r]);
            if (codes[r - 1] == codes[r])
            {
                Assert.True(order[r - 1] < order[r], "Equal codes must keep ascending original index.");
            }
        }

        int[] again = SpatialOrder.MortonOrder(positions, dimensions, bounds, out ulong[] againCodes);
        Assert.Equal(order, again);
        Assert.Equal(codes, againCodes);
    }

    [Fact]
    public void MortonOrder_RejectsNonFiniteAndBadLength()
    {
        Assert.Throws<ArgumentException>(() => MortonOrderOf([1f, float.NaN, 2f, 3f], 2));
        Assert.Throws<ArgumentException>(() => MortonOrderOf([1f, 2f, float.PositiveInfinity], 3));
        Assert.Throws<ArgumentException>(() => MortonOrderOf([1f, 2f, 3f], 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => MortonOrderOf([1f, 2f], 5));
    }

    private static void MortonOrderOf(float[] positions, int dimensions)
    {
        TileBounds bounds = dimensions == 3 ? _box3D : _box2D;
        _ = SpatialOrder.MortonOrder(positions, dimensions, bounds, out _);
    }
}
