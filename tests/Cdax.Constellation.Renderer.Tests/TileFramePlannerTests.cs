using System.Diagnostics;
using Cdax.Constellation.Renderer.Core;
using Xunit;

namespace Cdax.Constellation.Renderer.Tests;

public sealed class TileFramePlannerTests
{
    private const int _nodes = 60_000;
    private const int _edges = 120_000;
    private const int _width = 1920;
    private const int _height = 1080;
    private const float _span = 400f;
    private const float _distance3D = 1000f;

    private readonly record struct Fixture(PointTileTree Tree, NodeStylePalette Palette);

    [Fact]
    public void Plan_EmitsWithinDrawBudgets_2D()
    {
        AssertBudgetsHold(2);
    }

    [Fact]
    public void Plan_EmitsWithinDrawBudgets_3D()
    {
        AssertBudgetsHold(3);
    }

    [Fact]
    public void EmittedPointsAndEdges_AreInsideTheView_2D()
    {
        AssertEmittedGeometryIsVisible(2);
    }

    [Fact]
    public void EmittedPointsAndEdges_AreInsideTheView_3D()
    {
        AssertEmittedGeometryIsVisible(3);
    }

    [Fact]
    public void Output_IsIdenticalForSerialAndParallelPlans_2D()
    {
        AssertSerialMatchesParallel(2);
    }

    [Fact]
    public void Output_IsIdenticalForSerialAndParallelPlans_3D()
    {
        AssertSerialMatchesParallel(3);
    }

    [Fact]
    public void Output_IsIdenticalWithAndWithoutSimd_2D()
    {
        Fixture fx = Build(2, _nodes, _edges, seed: 81);
        foreach (float zoom in new[] { 0.25f, 1f, 8f, 64f })
        {
            AssertSimdMatchesScalar(fx, Volume(2, zoom), Projection(2, zoom));
        }
    }

    [Fact]
    public void Output_IsIdenticalWithAndWithoutSimd_3D()
    {
        Fixture fx = Build(3, _nodes, _edges, seed: 82);

        // Eyes outside the cloud, near it, and inside it, where some points are behind the eye.
        foreach (float distance in new[] { 1000f, 200f, 20f, 1f })
        {
            var camera = new PerspectiveCamera3D(0f, 0f, distance, 0f, 0f, 0f, Far: 1.0e8f);
            AssertSimdMatchesScalar(fx, new PerspectiveView(camera, _width, _height), ProjectionView.ForCamera3D(camera, _width, _height));
        }
    }

    private static void AssertSimdMatchesScalar(Fixture fx, ViewVolume volume, ProjectionView view)
    {
        List<TileDraw> draws = PlanDraws(fx.Tree, volume, 20_000, 10_000);
        var on = new TileFramePlanner();
        var off = new TileFramePlanner();
        TileFrameStats a = on.Plan(fx.Tree, draws, fx.Palette, view, new TileFrameOptions { Vectorize = true, MaxDegreeOfParallelism = 1 });
        TileFrameStats b = off.Plan(fx.Tree, draws, fx.Palette, view, new TileFrameOptions { Vectorize = false, MaxDegreeOfParallelism = 1 });
        Assert.Equal(b, a);
        Assert.True(off.Points.Floats.SequenceEqual(on.Points.Floats));
        Assert.True(off.Edges.Floats.SequenceEqual(on.Edges.Floats));
    }

    [Fact]
    public void SteadyStatePlan_DoesNotAllocate()
    {
        foreach (int dims in new[] { 2, 3 })
        {
            Fixture fx = Build(dims, _nodes, _edges, seed: 60 + dims);
            ProjectionView view = Projection(dims, 2f);
            List<TileDraw> draws = PlanDraws(fx.Tree, Volume(dims, 2f), 20_000, 10_000);
            var options = new TileFrameOptions { MaxDegreeOfParallelism = 1 };
            var planner = new TileFramePlanner();
            for (int warm = 0; warm < 8; warm++)
            {
                planner.Plan(fx.Tree, draws, fx.Palette, view, options);
            }

            // Best of three batches, so a tiering or pool refill on one batch does not fail the test.
            long perFrame = long.MaxValue;
            for (int batch = 0; batch < 3; batch++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                {
                    planner.Plan(fx.Tree, draws, fx.Palette, view, options);
                }

                perFrame = Math.Min(perFrame, (GC.GetAllocatedBytesForCurrentThread() - before) / 20);
            }

            Assert.True(perFrame <= 256, $"{dims}D planner allocated {perFrame} bytes per frame.");
        }
    }

