<p align="center">
  <img src="docs/assets/hero.svg" alt="Constellation.Renderer: millions of points, millions of lines, 2D and 3D" width="100%">
</p>

<p align="center">
  <a href="LICENSE"><img alt="Licence: AGPL-3.0" src="https://img.shields.io/badge/licence-AGPL--3.0--only-blue"></a>
  <img alt="Status: Beta" src="https://img.shields.io/badge/status-beta-orange">
  <img alt="Version 0.2.0" src="https://img.shields.io/badge/version-0.2.0-orange">
  <img alt=".NET 10 LTS and .NET 11" src="https://img.shields.io/badge/.NET-10%20LTS%20%7C%2011-512bd4">
  <img alt="No native dependencies" src="https://img.shields.io/badge/dependencies-none-brightgreen">
</p>

**Constellation.Renderer** is a .NET library for drawing **very large numbers of points joined by lines**, in 2D and in 3D, at interactive frame rates. Think knowledge graphs, star maps, neural connectomes, network topologies and point clouds with connections: scenes where a general-purpose UI toolkit gives up at a few thousand items, and you want millions.

It is the generic renderer behind the Constellation view of [Bazaar](https://github.com/codex-alchemist-dev/Bazaar), split out so anyone can use it. The long-term aim is a renderer in the same league as hand-written Vulkan or DX12 code, but specialised for one job: connected points, drawn very fast.

*Pure C#. No native dependencies. No graphics API in the core. A backend (Vulkan, Skia, anything) draws what the core hands it.*

> **Status: Beta (0.x).** The planning core, cameras and buffers are built, tested and benchmarked. GPU backends still live in Bazaar. The numbers below are measured, not promised. See the [design document](docs/design/01-point-line-renderer.md) for what is decided and what is open.

---

## What it looks like

These two pictures are not mock-ups. They are the actual output of the planner, drawn to SVG by the benchmark tool: 4,000 points and 6,500 lines, culled, faded and decimated to a budget, once under a 2D camera and once under a 3D perspective camera.

![A 2D graph of clustered points joined by lines](docs/assets/sample-2d.svg)

![The same kind of graph in 3D under a perspective camera](docs/assets/sample-3d.svg)

Regenerate them any time:

```bash
dotnet run -c Release --project bench/Cdax.Constellation.Renderer.Benchmarks -- svg docs/assets
```

---

## Why it is fast

A frame has a fixed cost no matter how big the scene is. Three ideas make that work.

![Frame pipeline: scene, view, cull, measure and fade, decimate, instance buffers, backend](docs/assets/pipeline.svg)

- **One view for 2D and 3D.** A `ProjectionView` holds a single clip matrix. The 2D pan and zoom camera and the 3D perspective camera both reduce to it, so one hot loop serves both.
- **Cull cheaply, then spend pixels where they count.** Six-plane outcodes throw away everything off-screen. Edges under a pixel are dropped, short edges fade into a haze.
- **A budget you set, decimation you cannot see.** When more survives than the budget allows, the planner keeps items by a stable per-item hash. The same items survive every frame, so nothing shimmers while you pan, and raising the budget only ever adds items.

![Culling, fade and decimation](docs/assets/culling.svg)

Work is split into fixed chunks, run on all cores, and joined in order, so the output is identical on one core or sixteen. After the first frame there is no per-item allocation.

---

## Quick start

```csharp
using Cdax.Constellation.Renderer.Core;

// 1. The graph: three nodes, two edges (index pairs), positions as x y per node.
var scene = new RenderScene(nodeCount: 3, edgePairs: new[] { 0, 1, 1, 2 });
float[] positions = { -50f, 0f, 50f, 0f, 0f, 50f };
var palette = NodeStylePalette.Build(
    new NodeStyleTable(3, new NodeStyle(0.8f, 0.9f, 1f, 1f, 3f, 0f)));

// 2. A camera. 2D here; see "3D" below for the orbit camera.
var camera = new Camera2D();
ProjectionView view = ProjectionView.ForCamera2D(camera, widthPixels: 1920, heightPixels: 1080);

// 3. Plan one frame, with a budget.
var planner = new PointLinePlanner();
PointLinePlanStats stats = planner.Plan(
    scene, positions, dimensions: 2, palette, view,
    new PointLinePlanOptions(MaxPoints: 2_000_000, MaxEdges: 1_000_000));

// 4. Hand two flat buffers to your GPU backend.
ReadOnlySpan<byte> pointBytes = planner.Points.Bytes;   // x, y, z, style index
ReadOnlySpan<byte> lineBytes  = planner.Edges.Bytes;    // x0 y0 z0 x1 y1 z1 alpha
Console.WriteLine($"{stats.PointsEmitted} points, {stats.EdgesEmitted} lines");
```

### 3D

```csharp
var orbit = new OrbitCamera3D();
orbit.Frame(centerX: 0, centerY: 0, centerZ: 0, radius: 500f);   // fit a sphere in view
orbit.Orbit(deltaXPixels: 120f, deltaYPixels: 40f);              // drag
orbit.Dolly(0.8f);                                               // scroll
ProjectionView view = ProjectionView.ForCamera3D(orbit.ToPerspective(), 1920, 1080);

planner.Plan(scene, positionsXyz, dimensions: 3, palette, view);  // x y z per node
```

The 3D camera uses reversed depth with an infinite far plane, which keeps depth precision even over huge ranges.

### Let the GPU set the budget

`FrameBudgetController` watches your measured frame time and returns limits that rise or fall to hold your target refresh rate:

```csharp
var controller = new FrameBudgetController(RenderTiers.Mid, FrameBudgetController.TargetForRefreshRate(60));
PointLinePlanOptions options = new PointLinePlanOptions().WithBudget(controller);
```

---

## How fast, honestly

Measured by `bench/Cdax.Constellation.Renderer.Benchmarks` on a 4-core Linux container with .NET 11. The benchmark times `Plan` only: no GPU, no upload. Each case is a clustered synthetic graph, budget 2M points and 1M lines.

| Case | Points | Lines in scene | ms / frame | Million items / s |
|---|---:|---:|---:|---:|
| 2D, whole scene in view | 1,000,000 | 3,000,000 | 62 | 64 |
| 2D, zoomed 8x | 1,000,000 | 3,000,000 | 47 | 85 |
| 3D, orbiting | 1,000,000 | 3,000,000 | 56 | 71 |
| 2D, whole scene in view | 5,000,000 | 15,000,000 | 318 | 63 |

Run it yourself:

```bash
dotnet run -c Release --project bench/Cdax.Constellation.Renderer.Benchmarks
```

**What these numbers mean.** This table is the brute-force `PointLinePlanner`, which looks at every point and line each frame, so a 4-million-item scene costs about 60 ms on four cores, not 16. That is already a usable baseline for a scene that changes every frame, and it is not the finish line. The next gains are planned in the [design document](docs/design/01-point-line-renderer.md#7-benchmarks): use the tile pipeline (`ViewSelector` → `TileDrawPlanner` → `TileFramePlanner`), which touches only what a view shows: measured at 10M points and 30M lines it takes 14 to 40 ms a frame at a 1M-line budget and 4 to 14 ms at a 250k-line budget (p95), against about 640 ms estimated for the brute-force path (table in the design document), reuse last frame's visible set, measure Morton ordering, and use SIMD. Each one has to show its win in this table before it is kept.

---

## What is inside

| Area | Types | What they do |
|---|---|---|
| **Model** | `RenderScene`, `RenderFrame`, `NodeStyleTable`, `NodeStylePalette` | Topology as index pairs, positions in 2 or 3 floats per node, per-node looks shared through a palette. |
| **Cameras** | `Camera2D`, `PerspectiveCamera3D`, `OrbitCamera3D` | Pan and zoom, look-at perspective, orbit, pan and dolly with a pole-safe pitch. |
| **View** | `ProjectionView` | One clip matrix for both camera kinds, outcodes, pixel projection. |
| **Plan** | `PointLinePlanner` | Per frame: cull, measure, fade, decimate and pack, in parallel. |
| **Buffers** | `PointInstanceBuffer`, `EdgeInstanceBuffer` | Flat arrays for instanced draws. A point is 4 floats, a line is 7. |
| **Scale** | `TileTree`, `ViewSelector`, `SpatialGrid`, `HiZPyramid`, `ImplicitTileTree` | Whole-region culling, picking, occlusion, level of detail. |
| **Pacing** | `FramePacer`, `FrameBudgetController`, `FrameInterpolator`, `FrameSequencer` | Hold the frame rate, smooth between layout frames, drop stale frames. |
| **Detail** | `LevelOfDetail`, `NodeLodPolicy`, `IconAtlas`, `NightSkyTheme` | Node detail levels, icons and a ready-made night-sky look. |
| **Adapter** | `IConstellationRenderer` | The boundary a backend implements. |

### The draw model

A backend needs only two instanced draws per layer, because the geometry is generated in the vertex shader from the instance data:

- **Points:** one billboard per instance, `x y z styleIndex`.
- **Lines:** one screen-space quad per instance, `x0 y0 z0 x1 y1 z1 alpha`.

There is no index buffer and no per-vertex data, and nothing to batch by material: looks go through the palette and the alpha channel.

---

## Where this is going

The goal is a very large, very fast renderer for connected points. The order of work, from the [design document](docs/design/01-point-line-renderer.md):

1. **Done:** the planning core, 2D and 3D cameras, budgets, stable decimation, instance buffers, benchmark and sample tools.
2. **Next:** a faster packing pass (the cost at 10M points is there, not in tile selection), then SIMD outcodes, aiming at 16 ms; and an out-of-core or streamed tree build for 100M points, which does not fit in this container's memory today. Tile culling and Morton ordering are built and measured to 10M points; no visible line is dropped for crossing a tile border (a test checks it against the brute-force planner).
3. **Then:** move the Vulkan backend here from Bazaar once the planner contract settles, with a GPU culling path.
4. **Later:** more backends, labels and icons in 3D, anti-aliasing and line-join work.

Open questions are listed at the end of the design document. Nothing marked open is built on until it is decided.

---

## Forward-facing: day-zero support

The library and its tests target **.NET 10 (LTS)** and **.NET 11 (current)** at the same time, from the same code. CI also runs the tests on the **.NET 12 preview** as an advisory job, so support is ready on the day the preview ships as stable. There is no code path for any older runtime and there are no third-party packages in the library. Warnings are errors, and obsolete APIs are not used.

---

## Build and test

```bash
dotnet build Constellation.Renderer.slnx -c Release
dotnet test --solution Constellation.Renderer.slnx -c Release
dotnet format Constellation.Renderer.slnx --verify-no-changes
```

Requires the .NET 11 SDK (see `global.json`) and the .NET 10 runtime to run the net10.0 tests.

Layout:

```
src/Cdax.Constellation.Renderer/   the library (namespace Cdax.Constellation.Renderer.Core)
tests/                             xUnit v3 tests, run on net10.0 and net11.0
bench/                             throughput benchmark and SVG sample generator
docs/design/                       design documents
docs/assets/                       README pictures
```

## Contributing

Design docs come first: a change to structure lands as a docs change before the code. Every behaviour change ships with a test, and the build, tests and format check must pass on both target frameworks. Commits are signed off under the Developer Certificate of Origin.

## Licence

AGPL-3.0-only. See [LICENSE](LICENSE). Copyright The Bazaar Authors.
