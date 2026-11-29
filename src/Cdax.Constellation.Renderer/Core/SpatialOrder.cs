namespace Cdax.Constellation.Renderer.Core;

/// <summary>
/// Morton (Z-order) codes for points in a 2D square or 3D cube. Interleaving the quantised axes puts nodes that are
/// close in space close in the sorted order, so a tile is one contiguous code interval (see <see cref="PointTileTree"/>).
/// At each level from the top, the child index is (xbit &lt;&lt; (dims - 1)) | (ybit &lt;&lt; (dims - 2)) | zbit (3D only).
/// </summary>
public static class SpatialOrder
{
    /// <summary>Quantisation depth per axis for 2D codes (2 * 31 = 62 bits).</summary>
    public const int Bits2D = 31;

    /// <summary>Quantisation depth per axis for 3D codes (3 * 21 = 63 bits).</summary>
    public const int Bits3D = 21;

    /// <summary>
    /// Morton code of a point in the unit square or cube. Values are clamped to [0, 1]; values of 1 or more map to the
    /// last cell (2^bits - 1) and NaN maps to the first cell. <paramref name="nz"/> is ignored when <paramref name="dimensions"/> is 2.
    /// </summary>
    public static ulong MortonCode(float nx, float ny, float nz, int dimensions)
    {
        ValidateDimensions(dimensions);
        return Code(nx, ny, nz, dimensions);
    }

    /// <summary>
    /// Sorts points by Morton code, normalised with <paramref name="bounds"/> (z is ignored for 2D). Returns
    /// <c>order</c> where <c>order[newRank]</c> is the original index, and <paramref name="sortedCodes"/> where
    /// <c>sortedCodes[newRank]</c> is that node's code. Ties keep the original index order, so the result is deterministic.
    /// </summary>
    /// <param name="positions">Dimensions floats per node.</param>
    /// <param name="dimensions">2 or 3.</param>
    /// <param name="bounds">The box that maps to the unit square or cube.</param>
    /// <param name="sortedCodes">Codes in sorted order.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dimensions"/> is not 2 or 3.</exception>
    /// <exception cref="ArgumentException">The length is not a multiple of <paramref name="dimensions"/>, or a coordinate is not finite.</exception>
    public static int[] MortonOrder(ReadOnlySpan<float> positions, int dimensions, in TileBounds bounds, out ulong[] sortedCodes)
    {
        ValidateDimensions(dimensions);
        if (positions.Length % dimensions != 0)
        {
            throw new ArgumentException("Positions must hold dimensions floats per node.", nameof(positions));
        }

        int count = positions.Length / dimensions;
        double minX = bounds.MinX;
        double minY = bounds.MinY;
        double minZ = bounds.MinZ;
        double spanX = bounds.MaxX - bounds.MinX;
        double spanY = bounds.MaxY - bounds.MinY;
        double spanZ = bounds.MaxZ - bounds.MinZ;

        var keys = new ulong[count];
        var order = new int[count];
        for (int i = 0; i < count; i++)
        {
            int b = i * dimensions;
            float x = positions[b];
            float y = positions[b + 1];
            float z = dimensions == 3 ? positions[b + 2] : 0f;
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            {
                throw new ArgumentException($"Position {i} is not finite.", nameof(positions));
            }

            keys[i] = Code(
                Normalise(x, minX, spanX),
                Normalise(y, minY, spanY),
                dimensions == 3 ? Normalise(z, minZ, spanZ) : 0.0,
                dimensions);
            order[i] = i;
        }

        Array.Sort(keys, order);
        SortWithIndexTies(keys, order);
        sortedCodes = keys;
        return order;
    }

    /// <summary>Quantises one axis to <paramref name="bits"/> bits. Clamps to the cell range; NaN maps to 0.</summary>
    internal static ulong Quantise(double value, int bits)
    {
        ulong cells = 1UL << bits;
        if (double.IsNaN(value) || value <= 0.0)
        {
            return 0;
        }

        double scaled = value * cells;
        if (scaled >= cells)
        {
            return cells - 1;
        }

        return (ulong)Math.Floor(scaled);
    }

