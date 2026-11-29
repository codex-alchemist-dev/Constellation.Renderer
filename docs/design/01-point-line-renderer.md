# 01. Point and line renderer

Status tags: **DECIDED** (owner or repository rule), **PROPOSED** (a recommendation, not yet accepted), **OPEN** (needs an answer), **RESEARCHED** (facts only).

Docs section this implements: the first design document of this repository. Code that follows from it: `PointLinePlanner`, `ProjectionView`, `PointInstanceBuffer`, `EdgeInstanceBuffer`, `OrbitCamera3D` in `src/Cdax.Constellation.Renderer/Core/`, and `bench/`.

## 1. Purpose

**DECIDED (owner, 2026-11-29).** Constellation.Renderer grows into a very large renderer, aimed at the same class of work as Vulkan and DX12 code but specialised: drawing very large numbers of points joined by lines, in 2D and 3D, at interactive frame rates. It is separate from Bazaar's Constellation module, which stays in Bazaar and consumes this library.

This document fixes the architecture that the code in this repository follows, so a backend author, a Bazaar integrator and a contributor read the same picture.

## 2. Scope

In scope: scene model, cameras, culling, level of detail, budgets, instance buffers, frame pacing and benchmarks. All of it is pure C# logic with no native dependency and no graphics API.

Out of scope for this repository for now: the GPU backends (Vulkan lives in Bazaar today), windowing, input, layout algorithms, text. **PROPOSED:** a backend becomes its own package here once the planner contract below has settled.

## 3. Architecture

![Frame pipeline](../assets/pipeline.svg)

**DECIDED.** The core never touches a graphics API. A backend draws what the core hands it.

| Layer | Types | Job |
|---|---|---|
| Model | `RenderScene`, `RenderFrame`, `NodeStyleTable`, `NodeStylePalette` | Topology (index pairs), positions in 2 or 3 floats per node, per-node look. |
| Cameras | `Camera2D`, `PerspectiveCamera3D`, `OrbitCamera3D` | Pan and zoom in 2D. Look-at perspective in 3D, reversed depth, optional infinite far plane. Orbit, pan and dolly control. |
| View | `ProjectionView` | One world-to-clip matrix plus the viewport. Turns both camera kinds into one code path. |
| Plan | `PointLinePlanner`, `PointLinePlanOptions` | Per frame: cull, measure, fade, decimate, pack. |
| Buffers | `PointInstanceBuffer`, `EdgeInstanceBuffer` | Flat float arrays a backend uploads as vertex buffers. |
| Adapter | `IConstellationRenderer` | The boundary to a backend. |
| Scale | `TileTree`, `ViewSelector`, `SpatialGrid`, `HiZPyramid`, `FrameBudgetController` | Whole-region culling, picking, occlusion and adaptive budgets. |

**Why one `ProjectionView` for 2D and 3D.** In 2D the matrix is orthographic with `w = 1`. In 3D it is the perspective matrix. Both give homogeneous clip coordinates, so the same outcode test and the same pixel-length formula serve both. There is no `if (is3D)` in the hot loop except for reading z.

## 4. Instancing and batching

**PROPOSED, and implemented in the buffers.**

- **A point is one instance**, a billboard expanded in the vertex shader. Instance layout: `x, y, z, styleIndex` (4 floats). The style itself (colour, radius, ring) is in a small palette the shader indexes, not repeated per point.
- **A line is one instance**, a screen-space quad expanded in the vertex shader. Instance layout: `x0, y0, z0, x1, y1, z1, alpha` (7 floats). No index buffer and no per-vertex data.
- **Two draw calls per layer**: one for points, one for lines. Because the geometry is generated from instance data, there is nothing to batch by material. Different looks go through the palette and the alpha channel.
- **Flat arrays, reused.** Buffers only grow. A backend uploads `Bytes` directly. Writing is parallel into disjoint ranges, then the count is set once.
- **Camera-relative rendering** for very large worlds is in `CameraRelativeOrigin`: the double-precision origin is subtracted on the CPU so the GPU only sees small floats.

OPEN: instanced quads versus mesh shaders on hardware that has them. The instance layout above does not preclude either.

## 5. Culling and level of detail at scale

![Culling, fade and decimation](../assets/culling.svg)

The planner runs these steps for every frame, in order.

