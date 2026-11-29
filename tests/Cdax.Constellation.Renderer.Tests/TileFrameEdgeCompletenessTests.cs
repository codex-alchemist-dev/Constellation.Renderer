using Cdax.Constellation.Renderer.Core;
using Xunit;

namespace Cdax.Constellation.Renderer.Tests;

/// <summary>
/// A connected-lines renderer must not drop a visible line. With budgets large enough that nothing is thinned, the tile
/// pipeline has to emit exactly the lines the brute-force planner emits, including lines that run in from tiles outside
/// the view, lines between neighbouring cells and lines that skip whole cells.
/// </summary>
public sealed class TileFrameEdgeCompletenessTests
{
    private const int _nodes = 30_000;
    private const int _width = 1920;
    private const int _height = 1080;

    [Theory]
    [InlineData(2, 1f)]
    [InlineData(2, 3f)]
    [InlineData(3, 1f)]
    public void TilePipeline_EmitsExactlyTheBruteForceLines(int dims, float zoom)
    {
        (RenderScene scene, float[] positions) = Scene(dims, seed: 900 + dims);
        PointTileTree tree = PointTileTree.Build(scene, positions, dims, leafCapacity: 128);
        Assert.True(tree.CrossingEdgeCount > 0);
        Assert.True(tree.SpanningEdgeCount > 0);

        var palette = NodeStylePalette.Build(new NodeStyleTable(_nodes, new NodeStyle(1f, 1f, 1f, 1f, 3f, 0f)));
        ProjectionView view;
        ViewVolume volume;
        if (dims == 2)
        {
            var camera = new Camera2D();
            camera.ZoomAt(_width * 0.5f, _height * 0.5f, _width, _height, zoom);
            view = ProjectionView.ForCamera2D(camera, _width, _height);
            volume = new OrthoView(camera, _width, _height);
        }
        else
        {
            var eye = new PerspectiveCamera3D(0f, 0f, 1500f / zoom, 0f, 0f, 0f, Far: 1.0e8f);
            view = ProjectionView.ForCamera3D(eye, _width, _height);
            volume = new PerspectiveView(eye, _width, _height);
        }

        var brute = new PointLinePlanner();
        brute.Plan(scene, positions, dims, palette, view, new PointLinePlanOptions(MaxPoints: 10_000_000, MaxEdges: 10_000_000));
        HashSet<Line> expected = Lines(brute.Edges.Floats, dims);
        Assert.True(expected.Count > 1_000);

        const long budget = 10_000_000;
        ViewSelection selection = ViewSelector.Select(tree, volume, new ViewSelectorOptions(MaxInstances: budget, RefineAtPixels: 0f, MaxTiles: 100_000));
        var draws = new List<TileDraw>();
        TileDrawPlanner.Plan(selection, tree, volume, budget, 5_000_000, draws);
        Assert.DoesNotContain(draws, d => d.Mode == TileDrawMode.Splat);

        var planner = new TileFramePlanner();
        TileFrameStats stats = planner.Plan(tree, draws, palette, view, new TileFrameOptions(ExamineFactor: 64));

        HashSet<Line> actual = Lines(planner.Edges.Floats, dims);
        if (stats.EdgesEmitted != actual.Count)
        {
            var seenLines = new HashSet<Line>();
            var dupes = new List<string>();
            ReadOnlySpan<float> f = planner.Edges.Floats;
            for (int i = 0; i < f.Length; i += EdgeInstanceBuffer.FloatsPerInstance)
            {
                var l = new Line(f[i], f[i + 1], f[i + 2], f[i + 3], f[i + 4], f[i + 5], f[i + 6]);
                var l2 = new Line(f[i + 3], f[i + 4], f[i + 5], f[i], f[i + 1], f[i + 2], f[i + 6]);
                if (!seenLines.Add(l) || seenLines.Contains(l2))
                {
                    dupes.Add($"{i / 7}: {l}");
                }

                seenLines.Add(l);
            }

            Assert.Fail($"{dupes.Count} duplicates, e.g. {string.Join(" | ", dupes.Take(3))}; grid={tree.GridLevel} intra={tree.IntraEdgeCount} cross={tree.CrossingEdgeCount} span={tree.SpanningEdgeCount}");
        }

        Assert.Equal(stats.EdgesEmitted, actual.Count);
        Assert.True(expected.Count == actual.Count, $"missing {expected.Except(actual).Count()}; stats {stats}; draws {draws.Count}; grid={tree.GridLevel} intra={tree.IntraEdgeCount} cross={tree.CrossingEdgeCount} span={tree.SpanningEdgeCount}; draw edges sum {draws.Sum(d => (long)d.Edges)}");
        Assert.True(expected.SetEquals(actual), $"{expected.Except(actual).Count()} lines missing, {actual.Except(expected).Count()} extra.");
    }

    private readonly record struct Line(float Ax, float Ay, float Az, float Bx, float By, float Bz, float Alpha);

    private static HashSet<Line> Lines(ReadOnlySpan<float> floats, int dims)
    {
        var set = new HashSet<Line>();
        for (int i = 0; i < floats.Length; i += EdgeInstanceBuffer.FloatsPerInstance)
        {
            var a = (floats[i], floats[i + 1], floats[i + 2]);
            var b = (floats[i + 3], floats[i + 4], floats[i + 5]);
            if (a.CompareTo(b) > 0)
            {
                (a, b) = (b, a);
            }

            set.Add(new Line(a.Item1, a.Item2, a.Item3, b.Item1, b.Item2, b.Item3, floats[i + 6]));
        }

        return set;
    }

    private static (RenderScene Scene, float[] Positions) Scene(int dims, int seed)
    {
        var rng = new Random(seed);
        var positions = new float[_nodes * dims];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * 400.0);
        }

        var pairs = new List<int>();
        var seen = new HashSet<(int, int)>();
        void Add(int a, int b)
        {
            if (a != b && seen.Add((Math.Min(a, b), Math.Max(a, b))))
            {
                pairs.Add(a);
                pairs.Add(b);
            }
        }

        // Short lines to a nearby node (found by sampling a few candidates), so many cross cell borders.
        for (int n = 0; n < _nodes; n++)
        {
            int best = -1;
            double bestD = double.MaxValue;
            for (int k = 0; k < 6; k++)
            {
                int m = rng.Next(_nodes);
                if (m == n)
                {
                    continue;
                }

                double d = 0;
                for (int a = 0; a < dims; a++)
                {
                    double diff = positions[(n * dims) + a] - positions[(m * dims) + a];
                    d += diff * diff;
                }

                if (d < bestD)
                {
                    bestD = d;
                    best = m;
                }
            }

            if (best >= 0)
            {
                Add(n, best);
            }
        }

        // A few hundred long lines that skip whole cells.
        for (int l = 0; l < 400; l++)
        {
            int a = rng.Next(_nodes);
            int b = rng.Next(_nodes);
            Add(a, b);
        }

        return (new RenderScene(_nodes, pairs.ToArray()), positions);
    }
}
