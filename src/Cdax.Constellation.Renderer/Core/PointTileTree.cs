namespace Cdax.Constellation.Renderer.Core;

/// <summary>
/// A data-backed implicit quadtree (2D) or octree (3D) over a scene's nodes. Nodes are sorted by Morton code, so every
/// tile is one contiguous code interval and its nodes are found by binary search. Edges are remapped to the new node ranks
/// and sorted by their low endpoint, so a tile's edges are contiguous too. Works with <see cref="ViewSelector"/> like the
/// synthetic <see cref="ImplicitTileTree"/>.
/// </summary>
public sealed class PointTileTree : ITileTree
{
    private readonly ulong[] _codes;
    private readonly int[] _edgeLow;
    private readonly float[] _positions;
    private readonly int[] _originalIndex;
    private readonly int[] _originalEdgeIndex;
    private readonly int _sampleSize;

    private PointTileTree(
        RenderScene scene,
        int dimensions,
        TileBounds rootBounds,
        float[] positions,
        ulong[] codes,
        int[] originalIndex,
        int[] originalEdgeIndex,
        int[] edgePairs,
        int leafCapacity,
        int sampleSize)
    {
        Scene = scene;
        Dimensions = dimensions;
        MaxLevel = dimensions == 3 ? SpatialOrder.Bits3D : SpatialOrder.Bits2D;
        RootBounds = rootBounds;
        LeafCapacity = leafCapacity;
        _positions = positions;
        _codes = codes;
        _originalIndex = originalIndex;
        _originalEdgeIndex = originalEdgeIndex;
        _sampleSize = sampleSize;
        _edgeLow = new int[originalEdgeIndex.Length];
        for (int e = 0; e < _edgeLow.Length; e++)
        {
            _edgeLow[e] = edgePairs[2 * e];
        }
    }

    /// <summary>The remapped scene: node i is the i-th node in Morton order, and edges are (low, high) with low &lt;= high, sorted.</summary>
    public RenderScene Scene { get; }

    public int Dimensions { get; }

    /// <summary>Deepest level (21 in 3D, 31 in 2D). Tiles at this level are always leaves.</summary>
    public int MaxLevel { get; }

    /// <summary>A tile with at most this many nodes is a leaf.</summary>
    public int LeafCapacity { get; }

    /// <summary>The root box: a square (2D, z = 0) or a cube (3D) that encloses every point.</summary>
    public TileBounds RootBounds { get; }

    /// <summary>Node positions in Morton order, <see cref="Dimensions"/> floats per node.</summary>
    public ReadOnlyMemory<float> Positions => _positions;

    /// <summary>Sorted Morton codes, one per node in rank order.</summary>
    public ReadOnlyMemory<ulong> SortedCodes => _codes;

    /// <summary>Rank to original node index: <c>OriginalIndex[newRank]</c>.</summary>
    public ReadOnlyMemory<int> OriginalIndex => _originalIndex;

    /// <summary>Sorted-edge position to original edge index: <c>OriginalEdgeIndex[sortedEdge]</c>.</summary>
    public ReadOnlyMemory<int> OriginalEdgeIndex => _originalEdgeIndex;

    /// <summary>
    /// Builds the tree. Throws <see cref="ArgumentException"/> when positions are not <c>scene.NodeCount * dimensions</c> finite
    /// floats, and <see cref="ArgumentOutOfRangeException"/> for a bad dimension or limit.
    /// </summary>
    /// <param name="scene">Topology. Its node count gives the number of points; its edges are remapped.</param>
    /// <param name="positions">Node positions, <paramref name="dimensions"/> floats per node.</param>
    /// <param name="dimensions">2 or 3.</param>
    /// <param name="leafCapacity">Tiles with at most this many nodes are leaves.</param>
    /// <param name="sampleSize">Instances a coarse draw of a tile costs at most.</param>
    public static PointTileTree Build(RenderScene scene, ReadOnlySpan<float> positions, int dimensions, int leafCapacity = 4096, int sampleSize = 256)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (dimensions is not (2 or 3))
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "Dimensions must be 2 or 3.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leafCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleSize);
        int count = scene.NodeCount;
        if ((long)positions.Length != (long)count * dimensions)
        {
            throw new ArgumentException("Positions must hold dimensions floats for every scene node.", nameof(positions));
        }