    [Fact]
    public void ReusedPlanner_MatchesAFreshPlannerAfterTheSceneSizeChanges()
    {
        foreach (int dims in new[] { 2, 3 })
        {
            Fixture fx = Build(dims, _nodes, _edges, seed: 70 + dims);
            ProjectionView view = Projection(dims, 2f);
            var reused = new TileFramePlanner();
            foreach ((int nodeBudget, int edgeBudget) in new[] { (20_000, 10_000), (500, 200), (40_000, 30_000), (50, 20) })
            {
                List<TileDraw> draws = PlanDraws(fx.Tree, Volume(dims, 2f), nodeBudget, edgeBudget);
                TileFrameStats a = reused.Plan(fx.Tree, draws, fx.Palette, view);
                var fresh = new TileFramePlanner();
                TileFrameStats b = fresh.Plan(fx.Tree, draws, fx.Palette, view);
                Assert.Equal(b, a);
                Assert.True(fresh.Points.Floats.SequenceEqual(reused.Points.Floats));
                Assert.True(fresh.Edges.Floats.SequenceEqual(reused.Edges.Floats));
            }
        }
    }

    [Fact]
    public void Plan_IsStableAcrossFrames()
    {
        foreach (int dims in new[] { 2, 3 })
        {
            Fixture fx = Build(dims, _nodes, _edges, seed: 40 + dims);
            ViewVolume volume = Volume(dims, 2f);
            ProjectionView view = Projection(dims, 2f);
            List<TileDraw> draws = PlanDraws(fx.Tree, volume, 20_000, 10_000);

            var planner = new TileFramePlanner();
            TileFrameStats first = planner.Plan(fx.Tree, draws, fx.Palette, view);
            float[] firstPoints = planner.Points.Floats.ToArray();
            float[] firstEdges = planner.Edges.Floats.ToArray();

            TileFrameStats second = planner.Plan(fx.Tree, draws, fx.Palette, view);
            Assert.Equal(first, second);
            Assert.True(firstPoints.AsSpan().SequenceEqual(planner.Points.Floats));
            Assert.True(firstEdges.AsSpan().SequenceEqual(planner.Edges.Floats));

            var fresh = new TileFramePlanner();
            TileFrameStats third = fresh.Plan(fx.Tree, draws, fx.Palette, view);
            Assert.Equal(first, third);
            Assert.True(firstPoints.AsSpan().SequenceEqual(fresh.Points.Floats));
            Assert.True(firstEdges.AsSpan().SequenceEqual(fresh.Edges.Floats));
        }
    }

    [Fact]
    public void Points_ThinnedWithSmallerBudget_AreSubsetOfLargerBudget()
    {
        Fixture fx = Build(2, _nodes, 0, seed: 50);
        ViewVolume volume = Volume(2, 1f);
        ProjectionView view = Projection(2, 1f);
        var planner = new TileFramePlanner();

        planner.Plan(fx.Tree, PlanDraws(fx.Tree, volume, 5_000, 0), fx.Palette, view);
        HashSet<(float, float)> smallSet = PointSet(planner);

        planner.Plan(fx.Tree, PlanDraws(fx.Tree, volume, 20_000, 0), fx.Palette, view);
        HashSet<(float, float)> largeSet = PointSet(planner);

        Assert.NotEmpty(smallSet);
        Assert.True(
            smallSet.IsSubsetOf(largeSet),
            $"small budget emitted {smallSet.Count} points, large emitted {largeSet.Count}; {smallSet.Except(largeSet).Count()} small points are missing from the large set.");
    }

    [Fact]
    public void Points_OfOneThinnedTile_AreNested()
    {
        // Same tile, two budgets: the coarser power-of-two stride must keep a subset of the finer one.
        Fixture fx = Build(2, _nodes, 0, seed: 51);
        Assert.Equal(_nodes, fx.Tree.NodeRange(TileKey.Root).Count);
        ProjectionView view = Projection(2, 1f);
        var planner = new TileFramePlanner();

        HashSet<(float, float)> Emit(int cap)
        {
            var draws = new List<TileDraw> { new(TileKey.Root, TileDrawMode.Nodes, cap, cap, 0) };
            planner.Plan(fx.Tree, draws, fx.Palette, view);
            Assert.InRange(planner.Points.InstanceCount, 1, cap);
            return PointSet(planner);
        }

        HashSet<(float, float)> small = Emit(5_000);
        HashSet<(float, float)> large = Emit(20_000);
        Assert.True(
            small.IsSubsetOf(large),
            $"{small.Except(large).Count()} of {small.Count} points from the 5000 stride are missing from the 20000 stride.");
    }

