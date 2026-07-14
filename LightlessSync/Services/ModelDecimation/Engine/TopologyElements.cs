using System.Numerics;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal sealed class TopologyNode(int id, Vector3 position)
{
    public int Id { get; } = id;
    public Vector3 Position { get; } = position;
    public TopologyTriangleSet Triangles;
    public TopologyEdgeMap Edges;
    public SmallIntSet SubMeshes;
    public SmallIntSet ActiveWedges;
    public SymmetricQuadric Quadric;
    public double SurfaceArea;
    public float ReferenceEdgeLength { get; set; }
    public int ComponentId { get; set; } = -1;
    public bool Active { get; set; } = true;
    public bool IsBoundary { get; set; }
    public float ReferenceNormalSimilarity { get; set; } = 1f;
    public bool Protected { get; init; }
    public bool SourceLocked { get; set; }
    public bool TargetLocked { get; set; }
    public int Revision { get; set; }

    public void LockCollapses()
    {
        SourceLocked = true;
        TargetLocked = true;
    }
}

internal readonly record struct TopologyComponent(int SourceTriangles, bool Locked);

internal struct TopologyTriangle
{
    public TopologyTriangle(
        int id,
        int subMesh,
        int render0,
        int render1,
        int render2,
        int node0,
        int node1,
        int node2)
    {
        this = default;
        Id = id;
        SubMesh = subMesh;
        Render0 = render0;
        Render1 = render1;
        Render2 = render2;
        Node0 = node0;
        Node1 = node1;
        Node2 = node2;
        Active = true;
    }

    public int Id { get; }
    public int SubMesh { get; }
    public int Render0 { get; set; }
    public int Render1 { get; set; }
    public int Render2 { get; set; }
    public int Node0 { get; set; }
    public int Node1 { get; set; }
    public int Node2 { get; set; }
    public bool Active { get; set; }
    public Vector3 ReferenceNormal { get; set; }
    public Vector3 CurrentNormal { get; set; }
    public float CurrentArea { get; set; }
    public float ReferenceUvArea { get; set; }
    public float CurrentUvArea { get; set; }

    public readonly bool ContainsNode(int node)
        => Node0 == node || Node1 == node || Node2 == node;

    public readonly bool ContainsRender(int render)
        => Render0 == render || Render1 == render || Render2 == render;

    public readonly int GetRenderForNode(int node)
        => Node0 == node ? Render0 : Node1 == node ? Render1 : Node2 == node ? Render2 : -1;

    public readonly void AddOtherEdges(int node, Dictionary<int, EdgeIncidence> output)
        => AddOtherEdges(node, false, default, output);

    public readonly void AddOtherEdges(int node, in WedgeMap wedgeMap, Dictionary<int, EdgeIncidence> output)
        => AddOtherEdges(node, true, wedgeMap, output);

    private readonly void AddOtherEdges(
        int node,
        bool mapRender,
        in WedgeMap wedgeMap,
        Dictionary<int, EdgeIncidence> output)
    {
        if (Node0 == node)
        {
            var render = mapRender ? wedgeMap.Map(Render0) : Render0;
            AddEdge(Node1, render, Render1, Node2, output);
            AddEdge(Node2, render, Render2, Node1, output);
            return;
        }
        if (Node1 == node)
        {
            var render = mapRender ? wedgeMap.Map(Render1) : Render1;
            AddEdge(Node0, render, Render0, Node2, output);
            AddEdge(Node2, render, Render2, Node0, output);
            return;
        }

        if (Node2 == node)
        {
            var render = mapRender ? wedgeMap.Map(Render2) : Render2;
            AddEdge(Node0, render, Render0, Node1, output);
            AddEdge(Node1, render, Render1, Node0, output);
        }
    }

    private static void AddEdge(
        int node,
        int render,
        int otherRender,
        int oppositeNode,
        Dictionary<int, EdgeIncidence> output)
    {
        ref var edge = ref CollectionsMarshal.GetValueRefOrAddDefault(output, node, out var exists);
        if (!exists)
        {
            edge = EdgeIncidence.Create(render, otherRender, oppositeNode);
            return;
        }

        edge.Add(render, otherRender, oppositeNode);
    }

    public readonly void AddRendersForNode(int node, ref SmallIntSet output)
    {
        if (Node0 == node)
        {
            output.Add(Render0);
        }
        if (Node1 == node)
        {
            output.Add(Render1);
        }
        if (Node2 == node)
        {
            output.Add(Render2);
        }
    }

    public void ReplaceNode(int source, int target, in WedgeMap wedgeMap)
    {
        if (Node0 == source)
        {
            Node0 = target;
            Render0 = wedgeMap.Map(Render0);
        }
        if (Node1 == source)
        {
            Node1 = target;
            Render1 = wedgeMap.Map(Render1);
        }
        if (Node2 == source)
        {
            Node2 = target;
            Render2 = wedgeMap.Map(Render2);
        }
    }
}

internal readonly struct WedgeMap
{
    private readonly int _source0;
    private readonly int _target0;
    private readonly int _source1;
    private readonly int _target1;
    private readonly int[]? _sources;
    private readonly int[]? _targets;

    public WedgeMap(int source0, int target0, int source1 = -1, int target1 = -1)
    {
        _source0 = source0;
        _target0 = target0;
        _source1 = source1;
        _target1 = target1;
        _sources = null;
        _targets = null;
        Count = source1 < 0 ? 1 : 2;
    }

    public WedgeMap(int[] sources, int[] targets, int count)
    {
        _source0 = default;
        _target0 = default;
        _source1 = default;
        _target1 = default;
        _sources = sources;
        _targets = targets;
        Count = count;
    }

    public int Count { get; }

    public int SourceAt(int index)
        => _sources == null
            ? index == 0 ? _source0 : index == 1 && Count > 1 ? _source1 : throw new ArgumentOutOfRangeException(nameof(index))
            : (uint)index < (uint)Count ? _sources[index] : throw new ArgumentOutOfRangeException(nameof(index));

    public int TargetAt(int index)
        => _targets == null
            ? index == 0 ? _target0 : index == 1 && Count > 1 ? _target1 : throw new ArgumentOutOfRangeException(nameof(index))
            : (uint)index < (uint)Count ? _targets[index] : throw new ArgumentOutOfRangeException(nameof(index));

    public int Map(int source)
    {
        if (_sources == null)
        {
            return source == _source0
                ? _target0
                : source == _source1 && Count > 1
                    ? _target1
                    : throw new InvalidOperationException($"Render vertex {source} is not part of the collapse wedge map.");
        }

        var index = Array.BinarySearch(_sources, 0, Count, source);
        return index >= 0
            ? _targets![index]
            : throw new InvalidOperationException($"Render vertex {source} is not part of the collapse wedge map.");
    }

}

internal readonly record struct TopologyTriangleKey
{
    public TopologyTriangleKey(int first, int second, int third)
    {
        Span<int> nodes = stackalloc[] { first, second, third };
        nodes.Sort();
        Low = nodes[0];
        Middle = nodes[1];
        High = nodes[2];
    }

    public int Low { get; }
    public int Middle { get; }
    public int High { get; }

    public int Compare(TopologyTriangleKey other)
    {
        var comparison = Low.CompareTo(other.Low);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = Middle.CompareTo(other.Middle);
        return comparison != 0 ? comparison : High.CompareTo(other.High);
    }
}