    /// <summary>
    /// Interleaves the low <paramref name="bits"/> bits of x, y and z (z is only used in 3D). Bit b of axis x lands at
    /// position b * dims + (dims - 1), y at b * dims + (dims - 2), and z at b * 3 (3D only). The same rule builds
    /// codes and tile prefixes, so a tile prefix shifted left by dims * (MaxLevel - level) is its code interval.
    /// </summary>
    internal static ulong Interleave(ulong x, ulong y, ulong z, int bits, int dimensions)
    {
        ulong mask = bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1UL;
        x &= mask;
        y &= mask;
        return dimensions == 3
            ? (Spread3(x) << 2) | (Spread3(y) << 1) | Spread3(z & mask)
            : (Spread2(x) << 1) | Spread2(y);
    }

    private static ulong Spread2(ulong v)
    {
        v = (v | (v << 16)) & 0x0000FFFF0000FFFFUL;
        v = (v | (v << 8)) & 0x00FF00FF00FF00FFUL;
        v = (v | (v << 4)) & 0x0F0F0F0F0F0F0F0FUL;
        v = (v | (v << 2)) & 0x3333333333333333UL;
        v = (v | (v << 1)) & 0x5555555555555555UL;
        return v;
    }

    private static ulong Spread3(ulong v)
    {
        v &= 0x1FFFFFUL;
        v = (v | (v << 32)) & 0x1F00000000FFFFUL;
        v = (v | (v << 16)) & 0x1F0000FF0000FFUL;
        v = (v | (v << 8)) & 0x100F00F00F00F00FUL;
        v = (v | (v << 4)) & 0x10C30C30C30C30C3UL;
        v = (v | (v << 2)) & 0x1249249249249249UL;
        return v;
    }

    private static ulong Compact2(ulong v)
    {
        v &= 0x5555555555555555UL;
        v = (v | (v >> 1)) & 0x3333333333333333UL;
        v = (v | (v >> 2)) & 0x0F0F0F0F0F0F0F0FUL;
        v = (v | (v >> 4)) & 0x00FF00FF00FF00FFUL;
        v = (v | (v >> 8)) & 0x0000FFFF0000FFFFUL;
        v = (v | (v >> 16)) & 0x00000000FFFFFFFFUL;
        return v;
    }

    private static ulong Compact3(ulong v)
    {
        v &= 0x1249249249249249UL;
        v = (v | (v >> 2)) & 0x10C30C30C30C30C3UL;
        v = (v | (v >> 4)) & 0x100F00F00F00F00FUL;
        v = (v | (v >> 8)) & 0x1F0000FF0000FFUL;
        v = (v | (v >> 16)) & 0x1F00000000FFFFUL;
        v = (v | (v >> 32)) & 0x1FFFFFUL;
        return v;
    }

    /// <summary>Inverse of <see cref="Interleave"/>: recovers the x, y and z coordinates (z is 0 in 2D) from a code of <paramref name="bits"/> bits per axis.</summary>
    internal static void Deinterleave(ulong code, int bits, int dimensions, out ulong x, out ulong y, out ulong z)
    {
        ulong mask = bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1UL;
        if (dimensions == 3)
        {
            x = Compact3(code >> 2) & mask;
            y = Compact3(code >> 1) & mask;
            z = Compact3(code) & mask;
        }
        else
        {
            x = Compact2(code >> 1) & mask;
            y = Compact2(code) & mask;
            z = 0;
        }
    }

    /// <summary>Sorts <paramref name="keys"/> and <paramref name="items"/> together, then orders each run of equal keys by item value.</summary>
    internal static void SortWithIndexTies<TKey>(TKey[] keys, int[] items)
    {
        Array.Sort(keys, items);
        int start = 0;
        while (start < keys.Length)
        {
            int end = start + 1;
            while (end < keys.Length && EqualityComparer<TKey>.Default.Equals(keys[end], keys[start]))
            {
                end++;
            }

            if (end - start > 1)
            {
                Array.Sort(items, start, end - start);
            }

            start = end;
        }
    }

    private static ulong Code(double nx, double ny, double nz, int dimensions)
    {
        int bits = dimensions == 3 ? Bits3D : Bits2D;
        return Interleave(
            Quantise(nx, bits),
            Quantise(ny, bits),
            dimensions == 3 ? Quantise(nz, bits) : 0UL,
            bits,
            dimensions);
    }

    private static double Normalise(double value, double min, double span) => span > 0.0 ? (value - min) / span : 0.0;

    private static void ValidateDimensions(int dimensions)
    {
        if (dimensions is not (2 or 3))
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "Dimensions must be 2 or 3.");
        }
    }
}
