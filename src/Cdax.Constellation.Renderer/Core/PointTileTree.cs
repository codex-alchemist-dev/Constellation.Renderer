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
    private readonly int _cellShift;
    private readonly ulong[] _entryKeys;
    private readonly int[] _entryEdges;
    private readonly byte[] _entryPrimary;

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
        int sampleSize,
        int gridLevel,
        int intraCount,
        int crossingCount,
        ulong[] crossCells,
        int[] crossEdges)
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
        GridLevel = gridLevel;
        _cellShift = dimensions * (MaxLevel - gridLevel);
        IntraEdgeCount = intraCount;
        CrossingEdgeCount = crossingCount;
        _entryKeys = crossCells;
        _entryEdges = crossEdges;
        _entryPrimary = BuildPrimary(crossCells, crossEdges, edgePairs, codes, dimensions);
        _edgeLow = new int[intraCount];
        for (int e = 0; e < _edgeLow.Length; e++)
        {
            _edgeLow[e] = edgePairs[2 * e];
        }
    }

    /// <summary>The remapped scene: node i is the i-th node in Morton order, and edges are (low, high) with low &lt;= high, sorted.</summary>
    public RenderScene Scene { get; }

    public int Dimensions { get; }

    /// <summary>
    /// Level of the edge grid. Every tile maps to cells of this level for edge purposes: a tile finer than the grid uses its
    /// ancestor cell, a coarser tile uses all the cells it holds.
    /// </summary>
    public int GridLevel { get; }

    /// <summary>Edges whose two endpoints lie in one grid cell. They come first in <see cref="Scene"/>, sorted by low endpoint.</summary>
    public int IntraEdgeCount { get; }

    /// <summary>Edges that join adjacent grid cells. Each is listed once per cell of its bounding block, so any cell it touches finds it.</summary>
    public int CrossingEdgeCount { get; }

    /// <summary>
    /// Edges that skip over at least one whole cell. Each is filed at the finest coarser level where its endpoints share or
    /// neighbour a cell, so a frame reaches it through the coarse cells that overlap the view, never by scanning them all.
    /// </summary>
    public int SpanningEdgeCount => Scene.EdgeCount - IntraEdgeCount - CrossingEdgeCount;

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

        int gridLevel = Math.Clamp(
            (int)Math.Round(Math.Log2(Math.Max(1.0, (double)count / leafCapacity)) / dimensions),
            0,
            Math.Min(12, dimensions == 3 ? SpatialOrder.Bits3D : SpatialOrder.Bits2D));
        int maxLevel = dimensions == 3 ? SpatialOrder.Bits3D : SpatialOrder.Bits2D;
        int cellShift = dimensions * (maxLevel - gridLevel);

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
            ulong cls = EdgeClass(codes[low] >> cellShift, codes[high] >> cellShift, gridLevel, dimensions);
            keys[e] = (cls << 62) | ((ulong)(uint)low << 31) | (uint)high;
            items[e] = e;
        }

        SpatialOrder.SortWithIndexTies(keys, items);
        var edgePairs = new int[2 * edgeCount];
        int intraCount = 0;
        int crossingCount = 0;
        for (int e = 0; e < edgeCount; e++)
        {
            edgePairs[2 * e] = (int)((keys[e] >> 31) & 0x7FFFFFFFUL);
            edgePairs[(2 * e) + 1] = (int)(keys[e] & 0x7FFFFFFFUL);
            switch (keys[e] >> 62)
            {
                case 0:
                    intraCount++;
                    break;
                case 1:
                    crossingCount++;
                    break;
            }
        }

        // Every non-intra edge is filed at the finest level (at most the grid level) where its endpoints share or neighbour a
        // cell, once per cell of the bounding block of those two cells. Keys are (level, cell), sorted.
        var blockCells = new ulong[8];
        var entryKeys = new List<ulong>((crossingCount + (edgeCount - intraCount - crossingCount)) * 2);
        var entryEdges = new List<int>(entryKeys.Capacity);
        for (int e = intraCount; e < edgeCount; e++)
        {
            ulong codeA = codes[edgePairs[2 * e]];
            ulong codeB = codes[edgePairs[(2 * e) + 1]];
            int level = gridLevel;
            while (level > 0 && EdgeClass(codeA >> (dimensions * (maxLevel - level)), codeB >> (dimensions * (maxLevel - level)), level, dimensions) == 2)
            {
                level--;
            }

            int shift = dimensions * (maxLevel - level);
            int n = BlockCellsOf(codeA >> shift, codeB >> shift, level, dimensions, blockCells);
            for (int i = 0; i < n; i++)
            {
                entryKeys.Add(EntryKey(level, blockCells[i]));
                entryEdges.Add(e);
            }
        }

        ulong[] crossCells = [.. entryKeys];
        int[] crossEdges = [.. entryEdges];
        SpatialOrder.SortWithIndexTies(crossCells, crossEdges);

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
            sampleSize,
            gridLevel,
            intraCount,
            crossingCount,
            crossCells,
            crossEdges);
    }

    /// <summary>0 when both cells are the same, 1 when they differ by at most one on every axis, 2 otherwise.</summary>
    private static ulong EdgeClass(ulong cellA, ulong cellB, int gridLevel, int dimensions)
    {
        if (cellA == cellB)
        {
            return 0;
        }

        SpatialOrder.Deinterleave(cellA, gridLevel, dimensions, out ulong ax, out ulong ay, out ulong az);
        SpatialOrder.Deinterleave(cellB, gridLevel, dimensions, out ulong bx, out ulong by, out ulong bz);
        bool adjacent = Diff(ax, bx) <= 1 && Diff(ay, by) <= 1 && (dimensions == 2 || Diff(az, bz) <= 1);
        return adjacent ? 1UL : 2UL;
    }

    private static ulong Diff(ulong a, ulong b) => a > b ? a - b : b - a;

    /// <summary>Writes the cell codes of the bounding block of two adjacent cells (at most 2^dimensions) and returns how many.</summary>
    private static int BlockCellsOf(ulong cellA, ulong cellB, int gridLevel, int dimensions, Span<ulong> destination)
    {
        SpatialOrder.Deinterleave(cellA, gridLevel, dimensions, out ulong ax, out ulong ay, out ulong az);
        SpatialOrder.Deinterleave(cellB, gridLevel, dimensions, out ulong bx, out ulong by, out ulong bz);
        ulong x0 = Math.Min(ax, bx);
        ulong y0 = Math.Min(ay, by);
        ulong z0 = Math.Min(az, bz);
        int wx = (int)Diff(ax, bx);
        int wy = (int)Diff(ay, by);
        int wz = dimensions == 3 ? (int)Diff(az, bz) : 0;
        int n = 0;
        for (int dz = 0; dz <= wz; dz++)
        {
            for (int dy = 0; dy <= wy; dy++)
            {
                for (int dx = 0; dx <= wx; dx++)
                {
                    destination[n++] = SpatialOrder.Interleave(x0 + (ulong)dx, y0 + (ulong)dy, z0 + (ulong)dz, gridLevel, dimensions);
                }
            }
        }

        return n;
    }

    /// <summary>The grid-level key a tile maps to for edge purposes: the tile itself when it is at or above the grid, else its ancestor cell.</summary>
    public TileKey EdgeUnit(in TileKey key)
    {
        if (key.Level <= GridLevel)
        {
            return key;
        }

        int up = key.Level - GridLevel;
        return new TileKey(GridLevel, key.X >> up, key.Y >> up, key.Z >> up);
    }

    /// <summary>The half-open interval of grid-cell codes a unit (see <see cref="EdgeUnit"/>) covers.</summary>
    public (ulong First, ulong End) CellInterval(in TileKey unit)
    {
        ulong prefix = SpatialOrder.Interleave((ulong)unit.X, (ulong)unit.Y, (ulong)unit.Z, unit.Level, Dimensions);
        int shift = Dimensions * (GridLevel - unit.Level);
        return (prefix << shift, (prefix + 1UL) << shift);
    }

    private const int _levelShift = 56;

    /// <summary>
    /// One byte per entry. Bit 0, 1 and 2 are set for the x, y and z axis along which the edge's block of cells extends
    /// below the entry's cell. Zero means the entry's cell is the lowest-coded cell of the block (the block's corner), so
    /// the entry always draws the edge. Otherwise the lower cells of the block are the entry's cell with any non-empty
    /// subset of those axes stepped down by one, which needs no read of the edge's endpoints.
    /// </summary>
    public ReadOnlySpan<byte> EntryPrimary => _entryPrimary;

    private static byte[] BuildPrimary(ulong[] keys, int[] edges, int[] edgePairs, ulong[] codes, int dimensions)
    {
        int maxLevel = dimensions == 3 ? SpatialOrder.Bits3D : SpatialOrder.Bits2D;
        var primary = new byte[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            int level = (int)(keys[i] >> _levelShift);
            int shift = dimensions * (maxLevel - level);
            int e = edges[i];
            SpatialOrder.Deinterleave(codes[edgePairs[2 * e]] >> shift, level, dimensions, out ulong ax, out ulong ay, out ulong az);
            SpatialOrder.Deinterleave(codes[edgePairs[(2 * e) + 1]] >> shift, level, dimensions, out ulong bx, out ulong by, out ulong bz);
            ulong cell = keys[i] & ((1UL << _levelShift) - 1UL);
            SpatialOrder.Deinterleave(cell, level, dimensions, out ulong cx, out ulong cy, out ulong cz);
            int mask = 0;
            mask |= cx > Math.Min(ax, bx) ? 1 : 0;
            mask |= cy > Math.Min(ay, by) ? 2 : 0;
            mask |= dimensions == 3 && cz > Math.Min(az, bz) ? 4 : 0;
            primary[i] = (byte)mask;
        }

        return primary;
    }

    private static ulong EntryKey(int level, ulong cell) => ((ulong)level << _levelShift) | cell;

    /// <summary>The cell part of an entry key (see <see cref="EntryKeys"/>).</summary>
    public static ulong CellOfKey(ulong key) => key & ((1UL << _levelShift) - 1UL);

    /// <summary>The level part of an entry key.</summary>
    public static int LevelOfKey(ulong key) => (int)(key >> _levelShift);

    /// <summary>
    /// Entries filed at <paramref name="level"/> whose cell code lies in [first, end), as (first entry, count). Level
    /// <see cref="GridLevel"/> holds crossing edges; coarser levels hold the spanning edges.
    /// </summary>
    public (int Start, int Count) EntryRange(int level, ulong first, ulong end)
    {
        int start = LowerBound<ulong>(_entryKeys, EntryKey(level, first));
        int stop = LowerBound<ulong>(_entryKeys, EntryKey(level, end));
        return (start, stop - start);
    }

    /// <summary>Crossing-edge entries (filed at the grid level) whose cell lies in [first, end).</summary>
    public (int Start, int Count) CrossingRange(ulong first, ulong end) => EntryRange(GridLevel, first, end);

    /// <summary>Edge index of every entry, in entry order.</summary>
    public ReadOnlySpan<int> EntryEdges => _entryEdges;

    /// <summary>Key (level and cell) of every entry, sorted.</summary>
    public ReadOnlySpan<ulong> EntryKeys => _entryKeys;

    /// <summary>Writes the cells, at <paramref name="level"/>, that an edge's endpoints and bounding block touch (at most 8) and returns how many.</summary>
    public int BlockCells(int edge, int level, Span<ulong> destination)
    {
        ReadOnlySpan<int> pairs = Scene.EdgePairs.Span;
        int shift = Dimensions * (MaxLevel - level);
        return BlockCellsOf(_codes[pairs[2 * edge]] >> shift, _codes[pairs[(2 * edge) + 1]] >> shift, level, Dimensions, destination);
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

    /// <summary>The intra-cell edges whose low endpoint rank lies in the tile's node range, as (first sorted edge, count). Crossing and spanning edges are found through <see cref="EntryRange"/>.</summary>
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
