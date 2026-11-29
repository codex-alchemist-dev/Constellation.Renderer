using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace Cdax.Constellation.Renderer.Core;

/// <summary>Limits and fade rules for <see cref="TileFramePlanner"/>.</summary>
/// <param name="MinEdgePixels">Edges shorter than this on screen are dropped.</param>
/// <param name="EdgeFadeStartPixels">Edges at least this long are drawn at full alpha; shorter ones fade down.</param>
/// <param name="MinEdgeAlpha">Alpha of an edge exactly <paramref name="MinEdgePixels"/> long. Must be in (0, 1].</param>
/// <param name="ExamineFactor">
/// A tile examines at most this many times its edge budget of edges, taken at an even stride, so a huge coarse tile
/// costs work in proportion to what is drawn, not to how many edges it holds.
/// </param>
/// <param name="MaxDegreeOfParallelism">Threads the plan may use. 0 means all cores, 1 means the calling thread. The result does not depend on it.</param>
/// <param name="Vectorize">Use 256-bit SIMD for the visibility tests when the CPU has it. The result does not depend on it.</param>
public sealed record TileFrameOptions(
    float MinEdgePixels = 1.5f,
    float EdgeFadeStartPixels = 24f,
    float MinEdgeAlpha = 0.15f,
    int ExamineFactor = 4,
    int MaxDegreeOfParallelism = 0,
    bool Vectorize = true)
{
    /// <summary>Checks the limits. Throws <see cref="ArgumentOutOfRangeException"/> when one is unusable.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MinEdgePixels);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxDegreeOfParallelism);
        ArgumentOutOfRangeException.ThrowIfLessThan(ExamineFactor, 1);
        if (!(EdgeFadeStartPixels >= MinEdgePixels))
        {
            throw new ArgumentOutOfRangeException(nameof(EdgeFadeStartPixels), EdgeFadeStartPixels, "Fade start must not be below the minimum length.");
        }

        if (!(MinEdgeAlpha > 0f && MinEdgeAlpha <= 1f))
        {
            throw new ArgumentOutOfRangeException(nameof(MinEdgeAlpha), MinEdgeAlpha, "Alpha must be in (0, 1].");
        }
    }

    internal PointLinePlanOptions AsLineOptions() => new(MinEdgePixels: MinEdgePixels, EdgeFadeStartPixels: EdgeFadeStartPixels, MinEdgeAlpha: MinEdgeAlpha);
}

/// <summary>What one <see cref="TileFramePlanner.Plan"/> call did.</summary>
public readonly record struct TileFrameStats(
    int NodeTiles,
    int SplatTiles,
    int PointsEmitted,
    int EdgesExamined,
    int EdgesOffscreen,
    int EdgesTooShort,
    int EdgesDecimated,
    int EdgesEmitted);

/// <summary>
/// The leaf stage of the tile pipeline. <see cref="ViewSelector"/> picks tiles, <see cref="TileDrawPlanner"/> prices
/// them against the frame budget, and this class packs the actual points and lines of the chosen tiles into two flat
/// instance buffers for the backend. Work depends on the budgets and the number of tiles, never on how many nodes or
/// edges the scene holds.
/// <para>
/// Points of a tile that is thinned are taken at an even power-of-two stride over the tile's Morton-ordered node range,
/// keyed on the global node rank. That choice is stable from frame to frame, spatially even, nested (a coarser stride
/// keeps a subset of a finer one) and costs only as much as it draws. Lines are sampled the same way before the
/// per-line cull, fade and hash decimation of <see cref="PointLinePlanner"/>.
/// </para>
/// Tiles drawn as splats produce no instances; they are listed in <see cref="SplatTiles"/> for the backend's density
/// pass. A planner owns its buffers; use one per renderer. It is not thread safe.
/// </summary>
public sealed class TileFramePlanner
{
    private readonly List<TileDraw> _splats = [];
    private readonly List<UnitCap> _unitCaps = [];
    private readonly List<CoarseItem> _coarse = [];
    private readonly List<CrossingFilter> _filterPool = [];
    private readonly Action<int> _doTile;
    private readonly Action<int> _doUnit;
    private int[] _nodeCaps = [];
    private int[] _drawEdgeCaps = [];
    private int[] _nodeStart = [];
    private int[] _nodeWritten = [];
    private int[] _edgeCaps = [];
    private int[] _edgeStart = [];
    private int[] _edgeWritten = [];
    private int[] _examined = [];
    private int[] _offscreen = [];
    private int[] _tooShort = [];
    private int[] _decimated = [];
    private TileKey[] _unitKey = [];
    private ulong[] _unitFirst = [];
    private ulong[] _unitEnd = [];

