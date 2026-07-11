using System.Numerics;
using LightlessSync.Services.ModelDecimation.Engine;

namespace LightlessSync.Services.ModelDecimation;

internal sealed class BodySurface
{
    private const int LeafTriangleCount = 8;
    private const float CollisionDistanceFactor = 0.75f;
    private const float ProtectionDistanceFactor = 1.5f;
    private const float CollisionInflation = 0.0005f;
    private const float MinimumCollisionDistance = 0.0001f;

    private readonly BodyTriangle[] _triangles;
    private readonly int[] _triangleOrder;
    private readonly List<BvhNode> _nodes = [];
    private readonly TriangleComparer[] _comparers;

    private BodySurface(BodyTriangle[] triangles)
    {
        _triangles = triangles;
        _triangleOrder = Enumerable.Range(0, triangles.Length).ToArray();
        _comparers =
        [
            new TriangleComparer(triangles, 0),
            new TriangleComparer(triangles, 1),
            new TriangleComparer(triangles, 2),
        ];
        BuildNode(0, triangles.Length);
    }

    public static bool TryCreate(IEnumerable<MdlMeshSource> meshes, out BodySurface surface)
    {
        var triangles = new List<BodyTriangle>();
        foreach (var mesh in meshes)
        {
            var positions = mesh.DecimationInput.Positions;
            foreach (var indices in mesh.DecimationInput.SubMeshIndices)
            {
                for (var offset = 0; offset < indices.Length; offset += 3)
                {
                    var a = positions[indices[offset]];
                    var b = positions[indices[offset + 1]];
                    var c = positions[indices[offset + 2]];
                    if (!MeshTopology.TryCalculateFace(a, b, c, 1e-16f, out _, out _))
                    {
                        continue;
                    }

                    triangles.Add(new BodyTriangle(a, b, c));
                }
            }
        }

        if (triangles.Count == 0)
        {
            surface = null!;
            return false;
        }

        surface = new BodySurface(triangles.ToArray());
        return true;
    }

    public MeshDecimationInput Protect(MeshDecimationInput input)
    {
        var protectionDistances = CalculateProtectionDistances(input);
        var protectedVertices = input.ProtectedVertices?.ToArray() ?? new bool[input.Positions.Length];
        var found = input.ProtectedVertices?.Any(static value => value) ?? false;

        for (var vertex = 0; vertex < input.Positions.Length; vertex++)
        {
            var distance = protectionDistances[vertex];
            if (protectedVertices[vertex] || !IsNear(input.Positions[vertex], distance * distance))
            {
                continue;
            }

            protectedVertices[vertex] = true;
            found = true;
        }

        if (!found)
        {
            return input;
        }

        ExpandOneRing(protectedVertices, input.SubMeshIndices);
        return new MeshDecimationInput(
            input.Positions,
            input.Normals,
            input.TextureCoordinates,
            input.Skinning,
            input.SubMeshIndices,
            protectedVertices);
    }

    private int BuildNode(int start, int count)
    {
        var bounds = Bounds.Empty;
        var centroidBounds = Bounds.Empty;
        for (var index = start; index < start + count; index++)
        {
            var triangle = _triangles[_triangleOrder[index]];
            bounds = bounds.Include(triangle.BoundingBox);
            centroidBounds = centroidBounds.Include(triangle.Centroid);
        }

        var nodeIndex = _nodes.Count;
        _nodes.Add(default);
        if (count <= LeafTriangleCount)
        {
            _nodes[nodeIndex] = new BvhNode(bounds, -1, -1, start, count);
            return nodeIndex;
        }

        var extent = centroidBounds.Max - centroidBounds.Min;
        var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        SelectMedian(start, count, _comparers[axis]);
        var leftCount = count / 2;
        var left = BuildNode(start, leftCount);
        var right = BuildNode(start + leftCount, count - leftCount);
        _nodes[nodeIndex] = new BvhNode(bounds, left, right, 0, 0);
        return nodeIndex;
    }

