using Cdax.Constellation.Renderer.Core;
using Xunit;

namespace Cdax.Constellation.Renderer.Tests;

public sealed class PointTileTreeTests
{
    private const int _points = 20_000;
    private const int _edges = 30_000;

    private static (RenderScene Scene, float[] Positions) RandomScene(int seed, int dimensions, int nodes, int edges)
    {
        var rng = new Random(seed);
        var positions = new float[nodes * dimensions];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * 1000.0);
        }

        var pairs = new int[edges * 2];
        for (int i = 0; i < pairs.Length; i++)
        {
            pairs[i] = rng.Next(nodes);
        }

        return (new RenderScene(nodes, pairs), positions);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Root_RangeCoversAllNodes(int dimensions)
    {
        (RenderScene scene, float[] positions) = RandomScene(100 + dimensions, dimensions, _points, _edges);
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions);

        Assert.Equal((0, _points), tree.NodeRange(TileKey.Root));
        Assert.Equal(dimensions == 3 ? SpatialOrder.Bits3D : SpatialOrder.Bits2D, tree.MaxLevel);
        Assert.Equal(dimensions, tree.Dimensions);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Children_PartitionTheParentRangeDownSeveralLevels(int dimensions)
    {
        (RenderScene scene, float[] positions) = RandomScene(200 + dimensions, dimensions, _points, _edges);
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions);

        AssertPartition(tree, TileKey.Root, 4);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Nodes_LieInsideTheirTileBounds(int dimensions)
    {
        (RenderScene scene, float[] positions) = RandomScene(300 + dimensions, dimensions, _points, _edges);
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions);

        AssertNodesInside(tree, TileKey.Root, 3);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Edges_RemapToTheSameOriginalPairs(int dimensions)
    {
        (RenderScene scene, float[] positions) = RandomScene(400 + dimensions, dimensions, _points, _edges);
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions);

        ReadOnlySpan<int> input = scene.EdgePairs.Span;
        var expected = new List<(int, int)>();
        for (int e = 0; e < scene.EdgeCount; e++)
        {
            expected.Add((Math.Min(input[2 * e], input[(2 * e) + 1]), Math.Max(input[2 * e], input[(2 * e) + 1])));
        }

        expected.Sort();

        ReadOnlySpan<int> sorted = tree.Scene.EdgePairs.Span;
        ReadOnlySpan<int> originalIndex = tree.OriginalIndex.Span;
        ReadOnlySpan<int> originalEdge = tree.OriginalEdgeIndex.Span;
        var actual = new List<(int, int)>();
        for (int e = 0; e < tree.Scene.EdgeCount; e++)
        {
            int low = sorted[2 * e];
            int high = sorted[(2 * e) + 1];
            Assert.True(low <= high);
            if (e > 0 && e != tree.IntraEdgeCount && e != tree.IntraEdgeCount + tree.CrossingEdgeCount)
            {
                int prevLow = sorted[2 * (e - 1)];
                int prevHigh = sorted[(2 * (e - 1)) + 1];
                Assert.True((prevLow, prevHigh).CompareTo((low, high)) <= 0, "Edges must be sorted by (low, high) within each class.");
            }

            int a = originalIndex[low];
            int b = originalIndex[high];
            actual.Add((Math.Min(a, b), Math.Max(a, b)));

            // The sorted slot must hold the same original edge it came from.
            int original = originalEdge[e];
            Assert.Equal((Math.Min(input[2 * original], input[(2 * original) + 1]), Math.Max(input[2 * original], input[(2 * original) + 1])), (Math.Min(a, b), Math.Max(a, b)));
        }

        actual.Sort();
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void EdgeRanges_PartitionTheEdgesAndFollowLowRank(int dimensions)
    {
        (RenderScene scene, float[] positions) = RandomScene(500 + dimensions, dimensions, _points, _edges);
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions);

        Span<TileKey> children = stackalloc TileKey[8];
        int n = tree.GetChildren(TileKey.Root, children);
        int sum = 0;
        ReadOnlySpan<int> pairs = tree.Scene.EdgePairs.Span;
        for (int i = 0; i < n; i++)
        {
            (int start, int count) = tree.EdgeRange(children[i]);
            (int nodeStart, int nodeCount) = tree.NodeRange(children[i]);
            Assert.Equal(sum, start);
            sum += count;
            for (int e = start; e < start + count; e++)
            {
                Assert.InRange(pairs[2 * e], nodeStart, nodeStart + nodeCount - 1);
            }
        }

        Assert.Equal(tree.IntraEdgeCount, sum);
        Assert.Equal((0, tree.IntraEdgeCount), tree.EdgeRange(TileKey.Root));
        Assert.Equal(scene.EdgeCount, tree.IntraEdgeCount + tree.CrossingEdgeCount + tree.SpanningEdgeCount);
    }

    [Fact]
    public void GetInfo_LeafFollowsLeafCapacity()
    {
        (RenderScene scene, float[] positions) = RandomScene(600, 3, _points, _edges);

        PointTileTree big = PointTileTree.Build(scene, positions, 3, leafCapacity: _points);
        Assert.True(big.GetInfo(TileKey.Root).IsLeaf);

        PointTileTree small = PointTileTree.Build(scene, positions, 3, leafCapacity: 4096);
        TileInfo root = small.GetInfo(TileKey.Root);
        Assert.False(root.IsLeaf);
        Assert.Equal(_points, root.NodeCount);
        Assert.Equal(256, root.SampleCount);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void AllPointsIdentical_ChainDownToMaxLevelIsLeaf(int dimensions)
    {
        const int count = 1000;
        var positions = new float[count * dimensions];
        Array.Fill(positions, 5f);
        var scene = new RenderScene(count, Array.Empty<int>());
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions, leafCapacity: 10);

        Assert.True(tree.RootBounds.MaxX > tree.RootBounds.MinX);
        Assert.True(tree.RootBounds.MaxY > tree.RootBounds.MinY);
        Assert.Equal((0, count), tree.NodeRange(TileKey.Root));

        Span<TileKey> kids = stackalloc TileKey[8];
        TileKey key = TileKey.Root;
        while (!tree.GetInfo(key).IsLeaf)
        {
            Assert.Equal(1, tree.GetChildren(key, kids));
            key = kids[0];
        }

        Assert.Equal(tree.MaxLevel, key.Level);
        Assert.Equal(count, tree.GetInfo(key).NodeCount);
        Assert.Equal(0, tree.GetChildren(key, kids));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void EmptyScene_HasNoNodesAndNoChildren(int dimensions)
    {
        var scene = new RenderScene(0, ReadOnlyMemory<int>.Empty);
        PointTileTree tree = PointTileTree.Build(scene, ReadOnlySpan<float>.Empty, dimensions);

        TileInfo root = tree.GetInfo(TileKey.Root);
        Assert.Equal(0, root.NodeCount);
        Assert.Equal(0, root.SampleCount);
        Assert.True(root.IsLeaf);
        Assert.Equal((0, 0), tree.NodeRange(TileKey.Root));
        Assert.Equal((0, 0), tree.EdgeRange(TileKey.Root));
        Assert.True(tree.RootBounds.MaxX > tree.RootBounds.MinX);

        Span<TileKey> kids = stackalloc TileKey[8];
        Assert.Equal(0, tree.GetChildren(TileKey.Root, kids));
    }

    [Fact]
    public void Build_RejectsWrongPositionLength()
    {
        var scene = new RenderScene(3, Array.Empty<int>());
        var positions = new float[8];
        Assert.Throws<ArgumentException>(() => PointTileTree.Build(scene, positions, 3));
    }

    [Fact]
    public void NodeRange_RejectsBadKeys()
    {
        (RenderScene scene, float[] positions) = RandomScene(700, 2, 100, 0);
        PointTileTree tree = PointTileTree.Build(scene, positions, 2);

        Assert.Throws<ArgumentOutOfRangeException>(() => tree.NodeRange(new TileKey(tree.MaxLevel + 1, 0, 0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.NodeRange(new TileKey(-1, 0, 0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.NodeRange(new TileKey(1, 2, 0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.NodeRange(new TileKey(1, 0, 0, 1)));
    }

    [Fact]
    public void GetChildren_RejectsSmallDestination()
    {
        (RenderScene scene, float[] positions) = RandomScene(800, 3, 100, 0);
        PointTileTree tree = PointTileTree.Build(scene, positions, 3);
        var small = new TileKey[4];
        Assert.Throws<ArgumentException>(() => tree.GetChildren(TileKey.Root, small));
    }

    [Fact]
    public void ViewSelector_DrivesA2DTreeWithinTheDefaultCap()
    {
        (RenderScene scene, float[] positions) = RandomScene(900, 2, 50_000, 0);
        PointTileTree tree = PointTileTree.Build(scene, positions, 2);

        ViewSelection selection = ViewSelector.Select(tree, new OrthoView(new Camera2D(), 800, 600));

        Assert.True(selection.TotalInstances > 0);
        Assert.True(selection.TotalInstances <= new ViewSelectorOptions().MaxInstances);
    }

    private static void AssertPartition(PointTileTree tree, TileKey key, int depthLeft)
    {
        (int start, int count) = tree.NodeRange(key);
        Span<TileKey> kids = stackalloc TileKey[8];
        int n = tree.GetChildren(key, kids);
        if (count == 0)
        {
            Assert.Equal(0, n);
            return;
        }

        int cursor = start;
        for (int i = 0; i < n; i++)
        {
            (int childStart, int childCount) = tree.NodeRange(kids[i]);
            Assert.Equal(key.Level + 1, kids[i].Level);
            Assert.True(childCount > 0);
            Assert.Equal(cursor, childStart);
            cursor += childCount;
        }

        Assert.Equal(start + count, cursor);
        if (depthLeft > 0)
        {
            for (int i = 0; i < n; i++)
            {
                AssertPartition(tree, kids[i], depthLeft - 1);
            }
        }
    }

    private static void AssertNodesInside(PointTileTree tree, TileKey key, int depthLeft)
    {
        TileInfo info = tree.GetInfo(key);
        TileBounds b = info.Bounds;
        float[] mins = [b.MinX, b.MinY, b.MinZ];
        float[] maxs = [b.MaxX, b.MaxY, b.MaxZ];
        TileBounds root = tree.RootBounds;
        float tolerance = 1e-4f * (root.MaxX - root.MinX);
        (int start, int count) = tree.NodeRange(key);
        ReadOnlySpan<float> positions = tree.Positions.Span;
        int dims = tree.Dimensions;
        for (int i = start; i < start + count; i++)
        {
            for (int a = 0; a < dims; a++)
            {
                float v = positions[(i * dims) + a];
                Assert.True(v >= mins[a] - tolerance && v <= maxs[a] + tolerance, $"node {i} axis {a} value {v} outside [{mins[a]}, {maxs[a]}]");
            }
        }

        if (depthLeft > 0)
        {
            Span<TileKey> kids = stackalloc TileKey[8];
            int n = tree.GetChildren(key, kids);
            for (int i = 0; i < n; i++)
            {
                AssertNodesInside(tree, kids[i], depthLeft - 1);
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void EdgeClasses_AreConsistentWithTheGrid(int dimensions)
    {
        (RenderScene scene, float[] positions) = RandomScene(700 + dimensions, dimensions, _points, _edges);
        PointTileTree tree = PointTileTree.Build(scene, positions, dimensions, leafCapacity: 256);
        Assert.True(tree.GridLevel > 0);
        Assert.True(tree.CrossingEdgeCount > 0);
        Assert.True(tree.SpanningEdgeCount > 0);

        ReadOnlySpan<int> pairs = tree.Scene.EdgePairs.Span;
        ReadOnlySpan<ulong> codes = tree.SortedCodes.Span;
        Span<ulong> block = stackalloc ulong[8];

        int gridShift = dimensions * (tree.MaxLevel - tree.GridLevel);
        for (int e = 0; e < tree.IntraEdgeCount; e++)
        {
            Assert.Equal(codes[pairs[2 * e]] >> gridShift, codes[pairs[(2 * e) + 1]] >> gridShift);
        }

        // Entries: sorted by key, one per block cell of each non-intra edge, filed at the finest level where the endpoints
        // share or neighbour a cell. Crossing edges sit at the grid level, spanning edges above it.
        ReadOnlySpan<ulong> keys = tree.EntryKeys;
        ReadOnlySpan<int> entryEdges = tree.EntryEdges;
        var listed = new Dictionary<int, (int Level, int Times)>();
        for (int i = 0; i < keys.Length; i++)
        {
            if (i > 0)
            {
                Assert.True(keys[i - 1] <= keys[i]);
            }

            int edge = entryEdges[i];
            int level = PointTileTree.LevelOfKey(keys[i]);
            Assert.True(edge >= tree.IntraEdgeCount);
            Assert.InRange(level, 0, tree.GridLevel);
            Assert.Equal(edge < tree.IntraEdgeCount + tree.CrossingEdgeCount, level == tree.GridLevel);
            listed.TryGetValue(edge, out (int Level, int Times) have);
            Assert.True(have.Times == 0 || have.Level == level);
            listed[edge] = (level, have.Times + 1);
        }

        Assert.Equal(tree.Scene.EdgeCount - tree.IntraEdgeCount, listed.Count);
        foreach ((int edge, (int level, int times)) in listed)
        {
            int n = tree.BlockCells(edge, level, block);
            Assert.Equal(n, times);
            int shift = dimensions * (tree.MaxLevel - level);
            ulong ca = codes[pairs[2 * edge]] >> shift;
            ulong cb = codes[pairs[(2 * edge) + 1]] >> shift;
            Assert.Contains(ca, block[..n].ToArray());
            Assert.Contains(cb, block[..n].ToArray());
        }
    }
}
