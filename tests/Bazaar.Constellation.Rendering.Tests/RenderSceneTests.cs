using Bazaar.Constellation.Rendering.Core;

namespace Bazaar.Constellation.Rendering.Tests;

public class RenderSceneTests
{
    [Fact]
    public void Accepts_valid_edges()
    {
        var scene = new RenderScene(3, new[] { 0, 1, 1, 2 });
        Assert.Equal(3, scene.NodeCount);
        Assert.Equal(2, scene.EdgeCount);
    }

    [Fact]
    public void Rejects_odd_edge_lists_out_of_range_endpoints_and_negative_counts()
    {
        Assert.Throws<ArgumentException>(() => new RenderScene(3, new[] { 0, 1, 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RenderScene(3, new[] { 0, 3 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RenderScene(-1, default));
    }
}