    private bool IsNear(Vector3 point, float maximumDistanceSquared)
        => _nodes[0].Bounds.DistanceSquared(point) <= maximumDistanceSquared
        && IsNearNode(0, point, maximumDistanceSquared);

    private bool IsNearNode(int nodeIndex, Vector3 point, float maximumDistanceSquared)
    {
        var node = _nodes[nodeIndex];
        if (node.Count == 0)
        {
            var leftDistance = _nodes[node.Left].Bounds.DistanceSquared(point);
            var rightDistance = _nodes[node.Right].Bounds.DistanceSquared(point);
            var first = leftDistance <= rightDistance ? node.Left : node.Right;
            var second = first == node.Left ? node.Right : node.Left;
            var firstDistance = MathF.Min(leftDistance, rightDistance);
            var secondDistance = MathF.Max(leftDistance, rightDistance);
            return (firstDistance <= maximumDistanceSquared && IsNearNode(first, point, maximumDistanceSquared))
                || (secondDistance <= maximumDistanceSquared && IsNearNode(second, point, maximumDistanceSquared));
        }

        for (var index = node.Start; index < node.Start + node.Count; index++)
        {
            if (_triangles[_triangleOrder[index]].DistanceSquared(point) <= maximumDistanceSquared)
            {
                return true;
            }
        }

        return false;
    }

    private void SelectMedian(int start, int count, IComparer<int> comparer)
    {
        var left = start;
        var right = start + count - 1;
        var target = start + count / 2;
        var partitionLimit = 2 * (BitOperations.Log2((uint)count) + 1);
        var partition = 0;
        while (left < right)
        {
            if (partition++ >= partitionLimit)
            {
                Array.Sort(_triangleOrder, left, right - left + 1, comparer);
                return;
            }

            var pivotIndex = MedianOfThree(left, left + (right - left) / 2, right, comparer);
            var pivot = _triangleOrder[pivotIndex];
            Swap(pivotIndex, right);
            var store = left;
            for (var index = left; index < right; index++)
            {
                if (comparer.Compare(_triangleOrder[index], pivot) < 0)
                {
                    Swap(index, store++);
                }
            }

            Swap(store, right);
            if (store == target)
            {
                return;
            }

            if (store < target)
            {
                left = store + 1;
            }
            else
            {
                right = store - 1;
            }
        }
    }

    private int MedianOfThree(int left, int middle, int right, IComparer<int> comparer)
    {
        if (comparer.Compare(_triangleOrder[left], _triangleOrder[middle]) > 0)
        {
            (left, middle) = (middle, left);
        }
        if (comparer.Compare(_triangleOrder[middle], _triangleOrder[right]) > 0)
        {
            (middle, right) = (right, middle);
        }
        if (comparer.Compare(_triangleOrder[left], _triangleOrder[middle]) > 0)
        {
            (left, middle) = (middle, left);
        }

        return middle;
    }

    private void Swap(int left, int right)
    {
        if (left != right)
        {
            (_triangleOrder[left], _triangleOrder[right]) = (_triangleOrder[right], _triangleOrder[left]);
        }
    }

    private static float[] CalculateProtectionDistances(MeshDecimationInput input)
    {
        var edgeLengths = new double[input.Positions.Length];
        var edgeCounts = new int[input.Positions.Length];
        foreach (var indices in input.SubMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                AddEdge(indices[offset], indices[offset + 1]);
                AddEdge(indices[offset + 1], indices[offset + 2]);
                AddEdge(indices[offset + 2], indices[offset]);
            }
        }

        var distances = new float[input.Positions.Length];
        for (var vertex = 0; vertex < distances.Length; vertex++)
        {
            var edgeLength = edgeCounts[vertex] == 0
                ? MinimumCollisionDistance
                : (float)(edgeLengths[vertex] / edgeCounts[vertex]);
            distances[vertex] = MathF.Max(
                edgeLength * CollisionDistanceFactor + CollisionInflation,
                MinimumCollisionDistance) * ProtectionDistanceFactor;
        }

