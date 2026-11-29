# Constellation.Renderer

A 2D graph renderer for .NET 11: scene model, camera, level of detail, tile planning, occlusion, frame pacing and icon atlas. It is pure logic with no third-party packages and no graphics API. A backend (for example Vulkan) is a separate provider that drives it.

## Status

Namespace: `Cdax.Constellation.Renderer` (core types under `Cdax.Constellation.Renderer.Core`). The core is pure logic with no third-party packages. Providers (for example Vulkan) live outside this repository.

## Build and test

    dotnet build Constellation.Renderer.slnx
    dotnet test Constellation.Renderer.slnx
    dotnet format Constellation.Renderer.slnx --verify-no-changes

Requires the .NET 11 SDK (see `global.json`).

## Licence

AGPL-3.0-only. See `LICENSE`.
