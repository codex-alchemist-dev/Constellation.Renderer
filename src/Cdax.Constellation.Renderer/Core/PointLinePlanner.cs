using System.Runtime.CompilerServices;

namespace Cdax.Constellation.Renderer.Core;

/// <summary>Limits and fade rules for <see cref="PointLinePlanner"/>.</summary>
/// <param name="MaxPoints">Most point instances emitted per frame.</param>
/// <param name="MaxEdges">Most line instances emitted per frame.</param>
/// <param name="MinEdgePixels">Edges shorter than this on screen are dropped. They would cover under a pixel.</param>
/// <param name="EdgeFadeStartPixels">Edges at least this long are drawn at full alpha; shorter ones fade down.</param>
/// <param name="MinEdgeAlpha">Alpha of an edge exactly <paramref name="MinEdgePixels"/> long. Must be in (0, 1].</param>
/// <param name="MaxDegreeOfParallelism">Threads the plan may use. 0 means all cores, 1 means run on the calling thread. The result does not depend on it.</param>
public sealed record PointLinePlanOptions(
    int MaxPoints = 4_000_000,
    int MaxEdges = 2_000_000,
    float MinEdgePixels = 1.5f,
    float EdgeFadeStartPixels = 24f,
    float MinEdgeAlpha = 0.15f,
    int MaxDegreeOfParallelism = 0)
{
    /// <summary>Checks the limits. Throws <see cref="ArgumentOutOfRangeException"/> when one is unusable.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxPoints);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxEdges);
        ArgumentOutOfRangeException.ThrowIfNegative(MinEdgePixels);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxDegreeOfParallelism);
        if (!(EdgeFadeStartPixels >= MinEdgePixels))
        {
            throw new ArgumentOutOfRangeException(nameof(EdgeFadeStartPixels), EdgeFadeStartPixels, "Fade start must not be below the minimum length.");
        }

        if (!(MinEdgeAlpha > 0f && MinEdgeAlpha <= 1f))
        {
            throw new ArgumentOutOfRangeException(nameof(MinEdgeAlpha), MinEdgeAlpha, "Alpha must be in (0, 1].");
        }
    }

    /// <summary>
    /// Takes the point and edge budgets from the live frame-budget controller, so the plan follows the GPU's
    /// measured headroom. Other fields keep this record's values.
    /// </summary>
    public PointLinePlanOptions WithBudget(FrameBudgetController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        return this with
        {
            MaxPoints = (int)Math.Min(controller.Current().MaxInstances, int.MaxValue),
            MaxEdges = controller.EdgeBudget,
        };
    }
}

/// <summary>What one <see cref="PointLinePlanner.Plan"/> call did, for the debug overlay and for benchmarks.</summary>
public readonly record struct PointLinePlanStats(
    int PointsConsidered,
    int PointsOffscreen,
    int PointsDecimated,
    int PointsEmitted,
    int EdgesConsidered,
    int EdgesOffscreen,
    int EdgesTooShort,
    int EdgesDecimated,
    int EdgesEmitted)
{
    /// <summary>Fraction of visible points that were kept, in [0, 1]. 1 when nothing was visible.</summary>
    public float PointKeepRatio
    {
        get
        {
            int visible = PointsEmitted + PointsDecimated;
            return visible == 0 ? 1f : (float)PointsEmitted / visible;
        }
    }

    /// <summary>Fraction of drawable edges that were kept, in [0, 1]. 1 when nothing was drawable.</summary>
    public float EdgeKeepRatio
    {
        get
        {
            int drawable = EdgesEmitted + EdgesDecimated;
            return drawable == 0 ? 1f : (float)EdgesEmitted / drawable;
        }
    }
}

/// <summary>
/// Turns a graph (nodes, edges, positions) and a camera into two flat instance buffers, one for points and one for
/// lines, at a bounded cost per frame. It is the hot path of the renderer, written for tens of millions of items:
/// no per-item allocation, one pass to cull and measure, one pass to emit, both spread over all cores.
/// <para>
/// A frame goes in four steps: cull against the six clip planes with outcodes; drop edges that would cover under a
/// pixel; fade short edges; then, if more survive than the budget allows, decimate by a per-item hash. The hash is a
/// property of the item's index, so the same items survive from frame to frame and the picture does not shimmer
/// while the camera moves, and an item kept at a tight budget is also kept at a looser one.
/// </para>
/// <para>
/// Work is split into fixed chunks of items and joined in chunk order, so the output is identical for any thread
/// count. A planner owns its buffers and scratch arrays. Use one per renderer; it is not thread safe.
/// </para>
/// </summary>
public sealed class PointLinePlanner
{
    /// <summary>Items per work chunk. Large enough to hide scheduling cost, small enough to balance across cores.</summary>
    internal const int ChunkSize = 1 << 15;