        TileBounds root = ComputeRootBounds(positions, count, dimensions);
        int[] order = SpatialOrder.MortonOrder(positions, dimensions, root, out ulong[] codes);

        var rank = new int[count];
        for (int r = 0; r < count; r++)
        {
            rank[order[r]] = r;
        }

        var sortedPositions = new float[positions.Length];
        for (int r = 0; r < count; r++)
        {
            int from = order[r] * dimensions;
            int to = r * dimensions;
            for (int a = 0; a < dimensions; a++)
            {
                sortedPositions[to + a] = positions[from + a];
            }
        }

        ReadOnlySpan<int> pairs = scene.EdgePairs.Span;
        int edgeCount = scene.EdgeCount;
        var keys = new ulong[edgeCount];
        var items = new int[edgeCount];
        for (int e = 0; e < edgeCount; e++)
        {
            int a = rank[pairs[2 * e]];
            int b = rank[pairs[(2 * e) + 1]];
            int low = Math.Min(a, b);
            int high = Math.Max(a, b);
            keys[e] = ((ulong)(uint)low << 32) | (uint)high;
            items[e] = e;
        }

        SpatialOrder.SortWithIndexTies(keys, items);
        var edgePairs = new int[2 * edgeCount];
        for (int e = 0; e < edgeCount; e++)
        {
            edgePairs[2 * e] = (int)(keys[e] >> 32);
            edgePairs[(2 * e) + 1] = (int)(uint)keys[e];
        }