    [Fact]
    public void ZoomedOutTiles_AreSplats_AndEmitNoInstances()
    {
        Fixture fx = Build(2, _nodes, _edges, seed: 60);
        ViewVolume volume = Volume(2, 0.05f);
        ProjectionView view = Projection(2, 0.05f);
        List<TileDraw> draws = PlanDraws(fx.Tree, volume, 2_000_000, 100_000);
        Assert.Contains(draws, d => d.Mode == TileDrawMode.Splat);

        var planner = new TileFramePlanner();
        TileFrameStats stats = planner.Plan(fx.Tree, draws, fx.Palette, view);

        Assert.NotEmpty(planner.SplatTiles);
        Assert.Equal(stats.SplatTiles, planner.SplatTiles.Count);
        Assert.True(planner.SplatTiles.All(t => t.Mode == TileDrawMode.Splat));
        Assert.Equal(draws.Count(d => d.Mode == TileDrawMode.Splat), stats.SplatTiles);
        Assert.Equal(0, stats.PointsEmitted);
        Assert.Equal(0, stats.EdgesEmitted);
        Assert.Equal(0, planner.Points.InstanceCount);
        Assert.Equal(0, planner.Edges.InstanceCount);
    }

    [Fact]
    public void Plan_IsBoundedOnATwoMillionNodeTree()
    {
        const int count = 2_000_000;
        const int budget = 50_000;
        var rng = new Random(70);
        var positions = new float[count * 2];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * _span);
        }

        var scene = new RenderScene(count, ReadOnlyMemory<int>.Empty);
        PointTileTree tree = PointTileTree.Build(scene, positions, 2);
        var palette = NodeStylePalette.Build(new NodeStyleTable(count, new NodeStyle(1f, 1f, 1f, 1f, 3f, 0f)));
        ViewVolume volume = Volume(2, 1f);
        ProjectionView view = Projection(2, 1f);
        List<TileDraw> draws = PlanDraws(tree, volume, budget, 0);

        var planner = new TileFramePlanner();
        planner.Plan(tree, draws, palette, view);

        var timer = Stopwatch.StartNew();
        TileFrameStats stats = planner.Plan(tree, draws, palette, view);
        timer.Stop();

        Assert.True(stats.PointsEmitted <= budget, $"emitted {stats.PointsEmitted} points against a budget of {budget}");
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"Plan took {timer.Elapsed.TotalMilliseconds:F0} ms over {draws.Count} tiles");
    }

    [Fact]
    public void Plan_RejectsAPaletteOfTheWrongSize()
    {
        Fixture fx = Build(2, 5_000, 0, seed: 80);
        var wrong = NodeStylePalette.Build(new NodeStyleTable(fx.Tree.Scene.NodeCount + 1, new NodeStyle(1f, 1f, 1f, 1f, 3f, 0f)));
        ProjectionView view = Projection(2, 1f);
        List<TileDraw> draws = PlanDraws(fx.Tree, Volume(2, 1f), 1_000, 0);

        Assert.Throws<ArgumentException>(() => new TileFramePlanner().Plan(fx.Tree, draws, wrong, view));
    }

    [Fact]
    public void Plan_RejectsInvalidOptions()
    {
        Fixture fx = Build(2, 5_000, 0, seed: 81);
        ProjectionView view = Projection(2, 1f);
        List<TileDraw> draws = PlanDraws(fx.Tree, Volume(2, 1f), 1_000, 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => new TileFramePlanner().Plan(fx.Tree, draws, fx.Palette, view, new TileFrameOptions(MinEdgeAlpha: 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileFramePlanner().Plan(fx.Tree, draws, fx.Palette, view, new TileFrameOptions(ExamineFactor: 0)));
    }

    [Fact]
    public void NullPalette_GivesStyleIndexZeroForEveryPoint()
    {
        Fixture fx = Build(2, _nodes, 0, seed: 90);
        ProjectionView view = Projection(2, 1f);
        List<TileDraw> draws = PlanDraws(fx.Tree, Volume(2, 1f), 10_000, 0);

        var planner = new TileFramePlanner();
        TileFrameStats stats = planner.Plan(fx.Tree, draws, null, view);

        Assert.True(stats.PointsEmitted > 0);
        ReadOnlySpan<float> floats = planner.Points.Floats;
        for (int i = 3; i < floats.Length; i += PointInstanceBuffer.FloatsPerInstance)
        {
            Assert.Equal(0f, floats[i]);
        }
    }

    [Fact]
    public void EmptyDraws_GiveEmptyBuffersAndZeroStats()
    {
        Fixture fx = Build(2, 1_000, 0, seed: 95);
        var planner = new TileFramePlanner();

        TileFrameStats stats = planner.Plan(fx.Tree, new List<TileDraw>(), fx.Palette, Projection(2, 1f));

        Assert.Equal(default, stats);
        Assert.Equal(0, planner.Points.InstanceCount);
        Assert.Equal(0, planner.Edges.InstanceCount);
        Assert.Equal(0, planner.Points.Floats.Length);
        Assert.Equal(0, planner.Edges.Floats.Length);
        Assert.Empty(planner.SplatTiles);
    }

    private static void AssertBudgetsHold(int dims)
    {
        Fixture fx = Build(dims, _nodes, _edges, seed: 10 + dims);
        const long maxInstances = 20_000;
        const int edgeBudget = 10_000;
        List<TileDraw> draws = PlanDraws(fx.Tree, Volume(dims, 2f), maxInstances, edgeBudget);

        long nodeTotal = draws.Where(d => d.Mode == TileDrawMode.Nodes).Sum(d => d.NodeCount);
        long edgeTotal = draws.Sum(d => (long)d.Edges);

        var planner = new TileFramePlanner();
        TileFrameStats stats = planner.Plan(fx.Tree, draws, fx.Palette, Projection(dims, 2f));

        Assert.True(stats.PointsEmitted <= nodeTotal, $"emitted {stats.PointsEmitted} points, draw plan asked for {nodeTotal}");
        Assert.True(stats.EdgesEmitted <= edgeBudget, $"emitted {stats.EdgesEmitted} edges, budget {edgeBudget}");
        Assert.True(stats.EdgesEmitted <= edgeTotal, $"emitted {stats.EdgesEmitted} edges, draw plan asked for {edgeTotal}");
        Assert.Equal(stats.PointsEmitted, planner.Points.InstanceCount);
        Assert.Equal(stats.EdgesEmitted, planner.Edges.InstanceCount);
        Assert.Equal(draws.Count(d => d.Mode == TileDrawMode.Splat), stats.SplatTiles);
        Assert.Equal(draws.Count(d => d.Mode == TileDrawMode.Nodes), stats.NodeTiles);
    }

    private static void AssertEmittedGeometryIsVisible(int dims)
    {
        Fixture fx = Build(dims, _nodes, _edges, seed: 20 + dims);
        // A partial view, so the cull actually removes something.
        ProjectionView view = Projection(dims, 2f);
        List<TileDraw> draws = PlanDraws(fx.Tree, Volume(dims, 2f), 20_000, 10_000);

        var planner = new TileFramePlanner();
        TileFrameStats stats = planner.Plan(fx.Tree, draws, fx.Palette, view);
        Assert.True(stats.PointsEmitted > 0);
        Assert.True(stats.EdgesEmitted > 0);

        ReadOnlySpan<float> points = planner.Points.Floats;
        for (int i = 0; i < points.Length; i += PointInstanceBuffer.FloatsPerInstance)
        {
            Assert.Equal(0, view.Outcode(points[i], points[i + 1], dims == 3 ? points[i + 2] : 0f));
        }

        ReadOnlySpan<float> edges = planner.Edges.Floats;
        for (int i = 0; i < edges.Length; i += EdgeInstanceBuffer.FloatsPerInstance)
        {
            float alpha = edges[i + 6];
            Assert.True(alpha > 0f && alpha <= 1f, $"edge alpha {alpha} outside (0, 1]");

            int codeA = view.Outcode(edges[i], edges[i + 1], dims == 3 ? edges[i + 2] : 0f);
            int codeB = view.Outcode(edges[i + 3], edges[i + 4], dims == 3 ? edges[i + 5] : 0f);
            Assert.Equal(0, codeA & codeB);
        }
    }

    private static void AssertSerialMatchesParallel(int dims)
    {
        Fixture fx = Build(dims, _nodes, _edges, seed: 30 + dims);
        ProjectionView view = Projection(dims, 2f);
        List<TileDraw> draws = PlanDraws(fx.Tree, Volume(dims, 2f), 20_000, 10_000);
        Assert.True(draws.Count > 1);

        var serial = new TileFramePlanner();
        TileFrameStats serialStats = serial.Plan(fx.Tree, draws, fx.Palette, view, new TileFrameOptions(MaxDegreeOfParallelism: 1));
        float[] serialPoints = serial.Points.Floats.ToArray();
        float[] serialEdges = serial.Edges.Floats.ToArray();

        var parallel = new TileFramePlanner();
        TileFrameStats parallelStats = parallel.Plan(fx.Tree, draws, fx.Palette, view, new TileFrameOptions(MaxDegreeOfParallelism: 0));

        Assert.Equal(serialStats, parallelStats);
        Assert.True(serialPoints.AsSpan().SequenceEqual(parallel.Points.Floats));
        Assert.True(serialEdges.AsSpan().SequenceEqual(parallel.Edges.Floats));
    }

    private static Fixture Build(int dims, int nodes, int edges, int seed)
    {
        var rng = new Random(seed);
        int clusterCount = Math.Max(1, nodes / 300);
        var centers = new float[clusterCount * dims];
        for (int i = 0; i < centers.Length; i++)
        {
            centers[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * (_span - 20f));
        }

        var members = new List<int>[clusterCount];
        for (int c = 0; c < clusterCount; c++)
        {
            members[c] = [];
        }

        var clusterOf = new int[nodes];
        var positions = new float[nodes * dims];
        for (int node = 0; node < nodes; node++)
        {
            int cluster = rng.Next(clusterCount);
            clusterOf[node] = cluster;
            members[cluster].Add(node);
            for (int a = 0; a < dims; a++)
            {
                positions[(node * dims) + a] = centers[(cluster * dims) + a] + (float)(((rng.NextDouble() * 2.0) - 1.0) * 15.0);
            }
        }

        var pairs = new List<int>(edges * 2);
        while (pairs.Count < edges * 2)
        {
            // One endpoint near the other: the second is drawn from the first one's cluster.
            int a = rng.Next(nodes);
            List<int> near = members[clusterOf[a]];
            int b = near[rng.Next(near.Count)];
            if (a == b)
            {
                continue;
            }

            pairs.Add(a);
            pairs.Add(b);
        }

        var scene = new RenderScene(nodes, pairs.ToArray());
        PointTileTree tree = PointTileTree.Build(scene, positions, dims);
        var palette = NodeStylePalette.Build(new NodeStyleTable(nodes, new NodeStyle(1f, 1f, 1f, 1f, 3f, 0f)));
        return new Fixture(tree, palette);
    }

    private static List<TileDraw> PlanDraws(PointTileTree tree, ViewVolume volume, long maxInstances, int edgeBudget)
    {
        ViewSelection selection = ViewSelector.Select(tree, volume, new ViewSelectorOptions(MaxInstances: maxInstances));
        var draws = new List<TileDraw>();
        TileDrawPlanner.Plan(selection, tree, volume, maxInstances, edgeBudget, draws);
        return draws;
    }

    private static ViewVolume Volume(int dims, float zoom) =>
        dims == 2 ? new OrthoView(ZoomedCamera(zoom), _width, _height) : new PerspectiveView(Eye3D(), _width, _height);

    private static ProjectionView Projection(int dims, float zoom) =>
        dims == 2 ? ProjectionView.ForCamera2D(ZoomedCamera(zoom), _width, _height) : ProjectionView.ForCamera3D(Eye3D(), _width, _height);

    private static PerspectiveCamera3D Eye3D() => new(0f, 0f, _distance3D, 0f, 0f, 0f, Far: 1.0e8f);

    private static Camera2D ZoomedCamera(float zoom)
    {
        var camera = new Camera2D();
        camera.ZoomAt(_width * 0.5f, _height * 0.5f, _width, _height, zoom);
        return camera;
    }

    private static HashSet<(float, float)> PointSet(TileFramePlanner planner)
    {
        var set = new HashSet<(float, float)>();
        ReadOnlySpan<float> floats = planner.Points.Floats;
        for (int i = 0; i < floats.Length; i += PointInstanceBuffer.FloatsPerInstance)
        {
            set.Add((floats[i], floats[i + 1]));
        }

        return set;
    }
}
