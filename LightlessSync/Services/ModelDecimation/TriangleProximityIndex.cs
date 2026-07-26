using System.Numerics;
using LightlessSync.Services.ModelDecimation.Engine;

namespace LightlessSync.Services.ModelDecimation;

internal sealed class TriangleProximityIndex
{
    private const int LeafTriangleCount = 8;

    private readonly ProximityTriangle[] _triangles;
    private readonly int[] _triangleOrder;
    private readonly List<BvhNode> _nodes;
    private readonly int _root;
    private readonly TriangleComparer[] _comparers;

    public TriangleProximityIndex(ProximityTriangle[] triangles)
    {
        if (triangles.Length == 0)
        {
            throw new ArgumentException("A proximity index requires at least one triangle.", nameof(triangles));
        }

        _triangles = triangles;
        var leafCount = (triangles.Length + LeafTriangleCount - 1) / LeafTriangleCount;
        _nodes = new List<BvhNode>(leafCount * 2 - 1);
        _triangleOrder = new int[triangles.Length];
        for (var index = 0; index < _triangleOrder.Length; index++)
        {
            _triangleOrder[index] = index;
        }
        _comparers =
        [
            new TriangleComparer(triangles, 0),
            new TriangleComparer(triangles, 1),
            new TriangleComparer(triangles, 2),
        ];
        _root = BuildNode(0, triangles.Length);
    }

    public bool IsNear(Vector3 point, float maximumDistanceSquared, int excludedOwner = -1)
        => _nodes[_root].Bounds.DistanceSquared(point) <= maximumDistanceSquared
        && IsNearNode(_root, point, maximumDistanceSquared, excludedOwner);

    public ref readonly ProximityTriangle GetTriangle(int index)
        => ref _triangles[index];

    public bool TryFindNearestLayerAlongNormal(
        Vector3 point,
        Vector3 sourceNormal,
        float minimumNormalSimilarity,
        float maximumDistance,
        int excludedOwner,
        out ProximityTriangle layer,
        out Vector3 closest)
    {
        layer = default;
        closest = default;
        if (sourceNormal.LengthSquared() <= 1e-12f || maximumDistance <= 0f)
        {
            return false;
        }

        sourceNormal = Vector3.Normalize(sourceNormal);
        var bestDistance = maximumDistance;
        var found = false;
        FindNearestLineNode(
            _root,
            point,
            sourceNormal,
            sourceNormal,
            minimumNormalSimilarity,
            excludedOwner,
            ref bestDistance,
            ref layer,
            ref closest,
            ref found);
        return found;
    }

    private int BuildNode(int start, int count)
    {
        var bounds = ProximityBounds.Empty;
        var centroidBounds = ProximityBounds.Empty;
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
            var leafOwner = _triangles[_triangleOrder[start]].Owner;
            for (var index = start + 1; index < start + count; index++)
            {
                if (_triangles[_triangleOrder[index]].Owner != leafOwner)
                {
                    leafOwner = -1;
                    break;
                }
            }

            _nodes[nodeIndex] = new BvhNode(bounds, -1, -1, start, count, leafOwner);
            return nodeIndex;
        }