        var remapped = new RenderScene(count, edgePairs);
        return new PointTileTree(
            remapped,
            dimensions,
            root,
            sortedPositions,
            codes,
            order,
            items,
            edgePairs,
            leafCapacity,
            sampleSize);
    }

    /// <summary>
    /// The node range of a tile as (first rank, count). The tile at level L with coordinates (X, Y, Z) covers codes
    /// [prefix &lt;&lt; shift, (prefix + 1) &lt;&lt; shift), where prefix is the L-bit interleave of X, Y, Z and shift = dims * (MaxLevel - L).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The level is outside [0, MaxLevel] or a coordinate is outside [0, 2^level).</exception>
    public (int Start, int Count) NodeRange(in TileKey key)
    {
        ulong prefix = Prefix(key, out int shift);
        ulong low = prefix << shift;
        ulong high = (prefix + 1UL) << shift;
        int start = LowerBound<ulong>(_codes, low);
        int end = LowerBound<ulong>(_codes, high);
        return (start, end - start);
    }

    /// <summary>The edges whose low endpoint rank lies in the tile's node range, as (first sorted edge, count).</summary>
    public (int Start, int Count) EdgeRange(in TileKey key)
    {
        (int nodeStart, int nodeCount) = NodeRange(key);
        int start = LowerBound<int>(_edgeLow, nodeStart);
        int end = LowerBound<int>(_edgeLow, nodeStart + nodeCount);
        return (start, end - start);
    }

    public TileInfo GetInfo(in TileKey key)
    {
        (_, int count) = NodeRange(key);
        bool leaf = count <= LeafCapacity || key.Level == MaxLevel;
        return new TileInfo(BoundsOf(key), count, (int)Math.Min(count, _sampleSize), leaf);
    }

    /// <summary>Writes the non-empty children in Morton order and returns how many. <paramref name="destination"/> needs room for 8.</summary>
    public int GetChildren(in TileKey key, Span<TileKey> destination)
    {
        if (destination.Length < 8)
        {
            throw new ArgumentException("Destination needs room for 8 children.", nameof(destination));
        }

        (_, int count) = NodeRange(key);
        if (count == 0 || key.Level >= MaxLevel)
        {
            return 0;
        }

        int n = 0;
        int branch = 1 << Dimensions;
        for (int c = 0; c < branch; c++)
        {
            int dx = (c >> (Dimensions - 1)) & 1;
            int dy = (c >> (Dimensions - 2)) & 1;
            int dz = Dimensions == 3 ? c & 1 : 0;
            TileKey child = key.Child(dx, dy, dz);
            (_, int childCount) = NodeRange(child);
            if (childCount > 0)
            {
                destination[n++] = child;
            }
        }

        return n;
    }

    private static TileBounds ComputeRootBounds(ReadOnlySpan<float> positions, int count, int dimensions)
    {
        var lo = new double[] { double.MaxValue, double.MaxValue, double.MaxValue };
        var hi = new double[] { double.MinValue, double.MinValue, double.MinValue };
        for (int i = 0; i < count; i++)
        {
            for (int a = 0; a < dimensions; a++)
            {
                float v = positions[(i * dimensions) + a];
                if (!float.IsFinite(v))
                {
                    throw new ArgumentException($"Position {i} is not finite.", nameof(positions));
                }

                lo[a] = Math.Min(lo[a], v);
                hi[a] = Math.Max(hi[a], v);
            }
        }

        var center = new double[3];
        double maxHalf = 0.0;
        double maxAbs = 0.0;
        if (count == 0)
        {
            maxHalf = 1.0;
        }
        else
        {
            for (int a = 0; a < dimensions; a++)
            {
                center[a] = (lo[a] + hi[a]) * 0.5;
                maxHalf = Math.Max(maxHalf, (hi[a] - lo[a]) * 0.5);
                maxAbs = Math.Max(maxAbs, Math.Max(Math.Abs(lo[a]), Math.Abs(hi[a])));
            }
        }

        // A tiny epsilon only when every point is equal, so the root always has extent.
        double half = maxHalf > 0.0 ? maxHalf * 1.0001 : Math.Max(1e-3, maxAbs * 1e-4);
        float cx = (float)center[0];
        float cy = (float)center[1];
        float cz = dimensions == 3 ? (float)center[2] : 0f;
        float h = (float)half;
        return dimensions == 3
            ? new TileBounds(cx - h, cy - h, cz - h, cx + h, cy + h, cz + h)
            : new TileBounds(cx - h, cy - h, 0f, cx + h, cy + h, 0f);
    }

    private static int LowerBound<T>(ReadOnlySpan<T> values, T value) where T : struct, IComparable<T>
    {
        int lo = 0;
        int hi = values.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (values[mid].CompareTo(value) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private ulong Prefix(in TileKey key, out int shift)
    {
        if ((uint)key.Level > (uint)MaxLevel)
        {
            throw new ArgumentOutOfRangeException(nameof(key), key.Level, "Level is outside [0, MaxLevel].");
        }

        long limit = 1L << key.Level;
        if (key.X < 0 || key.X >= limit || key.Y < 0 || key.Y >= limit)
        {
            throw new ArgumentOutOfRangeException(nameof(key), key, "Tile coordinates are outside the level.");
        }

        bool zOutside = Dimensions == 2 ? key.Z != 0 : (key.Z < 0 || key.Z >= limit);
        if (zOutside)
        {
            throw new ArgumentOutOfRangeException(nameof(key), key, "Tile Z is outside the level.");
        }

        shift = Dimensions * (MaxLevel - key.Level);
        return SpatialOrder.Interleave((ulong)key.X, (ulong)key.Y, (ulong)key.Z, key.Level, Dimensions);
    }

    private TileBounds BoundsOf(in TileKey key)
    {
        double scale = 1.0 / (double)(1L << key.Level);
        double w = (RootBounds.MaxX - RootBounds.MinX) * scale;
        double h = (RootBounds.MaxY - RootBounds.MinY) * scale;
        double d = Dimensions == 3 ? (RootBounds.MaxZ - RootBounds.MinZ) * scale : 0.0;
        float x0 = (float)(RootBounds.MinX + (key.X * w));
        float y0 = (float)(RootBounds.MinY + (key.Y * h));
        float z0 = Dimensions == 3 ? (float)(RootBounds.MinZ + (key.Z * d)) : 0f;
        return new TileBounds(x0, y0, z0, (float)(RootBounds.MinX + ((key.X + 1) * w)), (float)(RootBounds.MinY + ((key.Y + 1) * h)), Dimensions == 3 ? (float)(RootBounds.MinZ + ((key.Z + 1) * d)) : 0f);
    }
}