    private int[] _visiblePoints = [];
    private int[] _drawableEdges = [];
    private float[] _drawableAlpha = [];
    private int[] _chunkVisible = [];
    private int[] _chunkKept = [];
    private int[] _chunkStart = [];
    private int[] _chunkOffscreen = [];
    private int[] _chunkTooShort = [];

    /// <summary>Points chosen by the last <see cref="Plan"/>.</summary>
    public PointInstanceBuffer Points { get; } = new();

    /// <summary>Lines chosen by the last <see cref="Plan"/>.</summary>
    public EdgeInstanceBuffer Edges { get; } = new();

    /// <summary>Stable 32-bit hash of an item index (a murmur3 finalizer). Decimation keeps items whose hash is under a threshold.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint HashIndex(int index)
    {
        uint h = (uint)index;
        h ^= h >> 16;
        h *= 0x85EBCA6Bu;
        h ^= h >> 13;
        h *= 0xC2B2AE35u;
        h ^= h >> 16;
        return h;
    }

    /// <summary>Alpha of an edge of the given on-screen length: <paramref name="options"/> sets the ramp.</summary>
    public static float EdgeAlpha(float pixelLength, PointLinePlanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (pixelLength >= options.EdgeFadeStartPixels)
        {
            return 1f;
        }

        float span = options.EdgeFadeStartPixels - options.MinEdgePixels;
        if (span <= 0f)
        {
            return 1f;
        }

        float t = Math.Clamp((pixelLength - options.MinEdgePixels) / span, 0f, 1f);
        return options.MinEdgeAlpha + ((1f - options.MinEdgeAlpha) * t);
    }