        return distances;

        void AddEdge(int left, int right)
        {
            var length = Vector3.Distance(input.Positions[left], input.Positions[right]);
            if (!float.IsFinite(length) || length <= float.Epsilon)
            {
                return;
            }

            edgeLengths[left] += length;
            edgeLengths[right] += length;
            edgeCounts[left]++;
            edgeCounts[right]++;
        }
    }

    private static void ExpandOneRing(bool[] protectedVertices, IEnumerable<int[]> subMeshIndices)
    {
        var expanded = protectedVertices.ToArray();
        foreach (var indices in subMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var a = indices[offset];
                var b = indices[offset + 1];
                var c = indices[offset + 2];
                if (!protectedVertices[a] && !protectedVertices[b] && !protectedVertices[c])
                {
                    continue;
                }

                expanded[a] = true;
                expanded[b] = true;
                expanded[c] = true;
            }
        }

        expanded.CopyTo(protectedVertices, 0);
    }

    private readonly record struct BodyTriangle
    {
        public BodyTriangle(Vector3 a, Vector3 b, Vector3 c)
        {
            A = a;
            B = b;
            C = c;
            BoundingBox = Bounds.FromTriangle(a, b, c);
            Centroid = (a + b + c) / 3f;
        }

        public Vector3 A { get; }
        public Vector3 B { get; }
        public Vector3 C { get; }
        public Bounds BoundingBox { get; }
        public Vector3 Centroid { get; }

        public float DistanceSquared(Vector3 point)
        {
            var ab = B - A;
            var ac = C - A;
            var ap = point - A;
            var d1 = Vector3.Dot(ab, ap);
            var d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f)
            {
                return Vector3.DistanceSquared(point, A);
            }

            var bp = point - B;
            var d3 = Vector3.Dot(ab, bp);
            var d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3)
            {
                return Vector3.DistanceSquared(point, B);
            }

            var vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                var v = d1 / (d1 - d3);
                return Vector3.DistanceSquared(point, A + ab * v);
            }

            var cp = point - C;
            var d5 = Vector3.Dot(ab, cp);
            var d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6)
            {
                return Vector3.DistanceSquared(point, C);
            }

            var vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                var w = d2 / (d2 - d6);
                return Vector3.DistanceSquared(point, A + ac * w);
            }

            var va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
            {
                var w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return Vector3.DistanceSquared(point, B + (C - B) * w);
            }

            var denominator = 1f / (va + vb + vc);
            var faceV = vb * denominator;
            var faceW = vc * denominator;
            return Vector3.DistanceSquared(point, A + ab * faceV + ac * faceW);
        }
    }

    private readonly record struct Bounds(Vector3 Min, Vector3 Max)
    {
        public static Bounds Empty { get; } = new(new Vector3(float.MaxValue), new Vector3(float.MinValue));

        public static Bounds FromTriangle(Vector3 a, Vector3 b, Vector3 c)
            => new(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));

        public Bounds Include(Bounds other)
            => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));

        public Bounds Include(Vector3 point)
            => new(Vector3.Min(Min, point), Vector3.Max(Max, point));

        public float DistanceSquared(Vector3 point)
        {
            var delta = Vector3.Max(Vector3.Max(Min - point, point - Max), Vector3.Zero);
            return delta.LengthSquared();
        }
    }

    private readonly record struct BvhNode(Bounds Bounds, int Left, int Right, int Start, int Count);

    private sealed class TriangleComparer(BodyTriangle[] triangles, int axis) : IComparer<int>
    {
        public int Compare(int left, int right)
        {
            var leftValue = Component(triangles[left].Centroid, axis);
            var rightValue = Component(triangles[right].Centroid, axis);
            var comparison = leftValue.CompareTo(rightValue);
            return comparison != 0 ? comparison : left.CompareTo(right);
        }

        private static float Component(Vector3 value, int component)
            => component == 0 ? value.X : component == 1 ? value.Y : value.Z;
    }
}