        var extent = centroidBounds.Max - centroidBounds.Min;
        var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        SelectMedian(start, count, _comparers[axis]);
        var leftCount = count / 2;
        var left = BuildNode(start, leftCount);
        var right = BuildNode(start + leftCount, count - leftCount);
        var uniformOwner = _nodes[left].UniformOwner == _nodes[right].UniformOwner
            ? _nodes[left].UniformOwner
            : -1;
        _nodes[nodeIndex] = new BvhNode(bounds, left, right, 0, 0, uniformOwner);
        return nodeIndex;
    }

    private bool IsNearNode(int nodeIndex, Vector3 point, float maximumDistanceSquared, int excludedOwner)
    {
        var node = _nodes[nodeIndex];
        if (excludedOwner >= 0 && node.UniformOwner == excludedOwner)
        {
            return false;
        }

        if (node.Count == 0)
        {
            var leftDistance = _nodes[node.Left].Bounds.DistanceSquared(point);
            var rightDistance = _nodes[node.Right].Bounds.DistanceSquared(point);
            var first = leftDistance <= rightDistance ? node.Left : node.Right;
            var second = first == node.Left ? node.Right : node.Left;
            var firstDistance = MathF.Min(leftDistance, rightDistance);
            var secondDistance = MathF.Max(leftDistance, rightDistance);
            return (firstDistance <= maximumDistanceSquared
                    && IsNearNode(first, point, maximumDistanceSquared, excludedOwner))
                || (secondDistance <= maximumDistanceSquared
                    && IsNearNode(second, point, maximumDistanceSquared, excludedOwner));
        }

        for (var index = node.Start; index < node.Start + node.Count; index++)
        {
            var triangle = _triangles[_triangleOrder[index]];
            if (triangle.Owner != excludedOwner && triangle.DistanceSquared(point) <= maximumDistanceSquared)
            {
                return true;
            }
        }

        return false;
    }

    private void FindNearestLineNode(
        int nodeIndex,
        Vector3 origin,
        Vector3 direction,
        Vector3 sourceNormal,
        float minimumNormalSimilarity,
        int excludedOwner,
        ref float bestDistance,
        ref ProximityTriangle bestTriangle,
        ref Vector3 bestClosest,
        ref bool found)
    {
        var node = _nodes[nodeIndex];
        if (excludedOwner >= 0 && node.UniformOwner == excludedOwner
            || !node.Bounds.TryIntersectLine(origin, direction, bestDistance, out _))
        {
            return;
        }

        if (node.Count == 0)
        {
            var leftHit = _nodes[node.Left].Bounds.TryIntersectLine(origin, direction, bestDistance, out var leftDistance);
            var rightHit = _nodes[node.Right].Bounds.TryIntersectLine(origin, direction, bestDistance, out var rightDistance);
            if (leftHit && rightHit)
            {
                var first = leftDistance <= rightDistance ? node.Left : node.Right;
                var second = first == node.Left ? node.Right : node.Left;
                FindNearestLineNode(
                    first,
                    origin,
                    direction,
                    sourceNormal,
                    minimumNormalSimilarity,
                    excludedOwner,
                    ref bestDistance,
                    ref bestTriangle,
                    ref bestClosest,
                    ref found);
                FindNearestLineNode(
                    second,
                    origin,
                    direction,
                    sourceNormal,
                    minimumNormalSimilarity,
                    excludedOwner,
                    ref bestDistance,
                    ref bestTriangle,
                    ref bestClosest,
                    ref found);
            }
            else if (leftHit || rightHit)
            {
                FindNearestLineNode(
                    leftHit ? node.Left : node.Right,
                    origin,
                    direction,
                    sourceNormal,
                    minimumNormalSimilarity,
                    excludedOwner,
                    ref bestDistance,
                    ref bestTriangle,
                    ref bestClosest,
                    ref found);
            }
            return;
        }

        for (var index = node.Start; index < node.Start + node.Count; index++)
        {
            var triangle = _triangles[_triangleOrder[index]];
            if (triangle.Owner == excludedOwner)
            {
                continue;
            }

            if (MathF.Abs(Vector3.Dot(sourceNormal, triangle.Normal)) < minimumNormalSimilarity
                || !triangle.TryIntersectLine(origin, direction, out var signedDistance))
            {
                continue;
            }

            var distance = MathF.Abs(signedDistance);
            if (distance <= MeshProximityProtection.CoincidentDistance || distance > bestDistance)
            {
                continue;
            }

            bestDistance = distance;
            bestTriangle = triangle;
            bestClosest = origin + direction * signedDistance;
            found = true;
        }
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

    private readonly record struct BvhNode(
        ProximityBounds Bounds,
        int Left,
        int Right,
        int Start,
        int Count,
        int UniformOwner);

    private sealed class TriangleComparer(ProximityTriangle[] triangles, int axis) : IComparer<int>
    {
        public int Compare(int left, int right)
        {
            var leftValue = Component(triangles[left].Centroid, axis);
            var rightValue = Component(triangles[right].Centroid, axis);
            var comparison = leftValue.CompareTo(rightValue);
            return comparison != 0 ? comparison : left.CompareTo(right);
        }
    }

    private static float Component(Vector3 value, int component)
        => component == 0 ? value.X : component == 1 ? value.Y : value.Z;
}