    /// <summary>
    /// Plans one frame. <paramref name="positions"/> holds <c>NodeCount * dimensions</c> floats (2 or 3 per node);
    /// <paramref name="palette"/> supplies each node's style index. The previous frame's buffers are replaced.
    /// </summary>
    public PointLinePlanStats Plan(
        RenderScene scene,
        ReadOnlyMemory<float> positions,
        int dimensions,
        NodeStylePalette palette,
        ProjectionView view,
        PointLinePlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(view);
        options ??= new PointLinePlanOptions();
        options.Validate();
        if (dimensions is not (2 or 3))
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "Dimensions must be 2 or 3.");
        }

        int nodeCount = scene.NodeCount;
        if (palette.NodeCount != nodeCount)
        {
            throw new ArgumentException("The palette must have one entry per node of the scene.", nameof(palette));
        }

        if (positions.Length != (long)nodeCount * dimensions)
        {
            throw new ArgumentException("Positions must hold NodeCount times dimensions values.", nameof(positions));
        }

        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaxDegreeOfParallelism == 0 ? Environment.ProcessorCount : options.MaxDegreeOfParallelism,
        };

        (int visiblePoints, int offscreenPoints) = CullPoints(positions, dimensions, nodeCount, view, parallel);
        int emittedPoints = EmitPoints(positions, dimensions, palette, nodeCount, visiblePoints, options.MaxPoints, parallel);

        int edgeCount = scene.EdgeCount;
        (int drawableEdges, int offscreenEdges, int tooShort) = CullEdges(scene.EdgePairs, positions, dimensions, edgeCount, view, options, parallel);
        int emittedEdges = EmitEdges(scene.EdgePairs, positions, dimensions, edgeCount, drawableEdges, options.MaxEdges, parallel);

        return new PointLinePlanStats(
            nodeCount,
            offscreenPoints,
            visiblePoints - emittedPoints,
            emittedPoints,
            edgeCount,
            offscreenEdges,
            tooShort,
            drawableEdges - emittedEdges,
            emittedEdges);
    }

    private static int ChunksFor(int items) => (items + ChunkSize - 1) / ChunkSize;

    private static void ForChunks(int chunks, ParallelOptions parallel, Action<int> body)
    {
        if (chunks <= 1 || parallel.MaxDegreeOfParallelism == 1)
        {
            for (int c = 0; c < chunks; c++)
            {
                body(c);
            }

            return;
        }

        Parallel.For(0, chunks, parallel, body);
    }

    private void EnsureChunks(int chunks)
    {
        if (_chunkVisible.Length < chunks)
        {
            _chunkVisible = new int[chunks];
            _chunkKept = new int[chunks];
            _chunkStart = new int[chunks];
            _chunkOffscreen = new int[chunks];
            _chunkTooShort = new int[chunks];
        }
    }

    private (int Visible, int Offscreen) CullPoints(ReadOnlyMemory<float> positionsMemory, int dimensions, int nodeCount, ProjectionView view, ParallelOptions parallel)
    {
        int chunks = ChunksFor(nodeCount);
        EnsureChunks(chunks);
        if (_visiblePoints.Length < nodeCount)
        {
            _visiblePoints = new int[nodeCount];
        }

        int[] visible = _visiblePoints;
        int[] chunkVisible = _chunkVisible;
        ClipTransform t = view.Transform;
        ForChunks(chunks, parallel, c =>
        {
            ReadOnlySpan<float> positions = positionsMemory.Span;
            int start = c * ChunkSize;
            int end = Math.Min(nodeCount, start + ChunkSize);
            int k = start;
            for (int node = start; node < end; node++)
            {
                int at = node * dimensions;
                float z = dimensions == 3 ? positions[at + 2] : 0f;
                t.Clip(positions[at], positions[at + 1], z, out float cx, out float cy, out float cz, out float cw);
                if (ProjectionView.OutcodeClip(cx, cy, cz, cw) == 0)
                {
                    visible[k++] = node;
                }
            }

            chunkVisible[c] = k - start;
        });

        int total = 0;
        for (int c = 0; c < chunks; c++)
        {
            total += chunkVisible[c];
        }

        return (total, nodeCount - total);
    }

    private int EmitPoints(ReadOnlyMemory<float> positionsMemory, int dimensions, NodeStylePalette palette, int nodeCount, int visibleCount, int maxPoints, ParallelOptions parallel)
    {
        Points.Clear();
        if (Math.Min(visibleCount, maxPoints) == 0)
        {
            return 0;
        }

        int chunks = ChunksFor(nodeCount);
        int[] visible = _visiblePoints;
        int[] chunkVisible = _chunkVisible;
        int[] chunkKept = _chunkKept;
        int[] chunkStart = _chunkStart;
        bool keepAll = visibleCount <= maxPoints;
        uint threshold = keepAll ? uint.MaxValue : ThresholdFor(maxPoints, visibleCount);

        // Pass 1: how many items of each chunk survive the hash.
        ForChunks(chunks, parallel, c =>
        {
            int first = c * ChunkSize;
            int n = chunkVisible[c];
            if (keepAll)
            {
                chunkKept[c] = n;
                return;
            }

            int kept = 0;
            for (int i = 0; i < n; i++)
            {
                if (HashIndex(visible[first + i]) < threshold)
                {
                    kept++;
                }
            }

            chunkKept[c] = kept;
        });

        // Prefix sum, cutting off at the budget. Later chunks lose items first; the cut is the same for any thread count.
        int total = 0;
        for (int c = 0; c < chunks; c++)
        {
            chunkStart[c] = total;
            int room = Math.Max(0, maxPoints - total);
            chunkKept[c] = Math.Min(chunkKept[c], room);
            total += chunkKept[c];
        }

        float[] output = Points.Resize(total);
        ForChunks(chunks, parallel, c =>
        {
            ReadOnlySpan<float> positions = positionsMemory.Span;
            int first = c * ChunkSize;
            int n = chunkVisible[c];
            int allowed = chunkKept[c];
            int written = 0;
            int at = chunkStart[c] * PointInstanceBuffer.FloatsPerInstance;
            for (int i = 0; i < n && written < allowed; i++)
            {
                int node = visible[first + i];
                if (!keepAll && HashIndex(node) >= threshold)
                {
                    continue;
                }

                int source = node * dimensions;
                output[at] = positions[source];
                output[at + 1] = positions[source + 1];
                output[at + 2] = dimensions == 3 ? positions[source + 2] : 0f;
                output[at + 3] = palette.IndexOf(node);
                at += PointInstanceBuffer.FloatsPerInstance;
                written++;
            }
        });

        return total;
    }

    private (int Drawable, int Offscreen, int TooShort) CullEdges(
        ReadOnlyMemory<int> pairsMemory,
        ReadOnlyMemory<float> positionsMemory,
        int dimensions,
        int edgeCount,
        ProjectionView view,
        PointLinePlanOptions options,
        ParallelOptions parallel)
    {
        int chunks = ChunksFor(edgeCount);
        EnsureChunks(chunks);
        if (_drawableEdges.Length < edgeCount)
        {
            _drawableEdges = new int[edgeCount];
            _drawableAlpha = new float[edgeCount];
        }

        int[] drawable = _drawableEdges;
        float[] alpha = _drawableAlpha;
        int[] chunkVisible = _chunkVisible;
        int[] chunkOffscreen = _chunkOffscreen;
        int[] chunkTooShort = _chunkTooShort;
        ClipTransform t = view.Transform;
        float minPixels = options.MinEdgePixels;
        ForChunks(chunks, parallel, c =>
        {
            ReadOnlySpan<float> positions = positionsMemory.Span;
            ReadOnlySpan<int> pairs = pairsMemory.Span;
            int start = c * ChunkSize;
            int end = Math.Min(edgeCount, start + ChunkSize);
            int k = start;
            int offscreen = 0;
            int tooShort = 0;
            for (int edge = start; edge < end; edge++)
            {
                int a = pairs[edge * 2] * dimensions;
                int b = pairs[(edge * 2) + 1] * dimensions;
                t.Clip(positions[a], positions[a + 1], dimensions == 3 ? positions[a + 2] : 0f, out float ax, out float ay, out float az, out float aw);
                t.Clip(positions[b], positions[b + 1], dimensions == 3 ? positions[b + 2] : 0f, out float bx, out float by, out float bz, out float bw);
                if ((ProjectionView.OutcodeClip(ax, ay, az, aw) & ProjectionView.OutcodeClip(bx, by, bz, bw)) != 0)
                {
                    offscreen++;
                    continue;
                }

                float length = view.SegmentPixelsClip(ax, ay, aw, bx, by, bw);
                if (length < minPixels)
                {
                    tooShort++;
                    continue;
                }

                drawable[k] = edge;
                alpha[k] = EdgeAlpha(length, options);
                k++;
            }

            chunkVisible[c] = k - start;
            chunkOffscreen[c] = offscreen;
            chunkTooShort[c] = tooShort;
        });

        int total = 0;
        int totalOffscreen = 0;
        int totalTooShort = 0;
        for (int c = 0; c < chunks; c++)
        {
            total += chunkVisible[c];
            totalOffscreen += chunkOffscreen[c];
            totalTooShort += chunkTooShort[c];
        }

        return (total, totalOffscreen, totalTooShort);
    }

    private int EmitEdges(
        ReadOnlyMemory<int> pairsMemory,
        ReadOnlyMemory<float> positionsMemory,
        int dimensions,
        int edgeCount,
        int drawableCount,
        int maxEdges,
        ParallelOptions parallel)
    {
        Edges.Clear();
        if (Math.Min(drawableCount, maxEdges) == 0)
        {
            return 0;
        }

        int chunks = ChunksFor(edgeCount);
        int[] drawable = _drawableEdges;
        float[] alpha = _drawableAlpha;
        int[] chunkVisible = _chunkVisible;
        int[] chunkKept = _chunkKept;
        int[] chunkStart = _chunkStart;
        bool keepAll = drawableCount <= maxEdges;
        uint threshold = keepAll ? uint.MaxValue : ThresholdFor(maxEdges, drawableCount);

        ForChunks(chunks, parallel, c =>
        {
            int first = c * ChunkSize;
            int n = chunkVisible[c];
            if (keepAll)
            {
                chunkKept[c] = n;
                return;
            }

            int kept = 0;
            for (int i = 0; i < n; i++)
            {
                if (HashIndex(drawable[first + i]) < threshold)
                {
                    kept++;
                }
            }

            chunkKept[c] = kept;
        });

        int total = 0;
        for (int c = 0; c < chunks; c++)
        {
            chunkStart[c] = total;
            int room = Math.Max(0, maxEdges - total);
            chunkKept[c] = Math.Min(chunkKept[c], room);
            total += chunkKept[c];
        }

        float[] output = Edges.Resize(total);
        ForChunks(chunks, parallel, c =>
        {
            ReadOnlySpan<float> positions = positionsMemory.Span;
            ReadOnlySpan<int> pairs = pairsMemory.Span;
            int first = c * ChunkSize;
            int n = chunkVisible[c];
            int allowed = chunkKept[c];
            int written = 0;
            int at = chunkStart[c] * EdgeInstanceBuffer.FloatsPerInstance;
            for (int i = 0; i < n && written < allowed; i++)
            {
                int edge = drawable[first + i];
                if (!keepAll && HashIndex(edge) >= threshold)
                {
                    continue;
                }

                int a = pairs[edge * 2] * dimensions;
                int b = pairs[(edge * 2) + 1] * dimensions;
                output[at] = positions[a];
                output[at + 1] = positions[a + 1];
                output[at + 2] = dimensions == 3 ? positions[a + 2] : 0f;
                output[at + 3] = positions[b];
                output[at + 4] = positions[b + 1];
                output[at + 5] = dimensions == 3 ? positions[b + 2] : 0f;
                output[at + 6] = alpha[first + i];
                at += EdgeInstanceBuffer.FloatsPerInstance;
                written++;
            }
        });

        return total;
    }

    private static uint ThresholdFor(int budget, int available)
    {
        // Slightly under the exact ratio so the hash spread rarely overshoots; the prefix sum also stops at the budget.
        double ratio = (double)budget / available * 0.995;
        return (uint)Math.Min(uint.MaxValue, ratio * uint.MaxValue);
    }
}
