# Module.Constellation

A 2D graph renderer for .NET 11: scene model, camera, level of detail, tile planning, occlusion, frame pacing and icon atlas. It is pure logic with no third-party packages and no graphics API. A backend (for example Vulkan) is a separate provider that drives it.

## Status

Extracted from the Bazaar platform (`Bazaar.Constellation.Rendering`, namespace unchanged for now). The namespace and project names still carry the product name until the owner names the renderer. Providers (Vulkan and others) stay outside this repository.

## Build and test

    dotnet build Module.Constellation.slnx
    dotnet test Module.Constellation.slnx
    dotnet format Module.Constellation.slnx --verify-no-changes

Requires the .NET 11 SDK (see `global.json`).

## Licence

AGPL-3.0-only. See `LICENSE`.
