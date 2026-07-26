using System.Numerics;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal sealed class WedgeAssignmentSolver(MeshTopology topology)
{
    private int[] _sourceWedges = [];
    private int[] _targetWedges = [];
    private int[] _mappedTargets = [];
    private int[] _requiredTargets = [];
    private int[] _matchedRows = [];
    private int[] _previousColumns = [];
    private double[] _costs = [];
    private double[] _rowPotentials = [];
    private double[] _columnPotentials = [];
    private double[] _minimums = [];
    private bool[] _usedColumns = [];

    public bool TryBuild(
        TopologyNode source,
        TopologyNode target,
        ReadOnlySpan<int> edgeTriangles,
        out WedgeMap map)
    {
        map = default;
        if (source.ActiveWedges.Count == 0
            || source.ActiveWedges.Count > target.ActiveWedges.Count)
        {
            return false;
        }

        var sources = GetBuffer(source.ActiveWedges.Count, ref _sourceWedges);
        var targets = GetBuffer(target.ActiveWedges.Count, ref _targetWedges);
        CopySorted(source.ActiveWedges, sources);
        CopySorted(target.ActiveWedges, targets);
        return sources.Length <= 2
            ? TryBuildDirect(target, edgeTriangles, sources, out map)
            : TryBuildComplex(source, target, edgeTriangles, sources, targets, out map);
    }

    private bool TryBuildDirect(
        TopologyNode target,
        ReadOnlySpan<int> edgeTriangles,
        ReadOnlySpan<int> sources,
        out WedgeMap map)
    {
        map = default;
        Span<int> targets = stackalloc int[2];
        for (var sourceIndex = 0; sourceIndex < sources.Length; sourceIndex++)
        {
            var sourceWedge = sources[sourceIndex];
            var targetWedge = -1;
            foreach (var triangleId in edgeTriangles)
            {
                ref readonly var triangle = ref topology.Triangles[triangleId];
                if (!triangle.ContainsRender(sourceWedge))
                {
                    continue;
                }

                var candidate = triangle.GetRenderForNode(target.Id);
                if (candidate < 0 || targetWedge >= 0 && targetWedge != candidate)
                {
                    return false;
                }

                targetWedge = candidate;
            }

            if (targetWedge < 0 || !target.ActiveWedges.Contains(targetWedge))
            {
                return false;
            }

            for (var previous = 0; previous < sourceIndex; previous++)
            {
                if (targets[previous] == targetWedge)
                {
                    return false;
                }
            }

            targets[sourceIndex] = targetWedge;
        }

        map = sources.Length == 1
            ? new WedgeMap(sources[0], targets[0])
            : new WedgeMap(sources[0], targets[0], sources[1], targets[1]);
        return true;
    }

    private bool TryBuildComplex(
        TopologyNode source,
        TopologyNode target,
        ReadOnlySpan<int> edgeTriangles,
        ReadOnlySpan<int> sources,
        ReadOnlySpan<int> targets,
        out WedgeMap map)
    {
        map = default;
        var requiredTargets = GetBuffer(sources.Length, ref _requiredTargets);
        requiredTargets.Fill(-1);
        foreach (var triangleId in edgeTriangles)
        {
            ref readonly var triangle = ref topology.Triangles[triangleId];
            var sourceWedge = triangle.GetRenderForNode(source.Id);
            var targetWedge = triangle.GetRenderForNode(target.Id);
            var sourceIndex = FindSorted(sources, sourceWedge);
            if (sourceIndex < 0 || targetWedge < 0
                || requiredTargets[sourceIndex] >= 0 && requiredTargets[sourceIndex] != targetWedge)
            {
                return false;
            }

            requiredTargets[sourceIndex] = targetWedge;
        }

        var costs = GetBuffer(sources.Length * targets.Length, ref _costs);
        for (var sourceIndex = 0; sourceIndex < sources.Length; sourceIndex++)
        {
            var requiredTarget = requiredTargets[sourceIndex];
            for (var targetIndex = 0; targetIndex < targets.Length; targetIndex++)
            {
                var targetWedge = targets[targetIndex];
                costs[sourceIndex * targets.Length + targetIndex] = requiredTarget >= 0 && requiredTarget != targetWedge
                    || !TryCalculatePairCost(sources[sourceIndex], targetWedge, out var pairCost)
                        ? double.PositiveInfinity
                        : pairCost;
            }
        }

        var mappedTargets = GetBuffer(sources.Length, ref _mappedTargets);
        if (!TryFindMinimumCostAssignment(costs, sources.Length, targets, mappedTargets))
        {
            return false;
        }

        map = new WedgeMap(_sourceWedges, _mappedTargets, sources.Length);
        return true;
    }

    private bool TryCalculatePairCost(int source, int target, out double cost)
    {
        cost = 0d;
        if (topology.Input.Normals != null)
        {
            var sourceNormal = topology.Input.Normals[source];
            var targetNormal = topology.Input.Normals[target];
            if (sourceNormal.LengthSquared() > 1e-12f && targetNormal.LengthSquared() > 1e-12f)
            {
                var similarity = Vector3.Dot(Vector3.Normalize(sourceNormal), Vector3.Normalize(targetNormal));
                if (!float.IsFinite(similarity) || similarity < MeshDecimationPolicy.MinNormalSimilarity)
                {
                    return false;
                }

                var difference = 1d - Math.Clamp(similarity, -1f, 1f);
                cost += difference * difference * MeshDecimationPolicy.NormalPenalty;
            }
        }

        if (topology.Input.Skinning != null)
        {
            var similarity = topology.Input.Skinning[source].Similarity(topology.Input.Skinning[target]);
            if (similarity < MeshDecimationPolicy.MinSkinningSimilarity)
            {
                return false;
            }

            var difference = 1d - similarity;
            cost += difference * difference * MeshDecimationPolicy.SkinningPenalty;
        }

        if (topology.Input.TextureCoordinates != null)
        {
            var difference = topology.Input.TextureCoordinates[source] - topology.Input.TextureCoordinates[target];
            var uvDistance = difference.LengthSquared();
            if (!float.IsFinite(uvDistance))
            {
                return false;
            }

            cost += uvDistance * MeshDecimationPolicy.UvPenalty;
        }

        return double.IsFinite(cost);
    }

    private bool TryFindMinimumCostAssignment(
        ReadOnlySpan<double> costs,
        int rowCount,
        ReadOnlySpan<int> targets,
        Span<int> assignment)
    {
        var columnCount = targets.Length;
        var rowPotentials = GetBuffer(rowCount + 1, ref _rowPotentials);
        var columnPotentials = GetBuffer(columnCount + 1, ref _columnPotentials);
        var minimums = GetBuffer(columnCount + 1, ref _minimums);
        var used = GetBuffer(columnCount + 1, ref _usedColumns);
        var matchedRows = GetBuffer(columnCount + 1, ref _matchedRows);
        var previousColumns = GetBuffer(columnCount + 1, ref _previousColumns);
        rowPotentials.Clear();
        columnPotentials.Clear();
        matchedRows.Clear();

        for (var row = 1; row <= rowCount; row++)
        {
            matchedRows[0] = row;
            minimums.Fill(double.PositiveInfinity);
            used.Clear();
            var currentColumn = 0;
            do
            {
                used[currentColumn] = true;
                var currentRow = matchedRows[currentColumn];
                var delta = double.PositiveInfinity;
                var nextColumn = 0;
                for (var column = 1; column <= columnCount; column++)
                {
                    if (used[column])
                    {
                        continue;
                    }

                    var reducedCost = costs[(currentRow - 1) * columnCount + column - 1]
                        - rowPotentials[currentRow]
                        - columnPotentials[column];
                    if (reducedCost < minimums[column])
                    {
                        minimums[column] = reducedCost;
                        previousColumns[column] = currentColumn;
                    }

                    if (minimums[column] < delta)
                    {
                        delta = minimums[column];
                        nextColumn = column;
                    }
                }

                if (!double.IsFinite(delta))
                {
                    return false;
                }

                for (var column = 0; column <= columnCount; column++)
                {
                    if (used[column])
                    {
                        rowPotentials[matchedRows[column]] += delta;
                        columnPotentials[column] -= delta;
                    }
                    else
                    {
                        minimums[column] -= delta;
                    }
                }

                currentColumn = nextColumn;
            } while (matchedRows[currentColumn] != 0);

            do
            {
                var previousColumn = previousColumns[currentColumn];
                matchedRows[currentColumn] = matchedRows[previousColumn];
                currentColumn = previousColumn;
            } while (currentColumn != 0);
        }

        for (var column = 1; column <= columnCount; column++)
        {
            var row = matchedRows[column];
            if (row > 0)
            {
                assignment[row - 1] = targets[column - 1];
            }
        }

        return true;
    }

    private static void CopySorted(in SmallIntSet values, Span<int> destination)
    {
        var count = 0;
        foreach (var value in values)
        {
            destination[count++] = value;
        }

        destination.Sort();
    }

    private static int FindSorted(ReadOnlySpan<int> values, int value)
    {
        var low = 0;
        var high = values.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            var candidate = values[middle];
            if (candidate == value)
            {
                return middle;
            }

            if (candidate < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    private static Span<T> GetBuffer<T>(int count, ref T[] buffer)
    {
        if (buffer.Length < count)
        {
            Array.Resize(ref buffer, Math.Max(count, buffer.Length * 2));
        }

        return buffer.AsSpan(0, count);
    }
}
