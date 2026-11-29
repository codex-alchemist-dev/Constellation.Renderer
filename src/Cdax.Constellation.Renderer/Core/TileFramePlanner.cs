using System.Buffers;
using System.Numerics;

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
public sealed record TileFrameOptions(
    float MinEdgePixels = 1.5f,
    float EdgeFadeStartPixels = 24f,
    float MinEdgeAlpha = 0.15f,
    int ExamineFactor = 4,
    int MaxDegreeOfParallelism = 0)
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
        var nodeCaps = new int[n];
        var drawEdgeCaps = new int[n];
        long totalNodes = 0;
        long totalEdges = 0;
        int nodeTiles = 0;
        for (int i = 0; i < n; i++)
        {
            TileDraw d = draws[i];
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
        var unitCaps = new SortedDictionary<ulong, (TileKey Key, long Cap)>();
        for (int i = 0; i < n; i++)
        {
            if (draws[i].Mode == TileDrawMode.Splat || drawEdgeCaps[i] == 0)
            {
                continue;
            }

            TileKey unit = tree.EdgeUnit(draws[i].Key);
            ulong first = tree.CellInterval(unit).First;
            unitCaps.TryGetValue(first, out (TileKey Key, long Cap) have);
            unitCaps[first] = (unit, have.Cap + (long)(drawEdgeCaps[i] * unitScale));
        }

        int units = unitCaps.Count;
        var unitKey = new TileKey[units];
        var unitFirst = new ulong[units];
        var unitEnd = new ulong[units];
        int slotOf = 0;
        foreach ((ulong first, (TileKey key, long _)) in unitCaps)
        {
            unitKey[slotOf] = key;
            unitFirst[slotOf] = first;
            unitEnd[slotOf] = tree.CellInterval(key).End;
            slotOf++;
        }

        // Coarse items: for every level above the grid, the entries in the cells that overlap the selected units.
        int gridLevel = tree.GridLevel;
        var filters = new CrossingFilter[gridLevel + 1];
        filters[gridLevel] = new CrossingFilter(tree, gridLevel, unitFirst, unitEnd);
        var coarse = new List<(int Level, int Start, int Count)>();
        if (spanning > 0 && units > 0)
        {
            for (int level = 0; level < gridLevel; level++)
            {
                int shift = tree.Dimensions * (gridLevel - level);
                var firsts = new List<ulong>();
                var ends = new List<ulong>();
                for (int k = 0; k < units; k++)
                {
                    ulong lo = unitFirst[k] >> shift;
                    ulong hi = ((unitEnd[k] - 1UL) >> shift) + 1UL;
                    if (ends.Count > 0 && lo <= ends[^1])
                    {
                        ends[^1] = Math.Max(ends[^1], hi);
                    }
                    else
                    {
                        firsts.Add(lo);
                        ends.Add(hi);
                    }
                }

                filters[level] = new CrossingFilter(tree, level, [.. firsts], [.. ends]);
                for (int k = 0; k < firsts.Count; k++)
                {
                    (int start, int count) = tree.EntryRange(level, firsts[k], ends[k]);
                    if (count > 0)
                    {
                        coarse.Add((level, start, count));
                    }
                }
            }
        }

        int items = units + coarse.Count;
        var edgeCaps = new int[items];
        var edgeStart = new int[items];
        int edgeOffset = 0;
        int u = 0;
        foreach ((ulong _, (TileKey _, long cap)) in unitCaps)
        {
            edgeCaps[u] = (int)Math.Min(cap, int.MaxValue / EdgeInstanceBuffer.FloatsPerInstance / 2);
            edgeStart[u] = edgeOffset;
            edgeOffset += edgeCaps[u];
            u++;
        }
        long coarseEntries = 0;
        foreach ((int _, int _, int count) in coarse)
        {
            coarseEntries += count;
        }

        for (int k = 0; k < coarse.Count; k++)
        {
            int slot = units + k;
            edgeCaps[slot] = coarseEntries == 0 ? 0 : (int)Math.Min(coarse[k].Count, Math.Max(1L, spanBudget * coarse[k].Count / coarseEntries));
            edgeStart[slot] = edgeOffset;
            edgeOffset += edgeCaps[slot];
        }

        var nodeStart = new int[n];
        int nodeOffset = 0;
        for (int i = 0; i < n; i++)
        {
            nodeStart[i] = nodeOffset;
            nodeOffset += nodeCaps[i];
        }

        float[] points = Points.Resize(nodeOffset);
        float[] edges = Edges.Resize(edgeOffset);
        var nodeWritten = new int[n];
        var edgeWritten = new int[items];
        var examined = new int[items];
        var offscreen = new int[items];
        var tooShort = new int[items];
        var decimated = new int[items];
        CrossingFilter filter = filters[gridLevel];

        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaxDegreeOfParallelism == 0 ? Environment.ProcessorCount : options.MaxDegreeOfParallelism,
        };
        PointLinePlanOptions lineOptions = options.AsLineOptions();
        ClipTransform clip = view.Transform;
        int dims = tree.Dimensions;
        ReadOnlyMemory<float> positionsMemory = tree.Positions;
        ReadOnlyMemory<int> pairsMemory = tree.Scene.EdgePairs;

        void DoTile(int i)
        {
            TileDraw d = draws[i];
            if (d.Mode == TileDrawMode.Splat)
            {
                return;
            }

            (int nodeFirst, int nodeCount) = tree.NodeRange(d.Key);
            nodeWritten[i] = PackPoints(positionsMemory.Span, dims, palette, clip, nodeFirst, nodeCount, nodeCaps[i], points, nodeStart[i] * PointInstanceBuffer.FloatsPerInstance);
        }

        void DoUnit(int i)
        {
            ReadOnlySpan<float> positions = positionsMemory.Span;
            ReadOnlySpan<int> pairs = pairsMemory.Span;
            int cap = edgeCaps[i];
            if (cap == 0)
            {
                return;
            }

            int at = edgeStart[i] * EdgeInstanceBuffer.FloatsPerInstance;
            if (i >= units)
            {
                (int level, int cStart, int cCount) = coarse[i - units];
                (edgeWritten[i], examined[i], offscreen[i], tooShort[i], decimated[i]) = PackEdges(
                    positions, pairs, dims, clip, view, lineOptions, options.ExamineFactor, cStart, cCount, cap, edges, at, tree.EntryEdges, tree.EntryKeys, tree.EntryPrimary, filters[level]);
                return;
            }

            (int edgeFirst, int edgeCount) = tree.EdgeRange(unitKey[i]);
            (int crossFirst, int crossCount) = tree.CrossingRange(unitFirst[i], unitEnd[i]);
            long both = (long)edgeCount + crossCount;
            if (both == 0)
            {
                return;
            }

            int intraCap = edgeCount == 0 ? 0 : crossCount == 0 ? cap : Math.Clamp((int)((long)cap * edgeCount / both), 1, cap);
            int crossCap = cap - intraCap;
            var (w1, e1, o1, t1, d1) = intraCap > 0
                ? PackEdges(positions, pairs, dims, clip, view, lineOptions, options.ExamineFactor, edgeFirst, edgeCount, intraCap, edges, at, default, default, default, null)
                : default;
            var (w2, e2, o2, t2, d2) = crossCap > 0 && crossCount > 0
                ? PackEdges(positions, pairs, dims, clip, view, lineOptions, options.ExamineFactor, crossFirst, crossCount, crossCap, edges, at + (w1 * EdgeInstanceBuffer.FloatsPerInstance), tree.EntryEdges, tree.EntryKeys, tree.EntryPrimary, filter)
                : default;
            edgeWritten[i] = w1 + w2;
            examined[i] = e1 + e2;
            offscreen[i] = o1 + o2;
            tooShort[i] = t1 + t2;
            decimated[i] = d1 + d2;
        }

        if (n <= 1 || parallel.MaxDegreeOfParallelism == 1)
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
            Parallel.For(0, n, parallel, DoTile);
            Parallel.For(0, items, parallel, DoUnit);
        }

        // Close the gaps between regions. Regions only move down, which Array.Copy handles.
        int pointTotal = 0;
        int edgeTotal = 0;
        var stats = new int[4];
        for (int i = 0; i < n; i++)
        {
            int floatsP = PointInstanceBuffer.FloatsPerInstance;
            Array.Copy(points, nodeStart[i] * floatsP, points, pointTotal * floatsP, nodeWritten[i] * floatsP);
            pointTotal += nodeWritten[i];
        }

        for (int i = 0; i < items; i++)
        {
            int floatsE = EdgeInstanceBuffer.FloatsPerInstance;
            Array.Copy(edges, edgeStart[i] * floatsE, edges, edgeTotal * floatsE, edgeWritten[i] * floatsE);
            edgeTotal += edgeWritten[i];
            stats[0] += examined[i];
            stats[1] += offscreen[i];
            stats[2] += tooShort[i];
            stats[3] += decimated[i];
        }

        Points.SetCount(pointTotal);
        Edges.SetCount(edgeTotal);
        return new TileFrameStats(nodeTiles, _splats.Count, pointTotal, stats[0], stats[1], stats[2], stats[3], edgeTotal);
    }

    private static int PackPoints(
        ReadOnlySpan<float> positions,
        int dims,
        NodeStylePalette? palette,
        ClipTransform clip,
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
        try
        {
            int examined = 0;
            int offscreen = 0;
            int tooShort = 0;
            int kept = 0;
            for (int entry = firstEdge; entry < end; entry += step)
            {
                int edge = ids.IsEmpty ? entry : ids[entry];
                if (filter is not null && primary[entry] == 0 && !filter.Accept(edge, cells[entry]))
                {
                    continue;
                }

                examined++;
                int a = pairs[edge * 2] * dims;
                int b = pairs[(edge * 2) + 1] * dims;
                clip.Clip(positions[a], positions[a + 1], dims == 3 ? positions[a + 2] : 0f, out float ax, out float ay, out float az, out float aw);
                clip.Clip(positions[b], positions[b + 1], dims == 3 ? positions[b + 2] : 0f, out float bx, out float by, out float bz, out float bw);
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
        }
    }

    /// <summary>
    /// Decides which cell of a crossing edge draws it. An edge is listed once per cell of its block; it is drawn from the
    /// lowest-coded block cell that lies in a selected unit, so it appears once however many of its cells are on screen.
    /// </summary>
    private sealed class CrossingFilter(PointTileTree tree, int level, ulong[] selectedFirst, ulong[] selectedEnd)
    {
        public bool Accept(int edge, ulong key)
        {
            ulong cell = PointTileTree.CellOfKey(key);
            Span<ulong> block = stackalloc ulong[8];
            int n = tree.BlockCells(edge, level, block);
            if (n == 1)
            {
                return true;
            }

            // The entry's cell is selected; it draws the edge unless a lower-coded block cell is selected too.
            for (int i = 0; i < n; i++)
            {
                if (block[i] < cell && Selected(block[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private bool Selected(ulong code)
        {
            int lo = 0;
            int hi = selectedFirst.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (selectedFirst[mid] <= code)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo > 0 && code < selectedEnd[lo - 1];
        }
    }
}
