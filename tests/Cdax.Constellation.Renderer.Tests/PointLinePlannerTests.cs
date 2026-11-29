using Cdax.Constellation.Renderer.Core;

namespace Cdax.Constellation.Renderer.Tests;

public class PointLinePlannerTests
{
    private static (RenderScene Scene, NodeStylePalette Palette) Graph(int nodes, int[] edges) =>
        (new RenderScene(nodes, edges), NodeStylePalette.Build(new NodeStyleTable(nodes, new NodeStyle(1f, 1f, 1f, 1f, 3f, 0f))));

    private static ProjectionView View2D(float zoom = 1f, int w = 200, int h = 200)
    {
        var camera = new Camera2D();
        camera.ZoomAt(0f, 0f, w, h, zoom);
        camera.CenterOn(0f, 0f);
        return ProjectionView.ForCamera2D(camera, w, h);
    }

    [Fact]
    public void EmitsVisiblePointsAndEdges_2D()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(3, [0, 1, 1, 2]);
        float[] xy = [-50f, 0f, 50f, 0f, 0f, 50f];
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(scene, xy, 2, palette, View2D());

        Assert.Equal(3, stats.PointsEmitted);
        Assert.Equal(2, stats.EdgesEmitted);
        Assert.Equal(0, stats.PointsOffscreen);
        Assert.Equal(3, planner.Points.InstanceCount);
        Assert.Equal(2, planner.Edges.InstanceCount);
        Assert.Equal(3 * PointInstanceBuffer.FloatsPerInstance, planner.Points.Floats.Length);
        Assert.Equal(2 * EdgeInstanceBuffer.FloatsPerInstance, planner.Edges.Floats.Length);
        Assert.Equal(planner.Edges.Floats.Length * sizeof(float), planner.Edges.Bytes.Length);
    }

    [Fact]
    public void CullsOffscreenPointsAndEdges()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(4, [0, 1, 2, 3]);
        // Nodes 0 and 1 are on screen; 2 and 3 are far to the right and both beyond the same edge.
        float[] xy = [-10f, 0f, 10f, 0f, 5000f, 0f, 6000f, 0f];
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(scene, xy, 2, palette, View2D());

        Assert.Equal(2, stats.PointsEmitted);
        Assert.Equal(2, stats.PointsOffscreen);
        Assert.Equal(1, stats.EdgesEmitted);
        Assert.Equal(1, stats.EdgesOffscreen);
    }

    [Fact]
    public void KeepsEdgeThatCrossesViewWithBothEndpointsOutside()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(2, [0, 1]);
        float[] xy = [-5000f, 0f, 5000f, 0f];
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(scene, xy, 2, palette, View2D());

        Assert.Equal(0, stats.PointsEmitted);
        Assert.Equal(1, stats.EdgesEmitted);
    }

    [Fact]
    public void DropsSubPixelEdges_AndFadesShortOnes()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(6, [0, 1, 2, 3, 4, 5]);
        float[] xy =
        [
            0f, 0f, 0.5f, 0f,    // 0.5 px: dropped
            0f, 10f, 10f, 10f,   // 10 px: faded
            0f, 20f, 60f, 20f,   // 60 px: full
        ];
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(scene, xy, 2, palette, View2D());

        Assert.Equal(1, stats.EdgesTooShort);
        Assert.Equal(2, stats.EdgesEmitted);
        ReadOnlySpan<float> f = planner.Edges.Floats;
        float fadedAlpha = f[6];
        float fullAlpha = f[EdgeInstanceBuffer.FloatsPerInstance + 6];
        Assert.InRange(fadedAlpha, 0.15f, 1f);
        Assert.True(fadedAlpha < 1f);
        Assert.Equal(1f, fullAlpha);
    }

    [Fact]
    public void EdgeAlpha_RampIsMonotonicAndBounded()
    {
        var options = new PointLinePlanOptions();
        float previous = 0f;
        for (float length = options.MinEdgePixels; length <= options.EdgeFadeStartPixels + 5f; length += 0.5f)
        {
            float alpha = PointLinePlanner.EdgeAlpha(length, options);
            Assert.InRange(alpha, options.MinEdgeAlpha - 1e-6f, 1f);
            Assert.True(alpha >= previous);
            previous = alpha;
        }

        Assert.Equal(options.MinEdgeAlpha, PointLinePlanner.EdgeAlpha(options.MinEdgePixels, options), 5);
        Assert.Equal(1f, PointLinePlanner.EdgeAlpha(options.EdgeFadeStartPixels, options));
    }

    [Fact]
    public void BudgetIsRespected_AndKeptItemsAreStableAcrossFrames()
    {
        const int Nodes = 20_000;
        int[] edges = new int[(Nodes - 1) * 2];
        float[] xy = new float[Nodes * 2];
        for (int i = 0; i < Nodes; i++)
        {
            xy[i * 2] = (i % 200) - 100f;
            xy[(i * 2) + 1] = (i / 200) - 50f;
        }

        for (int i = 0; i < Nodes - 1; i++)
        {
            edges[i * 2] = i;
            edges[(i * 2) + 1] = i + 1;
        }

        (RenderScene scene, NodeStylePalette palette) = Graph(Nodes, edges);
        var options = new PointLinePlanOptions(MaxPoints: 5000, MaxEdges: 4000, MinEdgePixels: 0f);
        var planner = new PointLinePlanner();

        PointLinePlanStats first = planner.Plan(scene, xy, 2, palette, View2D(zoom: 1f, w: 400, h: 400), options);
        float[] firstPoints = planner.Points.Floats.ToArray();
        PointLinePlanStats second = planner.Plan(scene, xy, 2, palette, View2D(zoom: 1f, w: 400, h: 400), options);

        Assert.True(first.PointsEmitted <= 5000);
        Assert.True(first.PointsEmitted >= 4500, $"kept {first.PointsEmitted}");
        Assert.True(first.EdgesEmitted <= 4000);
        Assert.True(first.EdgesEmitted >= 3500, $"kept {first.EdgesEmitted}");
        Assert.Equal(first, second);
        Assert.Equal(firstPoints, planner.Points.Floats.ToArray());
        Assert.True(first.PointKeepRatio < 1f);
        Assert.True(first.PointsDecimated > 0);
    }

    [Fact]
    public void Decimation_KeepsSupersetWhenZoomingToFewerItems()
    {
        // An item kept at a tight budget must also be kept at a looser one (the hash threshold only grows).
        const int Nodes = 10_000;
        float[] xy = new float[Nodes * 2];
        for (int i = 0; i < Nodes; i++)
        {
            xy[i * 2] = (i % 100) - 50f;
            xy[(i * 2) + 1] = (i / 100) - 50f;
        }

        (RenderScene scene, NodeStylePalette palette) = Graph(Nodes, []);
        var planner = new PointLinePlanner();
        _ = planner.Plan(scene, xy, 2, palette, View2D(w: 400, h: 400), new PointLinePlanOptions(MaxPoints: 1000));
        HashSet<float> tight = PointKeys(planner.Points);
        _ = planner.Plan(scene, xy, 2, palette, View2D(w: 400, h: 400), new PointLinePlanOptions(MaxPoints: 3000));
        HashSet<float> loose = PointKeys(planner.Points);

        Assert.True(loose.Count > tight.Count);
        Assert.True(tight.IsSubsetOf(loose));

        static HashSet<float> PointKeys(PointInstanceBuffer buffer)
        {
            var keys = new HashSet<float>();
            ReadOnlySpan<float> f = buffer.Floats;
            for (int i = 0; i < buffer.InstanceCount; i++)
            {
                keys.Add((f[i * 4] * 10_000f) + f[(i * 4) + 1]);
            }

            return keys;
        }
    }

    [Fact]
    public void ParallelPlan_MatchesSerialPlan_AcrossManyChunks()
    {
        const int Nodes = 150_000;
        var rng = new Random(3);
        float[] xyz = new float[Nodes * 3];
        for (int i = 0; i < xyz.Length; i++)
        {
            xyz[i] = (float)((rng.NextDouble() - 0.5) * 400.0);
        }

        int[] edges = new int[300_000 * 2];
        for (int i = 0; i < edges.Length; i++)
        {
            edges[i] = rng.Next(Nodes);
        }

        (RenderScene scene, NodeStylePalette palette) = Graph(Nodes, edges);
        ProjectionView view = ProjectionView.ForCamera3D(new PerspectiveCamera3D(0f, 0f, 500f, 0f, 0f, 0f), 1280, 720);
        var budget = new PointLinePlanOptions(MaxPoints: 40_000, MaxEdges: 60_000);

        var serial = new PointLinePlanner();
        PointLinePlanStats serialStats = serial.Plan(scene, xyz, 3, palette, view, budget with { MaxDegreeOfParallelism = 1 });
        var parallel = new PointLinePlanner();
        PointLinePlanStats parallelStats = parallel.Plan(scene, xyz, 3, palette, view, budget with { MaxDegreeOfParallelism = 0 });

        Assert.Equal(serialStats, parallelStats);
        Assert.True(serialStats.PointsEmitted > 30_000 && serialStats.PointsEmitted <= 40_000, $"{serialStats.PointsEmitted}");
        Assert.True(serialStats.EdgesEmitted <= 60_000 && serialStats.EdgesEmitted > 40_000, $"{serialStats.EdgesEmitted}");
        Assert.True(serial.Points.Floats.SequenceEqual(parallel.Points.Floats));
        Assert.True(serial.Edges.Floats.SequenceEqual(parallel.Edges.Floats));
    }

    [Fact]
    public void ThreeD_PointsBehindCameraAreCulled_ZIsPacked()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(3, [0, 1]);
        float[] xyz = [0f, 0f, 0f, 1f, 1f, 2f, 0f, 0f, 500f];
        var camera = new PerspectiveCamera3D(0f, 0f, 20f, 0f, 0f, 0f);
        ProjectionView view = ProjectionView.ForCamera3D(camera, 800, 600);
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(scene, xyz, 3, palette, view);

        Assert.Equal(2, stats.PointsEmitted);
        Assert.Equal(1, stats.PointsOffscreen);
        Assert.Equal(1, stats.EdgesEmitted);
        Assert.Equal(2f, planner.Points.Floats[PointInstanceBuffer.FloatsPerInstance + 2]);
        Assert.Equal(2f, planner.Edges.Floats[5]);
    }

    [Fact]
    public void ZeroBudgets_EmitNothing()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(2, [0, 1]);
        float[] xy = [-20f, 0f, 20f, 0f];
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(scene, xy, 2, palette, View2D(), new PointLinePlanOptions(MaxPoints: 0, MaxEdges: 0));

        Assert.Equal(0, stats.PointsEmitted);
        Assert.Equal(0, stats.EdgesEmitted);
        Assert.Equal(2, stats.PointsDecimated);
        Assert.Equal(1, stats.EdgesDecimated);
    }

    [Fact]
    public void ReplanningReplacesThePreviousFrame()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(2, [0, 1]);
        var planner = new PointLinePlanner();
        _ = planner.Plan(scene, new float[] { -20f, 0f, 20f, 0f }, 2, palette, View2D());
        _ = planner.Plan(scene, new float[] { -20f, 0f, 20f, 0f }, 2, palette, View2D(zoom: 64f));

        Assert.True(planner.Points.InstanceCount <= 2);
    }

    [Fact]
    public void RejectsBadArguments()
    {
        (RenderScene scene, NodeStylePalette palette) = Graph(2, [0, 1]);
        var planner = new PointLinePlanner();
        ProjectionView view = View2D();

        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Plan(scene, new float[4], 4, palette, view));
        Assert.Throws<ArgumentException>(() => planner.Plan(scene, new float[3], 2, palette, view));
        (RenderScene _, NodeStylePalette wrong) = Graph(5, []);
        Assert.Throws<ArgumentException>(() => planner.Plan(scene, new float[4], 2, wrong, view));
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Plan(scene, new float[4], 2, palette, view, new PointLinePlanOptions(MaxPoints: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Plan(scene, new float[4], 2, palette, view, new PointLinePlanOptions(MinEdgeAlpha: 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.Plan(scene, new float[4], 2, palette, view, new PointLinePlanOptions(MaxDegreeOfParallelism: -1)));
    }

    [Fact]
    public void Options_FollowTheFrameBudgetController()
    {
        var controller = new FrameBudgetController(RenderTiers.Mid, FrameBudgetController.TargetForRefreshRate(60));
        PointLinePlanOptions options = new PointLinePlanOptions().WithBudget(controller);

        Assert.Equal(controller.EdgeBudget, options.MaxEdges);
        Assert.Equal((int)controller.Current().MaxInstances, options.MaxPoints);
    }

    [Fact]
    public void HashIndex_IsStableAndSpreads()
    {
        Assert.Equal(PointLinePlanner.HashIndex(12345), PointLinePlanner.HashIndex(12345));
        int below = 0;
        for (int i = 0; i < 100_000; i++)
        {
            if (PointLinePlanner.HashIndex(i) < uint.MaxValue / 2)
            {
                below++;
            }
        }

        Assert.InRange(below, 48_000, 52_000);
    }

    [Fact]
    public void ReadmeQuickStart_Runs()
    {
        var scene = new RenderScene(nodeCount: 3, edgePairs: new[] { 0, 1, 1, 2 });
        float[] positions = { -50f, 0f, 50f, 0f, 0f, 50f };
        var palette = NodeStylePalette.Build(new NodeStyleTable(3, new NodeStyle(0.8f, 0.9f, 1f, 1f, 3f, 0f)));
        ProjectionView view = ProjectionView.ForCamera2D(new Camera2D(), widthPixels: 1920, heightPixels: 1080);
        var planner = new PointLinePlanner();

        PointLinePlanStats stats = planner.Plan(
            scene, positions, dimensions: 2, palette, view,
            new PointLinePlanOptions(MaxPoints: 2_000_000, MaxEdges: 1_000_000));

        Assert.Equal(3, stats.PointsEmitted);
        Assert.Equal(2, stats.EdgesEmitted);

        var orbit = new OrbitCamera3D();
        orbit.Frame(centerX: 0, centerY: 0, centerZ: 0, radius: 500f);
        orbit.Orbit(deltaXPixels: 120f, deltaYPixels: 40f);
        orbit.Dolly(0.8f);
        ProjectionView view3D = ProjectionView.ForCamera3D(orbit.ToPerspective(), 1920, 1080);
        float[] xyz = { 0f, 0f, 0f, 10f, 0f, 0f, 0f, 10f, 0f };
        Assert.Equal(3, planner.Plan(scene, xyz, dimensions: 3, palette, view3D).PointsEmitted);
    }
}
