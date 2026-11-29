using Cdax.Constellation.Renderer.Core;

namespace Cdax.Constellation.Renderer.Benchmarks;

/// <summary>A reproducible clustered graph: gaussian blobs of points, edges mostly inside a blob, a few between blobs.</summary>
internal sealed class SyntheticGraph
{
    private SyntheticGraph(RenderScene scene, float[] positions, int dimensions, NodeStylePalette palette, float extent)
    {
        Scene = scene;
        Positions = positions;
        Dimensions = dimensions;
        Palette = palette;
        Extent = extent;
    }

    public RenderScene Scene { get; }

    public float[] Positions { get; }

    public int Dimensions { get; }

    public NodeStylePalette Palette { get; }

    /// <summary>Half the side length of the box the blob centres were drawn from.</summary>
    public float Extent { get; }

    public static SyntheticGraph Create(int nodes, int edges, int dimensions, int clusters, float extent, int seed)
    {
        var rng = new Random(seed);
        var centres = new float[clusters * 3];
        for (int c = 0; c < clusters; c++)
        {
            centres[c * 3] = (float)((rng.NextDouble() * 2 - 1) * extent);
            centres[(c * 3) + 1] = (float)((rng.NextDouble() * 2 - 1) * extent);
            centres[(c * 3) + 2] = dimensions == 3 ? (float)((rng.NextDouble() * 2 - 1) * extent) : 0f;
        }

        float spread = extent / MathF.Sqrt(clusters) * 0.35f;
        var positions = new float[nodes * dimensions];
        var clusterOf = new int[nodes];
        for (int n = 0; n < nodes; n++)
        {
            int c = rng.Next(clusters);
            clusterOf[n] = c;
            for (int d = 0; d < dimensions; d++)
            {
                positions[(n * dimensions) + d] = centres[(c * 3) + d] + (Gaussian(rng) * spread);
            }
        }

        // Group node ids by cluster so an edge can pick a partner in the same blob in O(1).
        var byCluster = new List<int>[clusters];
        for (int c = 0; c < clusters; c++)
        {
            byCluster[c] = [];
        }

        for (int n = 0; n < nodes; n++)
        {
            byCluster[clusterOf[n]].Add(n);
        }

        var pairs = new int[edges * 2];
        for (int e = 0; e < edges; e++)
        {
            int a = rng.Next(nodes);
            List<int> same = byCluster[clusterOf[a]];
            int b = rng.NextDouble() < 0.92 ? same[rng.Next(same.Count)] : rng.Next(nodes);
            pairs[e * 2] = a;
            pairs[(e * 2) + 1] = b;
        }

        var palette = NodeStylePalette.Build(new NodeStyleTable(nodes, new NodeStyle(0.8f, 0.9f, 1f, 1f, 2f, 0f)));
        return new SyntheticGraph(new RenderScene(nodes, pairs), positions, dimensions, palette, extent);
    }

    private static float Gaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }
}