1. **Frustum cull by outcode (DECIDED).** Each endpoint gets six bits, one per clip plane. A point with any bit set is invisible. A segment whose two endpoints share a bit is entirely outside one plane and is rejected. A segment whose endpoints differ is kept, even if it merely crosses a corner. That is conservative: the GPU clips the remainder. A point at or behind the eye is always outside, because the perspective divide flips sign there.
2. **Sub-pixel drop (DECIDED).** An edge whose projected length is under `MinEdgePixels` (1.5) is dropped. It would cover less than a pixel.
3. **Fade (DECIDED).** Edges between `MinEdgePixels` and `EdgeFadeStartPixels` (24) ramp from `MinEdgeAlpha` to full alpha. Dense short edges blend into a haze instead of becoming noise.
4. **Decimation to a budget (DECIDED).** If more items survive than the budget allows, keep those whose index hash is under a threshold. Properties:
   - *Stable.* The hash depends only on the item index, so the same items survive frame after frame. Nothing shimmers while the camera moves.
   - *Monotone.* An item kept at a tight budget is also kept at a looser one. Raising quality only adds items.
   - *Bounded.* The output never exceeds the budget. A hard cap applies after the hash.
5. **Budget source (PROPOSED).** `FrameBudgetController` measures GPU frame time and returns the budgets. `PointLinePlanOptions.WithBudget` copies them in.

**Whole regions first (DECIDED).** `PointLinePlanner` is the brute-force path for a scene that fits in memory as flat arrays: it looks at every item once. For scenes far larger than a frame can touch, the planner is the last stage of the existing tile pipeline, not a replacement for it:

1. `ViewSelector` picks tiles from a `TileTree` (skips off-screen, occluded and too-small tiles, within budgets).
2. `TileDrawPlanner` turns them into draws (`Nodes` or `Splat`, with an edge budget by on-screen size).
3. `TileFramePlanner` packs the leaf draws into the two instance buffers, using the same outcode cull, fade and stable decimation as above.

`PointTileTree` is a data-backed `ITileTree` over points sorted in Morton order (`SpatialOrder`); a tile is a contiguous rank range, found by binary search. Thinned tiles use nested power-of-two stride sampling on the global rank, so a point kept at a tight budget is kept at a looser one, and the cost is only what is drawn. Work per frame is bounded by the draw budget, not by the scene size.

**Lines that cross tiles (DECIDED).** A visible line must never be dropped because its owning tile is off-screen. `PointTileTree` therefore sorts every edge into one of three classes at build time, using a grid whose level is chosen so a cell holds about `LeafCapacity` nodes:

| Class | Rule | How a frame finds it |
|---|---|---|
| Intra | both endpoints in one cell | The cell's node range (edges sorted by low endpoint). |
| Crossing | endpoints in adjacent cells (at most one cell apart on every axis) | Listed once in every cell of its bounding block (at most 4 in 2D, 8 in 3D), so any cell it touches finds it. |
| Spanning | skips at least one whole cell | One short list, tested every frame (sampled by the same stride and examine cap as any tile). Gets one eighth of the edge budget. |

A tile finer than the grid draws its edges through its ancestor cell, so each cell is processed once per frame. A crossing edge can appear in several selected cells; it is drawn only from the lowest-coded cell of its block that is selected, so it appears once. Only tiles that get an edge budget (full-detail leaves) take part; lines of thinned tiles stay with the cluster bundles, as before. With budgets large enough that nothing is thinned, the tile pipeline emits exactly the lines the brute-force planner emits; a test asserts it in 2D and 3D, zoomed in and out, on a scene with short, crossing and spanning lines.

Alternatives weighed: registering every line in every tile its bounding box overlaps (entries grow with line length, so long lines cost thousands of entries and memory) and a spanning list alone (grows with every line that crosses a cell border, here about a third of all lines). The hybrid keeps entries to at most 2^d per short line and the always-tested list to the few long ones. **OPEN:** the stride sample of the spanning list is taken before the view cull, so a zoomed-in frame spends part of that slice on lines that are off-screen; a spatial index over spanning lines would fix it.

**Parallelism (DECIDED).** Work is cut into fixed chunks of 32,768 items. Each chunk is processed independently, and outputs are joined in chunk order by a prefix sum. The result is identical for one thread or many. Tests assert this.

## 6. Backends

**PROPOSED.** A backend implements `IConstellationRenderer`. It owns the swap chain and the device, calls the planner each frame, uploads the two buffers and issues two instanced draws.

| Backend | Status | Notes |
|---|---|---|
| Vulkan | exists in Bazaar (`Bazaar.Client.Constellation.Rendering`) | Moves here once the planner contract is stable. |
| Skia (via Avalonia) | exists in Bazaar | Fallback for machines without a usable GPU path. Draws the same instance data. |
| D3D12, Metal | OPEN | Not started. Same two-draw model applies. |
| Headless | `RenderSurfaceKind.Headless` | For tests and the benchmark tool. |

## 7. Benchmarks