internal readonly record struct ProximityTriangle
{
    private ProximityTriangle(Vector3 a, Vector3 b, Vector3 c, Vector3 normal, int owner)
    {
        A = a;
        B = b;
        C = c;
        Owner = owner;
        BoundingBox = ProximityBounds.FromTriangle(a, b, c);
        Centroid = (a + b + c) / 3f;
        Normal = normal;
    }

    public Vector3 A { get; }
    public Vector3 B { get; }
    public Vector3 C { get; }
    public int Owner { get; }
    public ProximityBounds BoundingBox { get; }
    public Vector3 Centroid { get; }
    public Vector3 Normal { get; }

    public static bool TryCreate(Vector3 a, Vector3 b, Vector3 c, int owner, out ProximityTriangle triangle)
    {
        if (!MeshTopology.TryCalculateFace(a, b, c, 1e-16f, out var normal, out _))
        {
            triangle = default;
            return false;
        }

        triangle = new ProximityTriangle(a, b, c, normal, owner);
        return true;
    }

    public float DistanceSquared(Vector3 point)
        => Vector3.DistanceSquared(point, ClosestPoint(point));

    public Vector3 ClosestPoint(Vector3 point)
        => ClosestPoint(point, A, B, C);

    public bool TryIntersectLine(Vector3 origin, Vector3 direction, out float distance)
    {
        const float barycentricTolerance = 1e-5f;

        var edge0 = B - A;
        var edge1 = C - A;
        var cross = Vector3.Cross(direction, edge1);
        var determinant = Vector3.Dot(edge0, cross);
        if (MathF.Abs(determinant) <= 1e-16f)
        {
            distance = 0f;
            return false;
        }

        var inverse = 1f / determinant;
        var offset = origin - A;
        var u = Vector3.Dot(offset, cross) * inverse;
        if (u < -barycentricTolerance || u > 1f + barycentricTolerance)
        {
            distance = 0f;
            return false;
        }

        var perpendicular = Vector3.Cross(offset, edge0);
        var v = Vector3.Dot(direction, perpendicular) * inverse;
        if (v < -barycentricTolerance || u + v > 1f + barycentricTolerance)
        {
            distance = 0f;
            return false;
        }

        distance = Vector3.Dot(edge1, perpendicular) * inverse;
        return float.IsFinite(distance);
    }

    private static Vector3 ClosestPoint(Vector3 point, Vector3 a, Vector3 b, Vector3 c)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = point - a;
        var d1 = Vector3.Dot(ab, ap);
        var d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f)
        {
            return a;
        }

        var bp = point - b;
        var d3 = Vector3.Dot(ab, bp);
        var d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3)
        {
            return b;
        }

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            var v = d1 / (d1 - d3);
            return a + ab * v;
        }

        var cp = point - c;
        var d5 = Vector3.Dot(ab, cp);
        var d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6)
        {
            return c;
        }

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            var w = d2 / (d2 - d6);
            return a + ac * w;
        }

        var va = d3 * d6 - d5 * d4;
        if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
        {
            var w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return b + (c - b) * w;
        }

        var denominator = 1f / (va + vb + vc);
        var faceV = vb * denominator;
        var faceW = vc * denominator;
        return a + ab * faceV + ac * faceW;
    }
}

internal readonly record struct ProximityBounds(Vector3 Min, Vector3 Max)
{
    public static ProximityBounds Empty { get; } = new(new Vector3(float.MaxValue), new Vector3(float.MinValue));

    public static ProximityBounds FromTriangle(Vector3 a, Vector3 b, Vector3 c)
        => new(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));

    public ProximityBounds Include(ProximityBounds other)
        => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));

    public ProximityBounds Include(Vector3 point)
        => new(Vector3.Min(Min, point), Vector3.Max(Max, point));

    public float DistanceSquared(Vector3 point)
    {
        var delta = Vector3.Max(Vector3.Max(Min - point, point - Max), Vector3.Zero);
        return delta.LengthSquared();
    }

    public bool TryIntersectLine(Vector3 origin, Vector3 direction, float maximumDistance, out float entryDistance)
    {
        var minimum = -maximumDistance;
        var maximum = maximumDistance;
        if (!Clip(origin.X, direction.X, Min.X, Max.X, ref minimum, ref maximum)
            || !Clip(origin.Y, direction.Y, Min.Y, Max.Y, ref minimum, ref maximum)
            || !Clip(origin.Z, direction.Z, Min.Z, Max.Z, ref minimum, ref maximum))
        {
            entryDistance = 0f;
            return false;
        }

        entryDistance = minimum <= 0f && maximum >= 0f
            ? 0f
            : MathF.Min(MathF.Abs(minimum), MathF.Abs(maximum));
        return true;

        static bool Clip(float origin, float direction, float lower, float upper, ref float minimum, ref float maximum)
        {
            if (MathF.Abs(direction) <= 1e-12f)
            {
                return origin >= lower && origin <= upper;
            }

            var inverse = 1f / direction;
            var near = (lower - origin) * inverse;
            var far = (upper - origin) * inverse;
            if (near > far)
            {
                (near, far) = (far, near);
            }

            minimum = MathF.Max(minimum, near);
            maximum = MathF.Min(maximum, far);
            return minimum <= maximum;
        }
    }
}