    // Per-frame inputs read by the parallel passes. Kept in fields so the passes need no closures.
    private PointTileTree _tree = null!;
    private IReadOnlyList<TileDraw> _draws = null!;
    private NodeStylePalette? _palette;
    private ProjectionView _view = null!;
    private PointLinePlanOptions _lineOptions = null!;
    private ClipTransform _clip;
    private int _examineFactor;
    private bool _simd;
    private int _units;
    private int _dims;
    private float[] _pointOutput = [];
    private float[] _edgeOutput = [];
    private CrossingFilter?[] _filters = [];

    /// <summary>Creates a planner with empty buffers. They grow to the largest frame seen and are then reused.</summary>
    public TileFramePlanner()
    {
        _doTile = DoTile;
        _doUnit = DoUnit;
    }

    /// <summary>Points chosen by the last <see cref="Plan"/>. Style index is the node's palette index, or 0 with no palette.</summary>
    public PointInstanceBuffer Points { get; } = new();

    /// <summary>Lines chosen by the last <see cref="Plan"/>.</summary>
    public EdgeInstanceBuffer Edges { get; } = new();

    /// <summary>Tiles the backend draws as density splats this frame.</summary>
    public IReadOnlyList<TileDraw> SplatTiles => _splats;

    /// <summary>
    /// Plans one frame. <paramref name="draws"/> is the output of <see cref="TileDrawPlanner"/> for the selection that
    /// was made on <paramref name="tree"/>. <paramref name="palette"/>, when given, is indexed by Morton rank (the
    /// order of <see cref="PointTileTree.OriginalIndex"/>) and must have one entry per node.
    /// </summary>
    public TileFrameStats Plan(
        PointTileTree tree,
        IReadOnlyList<TileDraw> draws,
        NodeStylePalette? palette,
        ProjectionView view,
        TileFrameOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(draws);
        ArgumentNullException.ThrowIfNull(view);
        options ??= new TileFrameOptions();
        options.Validate();
        if (palette is not null && palette.NodeCount != tree.Scene.NodeCount)
        {
            throw new ArgumentException("The palette must have one entry per node of the tree's scene.", nameof(palette));
        }

        _splats.Clear();
        int n = draws.Count;
        Grow(ref _nodeCaps, n);
        Grow(ref _drawEdgeCaps, n);
        Grow(ref _nodeStart, n);
        Grow(ref _nodeWritten, n);
        Array.Clear(_nodeWritten, 0, n);
        int[] nodeCaps = _nodeCaps;
        int[] drawEdgeCaps = _drawEdgeCaps;
        long totalNodes = 0;
        long totalEdges = 0;
        int nodeTiles = 0;
        for (int i = 0; i < n; i++)
        {
            TileDraw d = draws[i];
            nodeCaps[i] = 0;
            drawEdgeCaps[i] = 0;
            if (d.Mode == TileDrawMode.Splat)
            {
                _splats.Add(d);
                continue;
            }

            nodeTiles++;
            nodeCaps[i] = (int)Math.Min(d.NodeCount, int.MaxValue);
            drawEdgeCaps[i] = d.Edges;
            totalNodes += nodeCaps[i];
            totalEdges += drawEdgeCaps[i];
        }

        if (totalNodes > int.MaxValue / PointInstanceBuffer.FloatsPerInstance || totalEdges > int.MaxValue / EdgeInstanceBuffer.FloatsPerInstance)
        {
            throw new ArgumentException("The draw plan asks for more instances than one buffer can hold.", nameof(draws));
        }

        // Edges are drawn per grid cell, so tiles are mapped to units (a cell, or a tile coarser than the grid) and
        // merged. One eighth of the budget goes to spanning edges, which are filed in coarser cells (see PointTileTree).
        int spanning = tree.SpanningEdgeCount;
        long spanBudget = spanning == 0 ? 0 : Math.Min((long)spanning << tree.Dimensions, Math.Max(totalEdges / 32, Math.Min(256L, totalEdges)));
        double unitScale = totalEdges == 0 ? 0.0 : (double)(totalEdges - spanBudget) / totalEdges;
        _unitCaps.Clear();
        for (int i = 0; i < n; i++)
        {
            if (draws[i].Mode == TileDrawMode.Splat || drawEdgeCaps[i] == 0)
            {
                continue;
            }

            TileKey unit = tree.EdgeUnit(draws[i].Key);
            _unitCaps.Add(new UnitCap(tree.CellInterval(unit).First, unit, (long)(drawEdgeCaps[i] * unitScale)));
        }

        // Sort by first cell code, then merge tiles that map to the same unit.
        _unitCaps.Sort(UnitCap.Compare);
        int units = 0;
        for (int k = 0; k < _unitCaps.Count; k++)
        {
            if (units > 0 && _unitCaps[units - 1].First == _unitCaps[k].First)
            {
                UnitCap prev = _unitCaps[units - 1];
                _unitCaps[units - 1] = prev with { Cap = prev.Cap + _unitCaps[k].Cap };
            }
            else
            {
                _unitCaps[units++] = _unitCaps[k];
            }
        }

        Grow(ref _unitKey, units);
        Grow(ref _unitFirst, units);
        Grow(ref _unitEnd, units);
        for (int k = 0; k < units; k++)
        {
            UnitCap c = _unitCaps[k];
            _unitKey[k] = c.Key;
            _unitFirst[k] = c.First;
            _unitEnd[k] = tree.CellInterval(c.Key).End;
        }

        // Coarse items: for every level above the grid, the entries in the cells that overlap the selected units.
        int gridLevel = tree.GridLevel;
        if (_filters.Length < gridLevel + 1)
        {
            _filters = new CrossingFilter?[gridLevel + 1];
        }

        int filterCount = 0;
        CrossingFilter NextFilter(int level)
        {
            if (filterCount == _filterPool.Count)
            {
                _filterPool.Add(new CrossingFilter());
            }

            CrossingFilter f = _filterPool[filterCount++];
            f.Reset(tree, level);
            return f;
        }

        CrossingFilter gridFilter = NextFilter(gridLevel);
        gridFilter.Selected(_unitFirst, _unitEnd, units);
        _filters[gridLevel] = gridFilter;
        _coarse.Clear();
        if (spanning > 0 && units > 0)
        {
            for (int level = 0; level < gridLevel; level++)
            {
                int shift = tree.Dimensions * (gridLevel - level);
                CrossingFilter f = NextFilter(level);
                f.Clear();
                for (int k = 0; k < units; k++)
                {
                    ulong lo = _unitFirst[k] >> shift;
                    ulong hi = ((_unitEnd[k] - 1UL) >> shift) + 1UL;
                    f.Merge(lo, hi);
                }

                _filters[level] = f;
                for (int k = 0; k < f.Count; k++)
                {
                    (int start, int count) = tree.EntryRange(level, f.First[k], f.End[k]);
                    if (count > 0)
                    {
                        _coarse.Add(new CoarseItem(level, start, count));
                    }
                }
            }
        }

        int items = units + _coarse.Count;
        Grow(ref _edgeCaps, items);
        Grow(ref _edgeStart, items);
        Grow(ref _edgeWritten, items);
        Grow(ref _examined, items);
        Grow(ref _offscreen, items);
        Grow(ref _tooShort, items);
        Grow(ref _decimated, items);
        Array.Clear(_edgeWritten, 0, items);
        Array.Clear(_examined, 0, items);
        Array.Clear(_offscreen, 0, items);
        Array.Clear(_tooShort, 0, items);
        Array.Clear(_decimated, 0, items);
        int edgeOffset = 0;
        for (int u = 0; u < units; u++)
        {
            _edgeCaps[u] = (int)Math.Min(_unitCaps[u].Cap, int.MaxValue / EdgeInstanceBuffer.FloatsPerInstance / 2);
            _edgeStart[u] = edgeOffset;
            edgeOffset += _edgeCaps[u];
        }

        long coarseEntries = 0;
        for (int k = 0; k < _coarse.Count; k++)
        {
            coarseEntries += _coarse[k].Count;
        }

        for (int k = 0; k < _coarse.Count; k++)
        {
            int slot = units + k;
            int count = _coarse[k].Count;
            _edgeCaps[slot] = coarseEntries == 0 ? 0 : (int)Math.Min(count, Math.Max(1L, spanBudget * count / coarseEntries));
            _edgeStart[slot] = edgeOffset;
            edgeOffset += _edgeCaps[slot];
        }

        int nodeOffset = 0;
        for (int i = 0; i < n; i++)
        {
            _nodeStart[i] = nodeOffset;
            nodeOffset += nodeCaps[i];
        }

        _pointOutput = Points.Resize(nodeOffset);
        _edgeOutput = Edges.Resize(edgeOffset);
        _tree = tree;
        _draws = draws;
        _palette = palette;
        _view = view;
        if (_lineOptions is null
            || _lineOptions.MinEdgePixels != options.MinEdgePixels
            || _lineOptions.EdgeFadeStartPixels != options.EdgeFadeStartPixels
            || _lineOptions.MinEdgeAlpha != options.MinEdgeAlpha)
        {
            _lineOptions = options.AsLineOptions();
        }

        _clip = view.Transform;
        _examineFactor = options.ExamineFactor;
        _simd = options.Vectorize && Vector256.IsHardwareAccelerated;
        _units = units;
        _dims = tree.Dimensions;

        int degree = options.MaxDegreeOfParallelism == 0 ? Environment.ProcessorCount : options.MaxDegreeOfParallelism;
        if (n <= 1 || degree == 1)
        {
            for (int i = 0; i < n; i++)
            {
                DoTile(i);
            }

            for (int i = 0; i < items; i++)
            {
                DoUnit(i);
            }
        }
        else
        {
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = degree };
            Parallel.For(0, n, parallel, _doTile);
            Parallel.For(0, items, parallel, _doUnit);
        }