**RESEARCHED (measured, 2026-11-29).** The table below measures the brute-force `PointLinePlanner` only, not the tile pipeline. `bench/Cdax.Constellation.Renderer.Benchmarks` generates a clustered graph and times `Plan` only: no GPU, no upload. Measured in the build container (4 logical cores, .NET 11.0.0, Linux x64):

| Case | Points | Edges | ms per frame | Million items per second |
|---|---:|---:|---:|---:|
| 2D, full view | 1,000,000 | 3,000,000 | 62 | 64 |
| 2D, zoomed 8x | 1,000,000 | 3,000,000 | 47 | 85 |
| 3D, orbit | 1,000,000 | 3,000,000 | 56 | 71 |
| 2D, full view | 5,000,000 | 15,000,000 | 318 | 63 |

These are a baseline, not a claim of being finished. The single-thread figure before parallelism was about 24 million items per second. The loop is memory-bound: every edge reads two random node positions. Levers, in order of expected gain:

1. Tile-level culling (section 5): implemented as `TileFramePlanner` and measured above up to 10M points.
2. Temporal coherence: reuse last frame's visible set when the camera moved a little.
3. Morton order: implemented as `SpatialOrder` and used by `PointTileTree`; its effect on the brute-force path is not yet measured.
4. SIMD outcodes over four items at a time.

Each lever must show its gain in this table before it is kept. **OPEN:** a GPU-side culling path (compute shader) once a backend lives here.

### Tile pipeline (`ViewSelector` then `TileDrawPlanner` then `TileFramePlanner`)

**RESEARCHED (measured, 2026-11-29).** `dotnet run -c Release -f net11.0 --project bench/Cdax.Constellation.Renderer.Benchmarks -- tiles 1000000 5000000 10000000`. Clustered 2D graph, edges = 3x nodes, budget 2M node instances and 1M edges, 4 cores, .NET 11. A frame is select, price and pack; the tree is built once.

| Nodes | Edges | Build (s) | View | ms per frame | Points drawn | Lines drawn |
|---:|---:|---:|---|---:|---:|---:|
| 1,000,000 | 3,000,000 | 1.0 | full | 74 | 227,939 | 713,822 |
| 1,000,000 | 3,000,000 | 1.0 | zoom 8x | 15 | 44,261 | 239,897 |
| 1,000,000 | 3,000,000 | 1.0 | zoom 64x | 8 | 149 | 57,062 |
| 5,000,000 | 15,000,000 | 4.5 | full | 56 | 343,815 | 802,510 |
| 5,000,000 | 15,000,000 | 4.5 | zoom 8x | 36 | 177,178 | 629,346 |
| 5,000,000 | 15,000,000 | 4.5 | zoom 64x | 18 | 842 | 78,718 |
| 10,000,000 | 30,000,000 | 11.4 | full | 87 | 67,058 | 349,168 |
| 10,000,000 | 30,000,000 | 11.4 | zoom 8x | 91 | 398,801 | 749,150 |
| 10,000,000 | 30,000,000 | 11.4 | zoom 64x | 28 | 885 | 77,622 |

Frame time no longer grows with the scene: 10M nodes costs about what 1M does, where the brute-force path would take roughly 640 ms (extrapolated from its 63 million items per second, not measured at this size). It is also not yet 16 ms; the first lever is the tile selection and the per-cell edge pass, then SIMD. 100M nodes was not run: the container has 15 GB of RAM and the build sorts several arrays of that size. **OPEN:** a streaming or out-of-core build for 100M.

## 8. Day-zero support

**DECIDED (owner, 2026-11-29).** The library and tests target `net10.0` (LTS) and `net11.0` (current) at the same time. CI also runs the tests on the .NET 12 preview as an advisory job that may fail without blocking. No code path exists for any older runtime. No third-party package is used by the library. The test project uses xUnit v3 only.

## 9. Quality gates

- Release build, all tests on both frameworks and `dotnet format --verify-no-changes` before every push.
- Every behaviour change ships with a test. The planner has tests for culling, fading, budgets, stability, monotonic decimation and serial-versus-parallel equality.
- Warnings are errors. No obsolete APIs.

## 10. Open questions

1. When does the Vulkan backend move from Bazaar into this repository, and under which package ID?
2. Is a native (C++ or Rust) fast path acceptable for the hot loop, or does the library stay pure C#? **DECIDED for now:** pure C#.
3. Line joins and caps, anti-aliasing mode, and thick-line geometry: instanced quads are assumed. A measured comparison with other approaches is needed.
4. Label and icon rendering at this scale (the existing `IconAtlas` and `NodeLodPolicy` cover 2D; 3D is open).
