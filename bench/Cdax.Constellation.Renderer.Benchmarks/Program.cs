using System.Diagnostics;
using Cdax.Constellation.Renderer.Benchmarks;
using Cdax.Constellation.Renderer.Core;

// Usage:
//   dotnet run -c Release --project bench/Cdax.Constellation.Renderer.Benchmarks            run the throughput table
//   dotnet run -c Release --project bench/Cdax.Constellation.Renderer.Benchmarks -- svg <dir>   write the README sample pictures
if (args.Length >= 2 && args[0] == "svg")
{
    WriteSamples(args[1]);
    return 0;
}

Console.WriteLine($"Cdax.Constellation.Renderer planner benchmark  |  {Environment.Version}  |  {Environment.ProcessorCount} logical cores  |  {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
Console.WriteLine("One thread. Times are the mean of the measured frames after a warm-up. Allocation after frame 1 is zero by design.");
Console.WriteLine();
Console.WriteLine($"{"case",-34} {"points",10} {"edges",11} {"ms/frame",10} {"Mitems/s",10}  kept points / edges");

Run("2D  1M points, 3M edges, full view", 1_000_000, 3_000_000, 2, 400, 8000f, ZoomFull, reps: 5);
Run("2D  1M points, 3M edges, zoomed 8x", 1_000_000, 3_000_000, 2, 400, 8000f, ZoomIn, reps: 5);
Run("3D  1M points, 3M edges, orbit", 1_000_000, 3_000_000, 3, 400, 8000f, Orbit, reps: 5);
Run("2D  5M points, 15M edges, full view", 5_000_000, 15_000_000, 2, 1000, 20000f, ZoomFull, reps: 3);
return 0;

static ProjectionView ZoomFull(SyntheticGraph g)
{
    var camera = new Camera2D();
    camera.ZoomAt(0f, 0f, 1920, 1080, 1080f / (g.Extent * 2.4f));
    camera.CenterOn(0f, 0f);
    return ProjectionView.ForCamera2D(camera, 1920, 1080);
}

static ProjectionView ZoomIn(SyntheticGraph g)
{
    var camera = new Camera2D();
    camera.ZoomAt(0f, 0f, 1920, 1080, 8f * 1080f / (g.Extent * 2.4f));
    camera.CenterOn(g.Extent * 0.2f, g.Extent * 0.1f);
    return ProjectionView.ForCamera2D(camera, 1920, 1080);
}

static ProjectionView Orbit(SyntheticGraph g)
{
    var camera = new OrbitCamera3D();
    camera.Frame(0f, 0f, 0f, g.Extent * 1.3f);
    camera.Orbit(160f, 60f);
    return ProjectionView.ForCamera3D(camera.ToPerspective(), 1920, 1080);
}

static void Run(string name, int nodes, int edges, int dims, int clusters, float extent, Func<SyntheticGraph, ProjectionView> viewFor, int reps)
{
    SyntheticGraph g = SyntheticGraph.Create(nodes, edges, dims, clusters, extent, seed: 7);
    ProjectionView view = viewFor(g);
    var planner = new PointLinePlanner();
    var options = new PointLinePlanOptions(MaxPoints: 2_000_000, MaxEdges: 1_000_000);
    PointLinePlanStats stats = planner.Plan(g.Scene, g.Positions, dims, g.Palette, view, options);
    double total = 0;
    for (int i = 0; i < reps; i++)
    {
        long t0 = Stopwatch.GetTimestamp();
        stats = planner.Plan(g.Scene, g.Positions, dims, g.Palette, view, options);
        total += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    double ms = total / reps;
    double throughput = (nodes + edges) / ms / 1000.0;
    Console.WriteLine($"{name,-34} {nodes,10:N0} {edges,11:N0} {ms,10:F1} {throughput,10:F0}  {stats.PointsEmitted:N0} / {stats.EdgesEmitted:N0}");
}

static void WriteSamples(string directory)
{
    Directory.CreateDirectory(directory);
    var planner = new PointLinePlanner();

    SyntheticGraph flat = SyntheticGraph.Create(4_000, 6_500, 2, 12, 900f, seed: 11);
    var camera = new Camera2D();
    camera.ZoomAt(0f, 0f, 960, 540, 540f / (flat.Extent * 2.3f));
    camera.CenterOn(0f, 0f);
    ProjectionView view2D = ProjectionView.ForCamera2D(camera, 960, 540);
    _ = planner.Plan(flat.Scene, flat.Positions, 2, flat.Palette, view2D, new PointLinePlanOptions(MaxPoints: 3000, MaxEdges: 4500));
    SvgSample.Write(Path.Combine(directory, "sample-2d.svg"), flat, view2D, planner, "A 2D graph of clustered points joined by lines, as the planner emits it");

    SyntheticGraph deep = SyntheticGraph.Create(4_000, 6_500, 3, 12, 900f, seed: 11);
    var orbit = new OrbitCamera3D();
    orbit.Frame(0f, 0f, 0f, 1250f);
    orbit.Orbit(150f, 70f);
    ProjectionView view3D = ProjectionView.ForCamera3D(orbit.ToPerspective(), 960, 540);
    _ = planner.Plan(deep.Scene, deep.Positions, 3, deep.Palette, view3D, new PointLinePlanOptions(MaxPoints: 3000, MaxEdges: 4500));
    SvgSample.Write(Path.Combine(directory, "sample-3d.svg"), deep, view3D, planner, "The same kind of graph in 3D under a perspective camera");
}