        // Close the gaps between regions. Regions only move down, which Array.Copy handles.
        int pointTotal = 0;
        int edgeTotal = 0;
        int examinedTotal = 0;
        int offscreenTotal = 0;
        int tooShortTotal = 0;
        int decimatedTotal = 0;
        float[] points = _pointOutput;
        float[] edges = _edgeOutput;
        for (int i = 0; i < n; i++)
        {
            int floatsP = PointInstanceBuffer.FloatsPerInstance;
            Array.Copy(points, _nodeStart[i] * floatsP, points, pointTotal * floatsP, _nodeWritten[i] * floatsP);
            pointTotal += _nodeWritten[i];
        }

        for (int i = 0; i < items; i++)
        {
            int floatsE = EdgeInstanceBuffer.FloatsPerInstance;
            Array.Copy(edges, _edgeStart[i] * floatsE, edges, edgeTotal * floatsE, _edgeWritten[i] * floatsE);
            edgeTotal += _edgeWritten[i];
            examinedTotal += _examined[i];
            offscreenTotal += _offscreen[i];
            tooShortTotal += _tooShort[i];
            decimatedTotal += _decimated[i];
        }

        Points.SetCount(pointTotal);
        Edges.SetCount(edgeTotal);

        // Drop references so a planner left idle does not pin the scene.
        _tree = null!;
        _draws = null!;
        _palette = null;
        _view = null!;
        return new TileFrameStats(nodeTiles, _splats.Count, pointTotal, examinedTotal, offscreenTotal, tooShortTotal, decimatedTotal, edgeTotal);
    }

    private static void Grow<T>(ref T[] array, int length)
    {
        if (array.Length < length)
        {
            array = new T[Math.Max(length, array.Length * 2)];
        }
    }

    private void DoTile(int i)
    {
        TileDraw d = _draws[i];
        if (d.Mode == TileDrawMode.Splat)
        {
            return;
        }

        (int nodeFirst, int nodeCount) = _tree.NodeRange(d.Key);
        _nodeWritten[i] = PackPoints(_tree.Positions.Span, _dims, _palette, _clip, _simd, nodeFirst, nodeCount, _nodeCaps[i], _pointOutput, _nodeStart[i] * PointInstanceBuffer.FloatsPerInstance);
    }

    private void DoUnit(int i)
    {
        PointTileTree tree = _tree;
        ReadOnlySpan<float> positions = tree.Positions.Span;
        ReadOnlySpan<int> pairs = tree.Scene.EdgePairs.Span;
        int cap = _edgeCaps[i];
        if (cap == 0)
        {
            return;
        }

        int at = _edgeStart[i] * EdgeInstanceBuffer.FloatsPerInstance;
        if (i >= _units)
        {
            CoarseItem item = _coarse[i - _units];
            (_edgeWritten[i], _examined[i], _offscreen[i], _tooShort[i], _decimated[i]) = PackEdges(
                positions, pairs, _dims, _clip, _simd, _view, _lineOptions, _examineFactor, item.Start, item.Count, cap, _edgeOutput, at, tree.EntryEdges, tree.EntryKeys, tree.EntryPrimary, _filters[item.Level]);
            return;
        }

        (int edgeFirst, int edgeCount) = tree.EdgeRange(_unitKey[i]);
        (int crossFirst, int crossCount) = tree.CrossingRange(_unitFirst[i], _unitEnd[i]);
        long both = (long)edgeCount + crossCount;
        if (both == 0)
        {
            return;
        }

        int intraCap = edgeCount == 0 ? 0 : crossCount == 0 ? cap : Math.Clamp((int)((long)cap * edgeCount / both), 1, cap);
        int crossCap = cap - intraCap;
        var (w1, e1, o1, t1, d1) = intraCap > 0
            ? PackEdges(positions, pairs, _dims, _clip, _simd, _view, _lineOptions, _examineFactor, edgeFirst, edgeCount, intraCap, _edgeOutput, at, default, default, default, null)
            : default;
        var (w2, e2, o2, t2, d2) = crossCap > 0 && crossCount > 0
            ? PackEdges(positions, pairs, _dims, _clip, _simd, _view, _lineOptions, _examineFactor, crossFirst, crossCount, crossCap, _edgeOutput, at + (w1 * EdgeInstanceBuffer.FloatsPerInstance), tree.EntryEdges, tree.EntryKeys, tree.EntryPrimary, _filters[tree.GridLevel])
            : default;
        _edgeWritten[i] = w1 + w2;
        _examined[i] = e1 + e2;
        _offscreen[i] = o1 + o2;
        _tooShort[i] = t1 + t2;
        _decimated[i] = d1 + d2;
    }

    private readonly record struct UnitCap(ulong First, TileKey Key, long Cap)
    {
        public static readonly Comparison<UnitCap> Compare = static (a, b) => a.First.CompareTo(b.First);
    }

    private readonly record struct CoarseItem(int Level, int Start, int Count);

    private static int PackPoints(
        ReadOnlySpan<float> positions,
        int dims,
        NodeStylePalette? palette,
        ClipTransform clip,
        bool simd,
        int first,
        int count,
        int cap,
        float[] output,
        int at)
    {
        if (cap == 0 || count == 0)
        {
            return 0;
        }

        // Even power-of-two stride over global ranks: nested, stable, spatially even, costs only what it draws.
        int step = count <= cap ? 1 : (int)BitOperations.RoundUpToPowerOf2((uint)((count + cap - 1) / cap));
        int rank = ((first + step - 1) / step) * step;
        int end = first + count;
        int written = 0;
        if (simd)
        {
            Span<float> xs = stackalloc float[8];
            Span<float> ys = stackalloc float[8];
            Span<float> zs = stackalloc float[8];
            while (written < cap && rank + (7L * step) < end)
            {
                for (int lane = 0; lane < 8; lane++)
                {
                    int q = (rank + (lane * step)) * dims;
                    xs[lane] = positions[q];
                    ys[lane] = positions[q + 1];
                    zs[lane] = dims == 3 ? positions[q + 2] : 0f;
                }

                clip.Clip8(Vector256.Create<float>(xs), Vector256.Create<float>(ys), Vector256.Create<float>(zs), out Vector256<float> cx8, out Vector256<float> cy8, out Vector256<float> cz8, out Vector256<float> cw8);
                uint inside = ClipTransform.InsideMask8(cx8, cy8, cz8, cw8);
                for (int lane = 0; lane < 8 && written < cap; lane++)
                {
                    if ((inside & (1u << lane)) == 0)
                    {
                        continue;
                    }

                    output[at] = xs[lane];
                    output[at + 1] = ys[lane];
                    output[at + 2] = zs[lane];
                    output[at + 3] = palette is null ? 0f : palette.IndexOf(rank + (lane * step));
                    at += PointInstanceBuffer.FloatsPerInstance;
                    written++;
                }

                rank += 8 * step;
            }
        }

        for (; rank < end && written < cap; rank += step)
        {
            int p = rank * dims;
            float x = positions[p];
            float y = positions[p + 1];
            float z = dims == 3 ? positions[p + 2] : 0f;
            clip.Clip(x, y, z, out float cx, out float cy, out float cz, out float cw);
            if (ProjectionView.OutcodeClip(cx, cy, cz, cw) != 0)
            {
                continue;
            }

            output[at] = x;
            output[at + 1] = y;
            output[at + 2] = z;
            output[at + 3] = palette is null ? 0f : palette.IndexOf(rank);
            at += PointInstanceBuffer.FloatsPerInstance;
            written++;
        }

        return written;
    }

    private static (int Written, int Examined, int Offscreen, int TooShort, int Decimated) PackEdges(
        ReadOnlySpan<float> positions,
        ReadOnlySpan<int> pairs,
        int dims,
        ClipTransform clip,
        bool simd,
        ProjectionView view,
        PointLinePlanOptions options,
        int examineFactor,
        int first,
        int count,
        int cap,
        float[] output,
        int at,
        ReadOnlySpan<int> ids,
        ReadOnlySpan<ulong> cells,
        ReadOnlySpan<byte> primary,
        CrossingFilter? filter)
    {
        if (count == 0)
        {
            return default;
        }

        long examineCap = Math.Max(256L, (long)cap * examineFactor);
        int step = count <= examineCap ? 1 : (int)BitOperations.RoundUpToPowerOf2((uint)Math.Min(int.MaxValue / 2, (count + examineCap - 1) / examineCap));
        int firstEdge = ((first + step - 1) / step) * step;
        int end = first + count;
        int maxExamined = ((end - firstEdge + step - 1) / step) + 1;
        if (firstEdge >= end)
        {
            return default;
        }

        int[] survivors = ArrayPool<int>.Shared.Rent(maxExamined);
        float[] alphas = ArrayPool<float>.Shared.Rent(maxExamined);
        int[] candidate = ArrayPool<int>.Shared.Rent(maxExamined);
        try
        {
            int examined = 0;
            int offscreen = 0;
            int tooShort = 0;
            int kept = 0;

            // Phase one: the stride sample, minus lines that another selected cell draws.
            int candidates = 0;
            for (int entry = firstEdge; entry < end; entry += step)
            {
                int edge = ids.IsEmpty ? entry : ids[entry];
                if (filter is not null && primary[entry] != 0 && !filter.Accept(primary[entry], cells[entry]))
                {
                    continue;
                }

                candidate[candidates++] = edge;
            }

            examined = candidates;

            // Phase two: cull and fade, eight lines at a time when SIMD is on. The vector test only ever proves a line
            // is off screen; every other line takes the scalar path, so the result is the same either way.
            Span<float> buffer = stackalloc float[8 * 8];
            Span<float> gather = stackalloc float[8 * 6];
            Span<float> xa = gather[..8];
            Span<float> ya = gather[8..16];
            Span<float> za = gather[16..24];
            Span<float> xb = gather[24..32];
            Span<float> yb = gather[32..40];
            Span<float> zb = gather[40..48];
            uint flagged = 0;
            int block = -8;
            for (int i = 0; i < candidates; i++)
            {
                int edge = candidate[i];
                int lane = i - block;
                if (simd && i + 7 < candidates && lane >= 8)
                {
                    block = i;
                    lane = 0;
                    for (int l = 0; l < 8; l++)
                    {
                        int e = candidate[i + l];
                        int pa = pairs[e * 2] * dims;
                        int pb = pairs[(e * 2) + 1] * dims;
                        xa[l] = positions[pa];
                        ya[l] = positions[pa + 1];
                        za[l] = dims == 3 ? positions[pa + 2] : 0f;
                        xb[l] = positions[pb];
                        yb[l] = positions[pb + 1];
                        zb[l] = dims == 3 ? positions[pb + 2] : 0f;
                    }

                    clip.Clip8(Vector256.Create<float>(xa), Vector256.Create<float>(ya), Vector256.Create<float>(za), out Vector256<float> ax8, out Vector256<float> ay8, out Vector256<float> az8, out Vector256<float> aw8);
                    clip.Clip8(Vector256.Create<float>(xb), Vector256.Create<float>(yb), Vector256.Create<float>(zb), out Vector256<float> bx8, out Vector256<float> by8, out Vector256<float> bz8, out Vector256<float> bw8);
                    flagged = ClipTransform.OffscreenMask8(ax8, ay8, az8, aw8, bx8, by8, bz8, bw8);
                    ax8.CopyTo(buffer);
                    ay8.CopyTo(buffer[8..]);
                    az8.CopyTo(buffer[16..]);
                    aw8.CopyTo(buffer[24..]);
                    bx8.CopyTo(buffer[32..]);
                    by8.CopyTo(buffer[40..]);
                    bz8.CopyTo(buffer[48..]);
                    bw8.CopyTo(buffer[56..]);
                }

                float ax;
                float ay;
                float az;
                float aw;
                float bx;
                float by;
                float bz;
                float bw;
                if (lane >= 0 && lane < 8 && block >= 0)
                {
                    if ((flagged & (1u << lane)) != 0)
                    {
                        offscreen++;
                        continue;
                    }

                    ax = buffer[lane];
                    ay = buffer[8 + lane];
                    az = buffer[16 + lane];
                    aw = buffer[24 + lane];
                    bx = buffer[32 + lane];
                    by = buffer[40 + lane];
                    bz = buffer[48 + lane];
                    bw = buffer[56 + lane];
                }
                else
                {
                    int a = pairs[edge * 2] * dims;
                    int b = pairs[(edge * 2) + 1] * dims;
                    clip.Clip(positions[a], positions[a + 1], dims == 3 ? positions[a + 2] : 0f, out ax, out ay, out az, out aw);
                    clip.Clip(positions[b], positions[b + 1], dims == 3 ? positions[b + 2] : 0f, out bx, out by, out bz, out bw);
                }

                if ((ProjectionView.OutcodeClip(ax, ay, az, aw) & ProjectionView.OutcodeClip(bx, by, bz, bw)) != 0)
                {
                    offscreen++;
                    continue;
                }

                float length = view.SegmentPixelsClip(ax, ay, aw, bx, by, bw);
                if (length < options.MinEdgePixels)
                {
                    tooShort++;
                    continue;
                }

                survivors[kept] = edge;
                alphas[kept] = PointLinePlanner.EdgeAlpha(length, options);
                kept++;
            }

            bool keepAll = kept <= cap;
            uint threshold = keepAll ? uint.MaxValue : (uint)Math.Min(uint.MaxValue, (double)cap / kept * 0.995 * uint.MaxValue);
            int written = 0;
            for (int i = 0; i < kept && written < cap; i++)
            {
                int edge = survivors[i];
                if (!keepAll && PointLinePlanner.HashIndex(edge) >= threshold)
                {
                    continue;
                }

                int a = pairs[edge * 2] * dims;
                int b = pairs[(edge * 2) + 1] * dims;
                output[at] = positions[a];
                output[at + 1] = positions[a + 1];
                output[at + 2] = dims == 3 ? positions[a + 2] : 0f;
                output[at + 3] = positions[b];
                output[at + 4] = positions[b + 1];
                output[at + 5] = dims == 3 ? positions[b + 2] : 0f;
                output[at + 6] = alphas[i];
                at += EdgeInstanceBuffer.FloatsPerInstance;
                written++;
            }

            return (written, examined, offscreen, tooShort, kept - written);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(survivors);
            ArrayPool<float>.Shared.Return(alphas);
            ArrayPool<int>.Shared.Return(candidate);
        }
    }

    /// <summary>
    /// Decides which cell of a crossing edge draws it. An edge is listed once per cell of its block; it is drawn from the
    /// lowest-coded block cell that lies in a selected unit, so it appears once however many of its cells are on screen.
    /// </summary>
    private sealed class CrossingFilter
    {
        private PointTileTree _tree = null!;
        private int _level;

        public ulong[] First { get; private set; } = new ulong[16];

        public ulong[] End { get; private set; } = new ulong[16];

        public int Count { get; private set; }

        public void Reset(PointTileTree tree, int level)
        {
            _tree = tree;
            _level = level;
            Count = 0;
        }

        public void Clear() => Count = 0;

        /// <summary>Copies the selected cell intervals (sorted, disjoint).</summary>
        public void Selected(ulong[] first, ulong[] end, int count)
        {
            Reserve(count);
            Array.Copy(first, First, count);
            Array.Copy(end, End, count);
            Count = count;
        }

        /// <summary>Appends the interval [lo, hi), merging it into the last one when they touch or overlap.</summary>
        public void Merge(ulong lo, ulong hi)
        {
            if (Count > 0 && lo <= End[Count - 1])
            {
                End[Count - 1] = Math.Max(End[Count - 1], hi);
                return;
            }

            Reserve(Count + 1);
            First[Count] = lo;
            End[Count] = hi;
            Count++;
        }

        /// <summary>
        /// False when a lower-coded cell of the edge's block is selected too, so that cell draws the edge instead. The
        /// entry's cell is selected. <paramref name="lowerAxes"/> is the entry's stored axis mask (see
        /// <see cref="PointTileTree.EntryPrimary"/>); the lower cells are the entry's cell with a non-empty subset of
        /// those axes stepped down.
        /// </summary>
        public bool Accept(int lowerAxes, ulong key)
        {
            int dims = _tree.Dimensions;
            SpatialOrder.Deinterleave(PointTileTree.CellOfKey(key), _level, dims, out ulong x, out ulong y, out ulong z);
            for (int subset = lowerAxes; subset > 0; subset = (subset - 1) & lowerAxes)
            {
                ulong lower = SpatialOrder.Interleave(
                    (subset & 1) != 0 ? x - 1UL : x,
                    (subset & 2) != 0 ? y - 1UL : y,
                    (subset & 4) != 0 ? z - 1UL : z,
                    _level,
                    dims);
                if (IsSelected(lower))
                {
                    return false;
                }
            }

            return true;
        }

        private void Reserve(int length)
        {
            if (First.Length < length)
            {
                int size = Math.Max(length, First.Length * 2);
                { var f = First; var e = End; Array.Resize(ref f, size); Array.Resize(ref e, size); First = f; End = e; }
            }
        }

        private bool IsSelected(ulong code)
        {
            int lo = 0;
            int hi = Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (First[mid] <= code)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo > 0 && code < End[lo - 1];
        }
    }
}
