using System.Numerics;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal static class MeshDecimationEngine
{
    public static bool TryDecimate(
        MeshDecimationInput input,
        int targetTriangles,
        CancellationToken cancellationToken,
        out MeshDecimationOutput output,
        out string? reason)
    {
        output = null!;
        if (!MeshTopology.TryCreate(input, out var topology, out reason))
        {
            return false;
        }

        var activeSourceTriangles = topology.ActiveTriangleCount;
        if (targetTriangles < 1 || targetTriangles >= activeSourceTriangles)
        {
            reason = "Target triangle count does not reduce the mesh.";
            return false;
        }

        var validationSource = MeshDecimationOutputValidator.CaptureSource(topology);
        var decimator = new Decimator(topology, validationSource, cancellationToken);
        decimator.Run(targetTriangles);
        var indices = topology.BuildOutputIndices(out var outputTriangles, out var outputVertices);
        if (outputTriangles <= 0 || outputTriangles >= activeSourceTriangles)
        {
            reason = "No safe triangle reduction was found.";
            return false;
        }

        if (!MeshDecimationOutputValidator.TryValidate(input, indices, validationSource, out reason))
        {
            return false;
        }

        var stats = decimator.BuildStats(outputTriangles, outputVertices);
        output = new MeshDecimationOutput(indices, stats);
        reason = null;
        return true;
    }

    private sealed class Decimator
    {
        private readonly MeshTopology _topology;
        private readonly MeshDecimationOutputValidator.SourceSnapshot _validationSource;
        private readonly WedgeAssignmentSolver _wedgeAssignments;
        private readonly CancellationToken _cancellationToken;
        private readonly CollapseQueue _queue = new();
        private readonly HashSet<int> _affectedNodes = [];

        private int[] _affectedNodeBuffer = [];
        private int[] _edgeTriangleBuffer = [];
        private int[] _edgeTargetBuffer = [];
        private int[] _oppositeNodeBuffer = [];
        private int[] _triangleBuffer = [];

        private int _collapsedEdges;
        private int _dequeuedCandidates;
        private int _estimatedEdges;
        private int _refinedEdges;
        private int _evaluatedEdges;
        private int _rejectedTopology;
        private int _rejectedGeometry;
        private int _rejectedAttributes;
        private int _rejectedSkinning;

        public Decimator(
            MeshTopology topology,
            MeshDecimationOutputValidator.SourceSnapshot validationSource,
            CancellationToken cancellationToken)
        {
            _topology = topology;
            _validationSource = validationSource;
            _wedgeAssignments = new WedgeAssignmentSolver(topology);
            _cancellationToken = cancellationToken;
        }

        public void Run(int targetTriangles)
        {
            var components = _topology.Components;
            var componentTriangles = new int[components.Length];
            for (var component = 0; component < components.Length; component++)
            {
                componentTriangles[component] = components[component].SourceTriangles;
            }

            var componentTargets = BuildComponentTargets(targetTriangles);
            for (var node = 0; node < _topology.Nodes.Length; node++)
            {
                if ((node & 0x3ff) == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                EnqueueNode(node, componentTriangles, componentTargets);
            }

            while (_topology.ActiveTriangleCount > targetTriangles && _queue.TryDequeue(out var collapse))
            {
                if ((_dequeuedCandidates++ & 0x3ff) == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                var source = _topology.Nodes[collapse.Source];
                var target = _topology.Nodes[collapse.Target];
                if (!source.Active || !target.Active
                    || source.Revision != collapse.SourceRevision
                    || target.Revision != collapse.TargetRevision)
                {
                    continue;
                }

                var component = source.ComponentId;
                var removedTriangles = _topology.CountEdgeTriangles(collapse.Source, collapse.Target);
                if ((uint)component >= (uint)componentTriangles.Length
                    || removedTriangles <= 0
                    || componentTriangles[component] - removedTriangles < componentTargets[component])
                {
                    continue;
                }

                if (collapse.NeedsRefinement)
                {
                    _refinedEdges++;
                    if (!TryRefineCollapse(
                            collapse.Source,
                            collapse.Target,
                            out var cost,
                            out var rejection))
                    {
                        CountRejection(rejection);
                        continue;
                    }

                    _queue.Enqueue(collapse.Refine(cost));
                    continue;
                }

                if (!TryRestoreWedgeMap(source, target, out var wedgeMap))
                {
                    CountRejection(CandidateRejection.Topology);
                    continue;
                }

                if (!collapse.HasExactCost)
                {
                    _evaluatedEdges++;
                    if (!TryEvaluateCollapse(collapse, wedgeMap, out var cost, out var rejection))
                    {
                        CountRejection(rejection);
                        continue;
                    }

                    // requeue exact costs so lower bounds cannot hide a cheaper collapse
                    _queue.Enqueue(collapse.Complete(cost));
                    continue;
                }

                PerformCollapse(collapse.Source, collapse.Target, wedgeMap);
                componentTriangles[component] -= removedTriangles;
                _collapsedEdges++;
                foreach (var node in CopySorted(_affectedNodes, ref _affectedNodeBuffer))
                {
                    EnqueueNode(node, componentTriangles, componentTargets);
                }
            }
        }

        private int[] BuildComponentTargets(int targetTriangles)
        {
            var lockedTriangles = 0;
            var reducibleTriangles = 0;
            var reducibleComponents = 0;
            foreach (var component in _topology.Components)
            {
                if (component.Locked)
                {
                    lockedTriangles += component.SourceTriangles;
                }
                else
                {
                    reducibleTriangles += component.SourceTriangles;
                    reducibleComponents++;
                }
            }

            var reducibleTarget = Math.Max(reducibleComponents, targetTriangles - lockedTriangles);
            var ratio = reducibleTriangles == 0
                ? 1d
                : Math.Min(1d, reducibleTarget / (double)reducibleTriangles);
            var targets = new int[_topology.Components.Length];
            for (var index = 0; index < targets.Length; index++)
            {
                var component = _topology.Components[index];
                targets[index] = component.Locked
                    ? component.SourceTriangles
                    : Math.Max(1, (int)Math.Floor(component.SourceTriangles * ratio));
            }

            return targets;
        }

        public MeshDecimationStats BuildStats(int outputTriangles, int outputVertices)
            => new(
                _topology.SourceTriangleCount,
                outputTriangles,
                _topology.Input.Positions.Length,
                outputVertices,
                _collapsedEdges,
                _estimatedEdges,
                _refinedEdges,
                _evaluatedEdges,
                _rejectedTopology,
                _rejectedGeometry,
                _rejectedAttributes,
                _rejectedSkinning,
                _topology.LockedComponents,
                _topology.NonManifoldEdges);

        private void EnqueueNode(
            int sourceId,
            int[] componentTriangles,
            int[] componentTargets)
        {
            var source = _topology.Nodes[sourceId];
            if (!source.Active || source.SourceLocked)
            {
                return;
            }

            var component = source.ComponentId;
            if ((uint)component >= (uint)componentTriangles.Length
                || componentTriangles[component] <= componentTargets[component])
            {
                return;
            }

            foreach (var targetId in CopySorted(source.Edges, ref _edgeTargetBuffer))
            {
                var edge = source.Edges.GetValueOrDefault(targetId);
                var removedTriangles = edge.TriangleCount;
                if (removedTriangles <= 0
                    || componentTriangles[component] - removedTriangles < componentTargets[component])
                {
                    continue;
                }

                _estimatedEdges++;
                if ((_estimatedEdges & 0x3ff) == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                if (!TryAnalyzeCollapse(sourceId, targetId, edge, out var candidate, out var rejection))
                {
                    CountRejection(rejection);
                    continue;
                }

                var target = _topology.Nodes[targetId];
                var collapse = QueuedCollapse.CreateEstimate(
                    candidate.Cost,
                    sourceId,
                    targetId,
                    source.Revision,
                    target.Revision);
                _queue.Enqueue(collapse);
            }
        }

        private bool TryAnalyzeCollapse(
            int sourceId,
            int targetId,
            TopologyEdge edge,
            out AnalyticalCandidate candidate,
            out CandidateRejection rejection)
        {
            candidate = default;
            rejection = CandidateRejection.Topology;
            var source = _topology.Nodes[sourceId];
            var target = _topology.Nodes[targetId];
            if (!source.Active || !target.Active || source.SourceLocked || target.TargetLocked
                || target.Protected && target.ActiveWedges.Count != 1)
            {
                return false;
            }

            var sourceWedgeCount = source.ActiveWedges.Count;
            if (sourceWedgeCount < 1
                || sourceWedgeCount > target.ActiveWedges.Count
                || edge.TriangleCount < 1
                || edge.TriangleCount > sourceWedgeCount * 2L
                || edge.IsNonManifold
                || source.Triangles.Count <= edge.TriangleCount
                || !PreservesBoundaries(source, target, edge.HasBoundary)
                || !PreservesSubMeshBoundaries(source, target))
            {
                return false;
            }

            var localScale = MathF.Max(
                MathF.Min(source.ReferenceEdgeLength, target.ReferenceEdgeLength),
                _topology.Scale * 1e-6f);
            var edgeLengthSquared = Vector3.DistanceSquared(source.Position, target.Position);
            var maximumEdgeLength = localScale * MeshDecimationPolicy.MaxCollapseEdgeLengthFactor;
            if (edgeLengthSquared > maximumEdgeLength * maximumEdgeLength)
            {
                rejection = CandidateRejection.Geometry;
                return false;
            }

            candidate = new AnalyticalCandidate(
                source,
                target,
                edge,
                localScale,
                CalculateAnalyticalCost(source, target, edgeLengthSquared));
            return true;
        }

        private bool TryRefineCollapse(
            int sourceId,
            int targetId,
            out double cost,
            out CandidateRejection rejection)
        {
            cost = 0d;
            rejection = CandidateRejection.Topology;
            var currentEdge = _topology.Nodes[sourceId].Edges.GetValueOrDefault(targetId);
            if (!TryAnalyzeCollapse(sourceId, targetId, currentEdge, out var candidate, out rejection))
            {
                return false;
            }

            var source = candidate.Source;
            var target = candidate.Target;
            var edge = candidate.Edge;
            var edgeTriangleCount = edge.TriangleCount;
            var edgeTriangleBuffer = GetBuffer(edgeTriangleCount, ref _edgeTriangleBuffer);
            var foundEdgeTriangles = GetEdgeTriangles(sourceId, targetId, edgeTriangleBuffer);
            if (foundEdgeTriangles != edgeTriangleCount)
            {
                return false;
            }

            var edgeTriangles = edgeTriangleBuffer[..foundEdgeTriangles];
            if (!PreservesRequiredVertices(edgeTriangles)
                || !SatisfiesLinkCondition(source, target, edgeTriangles, out var commonNeighbors)
                || !PreservesValence(source, target, commonNeighbors)
                || !_wedgeAssignments.TryBuild(source, target, edgeTriangles, out var wedgeMap)
                || ((source.ActiveWedges.Count > 2
                        || target.ActiveWedges.Count > 2
                        || edgeTriangleCount > 2
                        || edge.HasCoincidentLayers)
                    && !_topology.PreservesMergedTopology(sourceId, targetId, wedgeMap, _validationSource)))
            {
                return false;
            }

            if (!TryEvaluateAttributes(wedgeMap, out var normalPenalty, out var skinningPenalty, out rejection))
            {
                return false;
            }

            var area = Math.Max(source.SurfaceArea, 1e-12d);
            var localScaleSquared = candidate.LocalScale * candidate.LocalScale;
            var attributeScale = localScaleSquared * area;
            cost = candidate.Cost
                 + (normalPenalty * attributeScale * MeshDecimationPolicy.NormalPenalty)
                 + (skinningPenalty * attributeScale * MeshDecimationPolicy.SkinningPenalty);

            if (!double.IsFinite(cost))
            {
                rejection = CandidateRejection.Geometry;
                return false;
            }

            rejection = CandidateRejection.None;
            return true;
        }

        private bool TryEvaluateCollapse(
            in QueuedCollapse collapse,
            in WedgeMap wedgeMap,
            out double cost,
            out CandidateRejection rejection)
        {
            cost = 0d;
            rejection = CandidateRejection.Geometry;
            var sourceId = collapse.Source;
            var targetId = collapse.Target;
            var source = _topology.Nodes[sourceId];
            var target = _topology.Nodes[targetId];
            var localScale = MathF.Max(
                MathF.Min(source.ReferenceEdgeLength, target.ReferenceEdgeLength),
                _topology.Scale * 1e-6f);
            var geometryPenalty = 0d;
            var uvPenalty = 0d;
            foreach (var triangleId in CopySorted(source.Triangles, ref _triangleBuffer))
            {
                ref readonly var triangle = ref _topology.Triangles[triangleId];
                if (!triangle.Active || triangle.ContainsNode(targetId))
                {
                    continue;
                }

                if (!TryEvaluateTriangleChange(
                        triangle,
                        sourceId,
                        targetId,
                        wedgeMap,
                        localScale,
                        out var triangleUvPenalty,
                        out var triangleGeometryPenalty))
                {
                    return false;
                }

                uvPenalty += triangleUvPenalty * triangle.CurrentArea;
                geometryPenalty += triangleGeometryPenalty;
            }

            var localScaleSquared = localScale * localScale;
            cost = collapse.Cost
                 + geometryPenalty
                 + (uvPenalty * localScaleSquared * MeshDecimationPolicy.UvPenalty);

            if (!double.IsFinite(cost))
            {
                return false;
            }

            rejection = CandidateRejection.None;
            return true;
        }

        private bool TryRestoreWedgeMap(
            TopologyNode source,
            TopologyNode target,
            out WedgeMap wedgeMap)
        {
            wedgeMap = default;
            var edge = source.Edges.GetValueOrDefault(target.Id);
            if (edge.TriangleCount < 1)
            {
                return false;
            }

            var edgeTriangles = GetBuffer(edge.TriangleCount, ref _edgeTriangleBuffer);
            var foundEdgeTriangles = GetEdgeTriangles(source.Id, target.Id, edgeTriangles);
            return foundEdgeTriangles == edge.TriangleCount
                && _wedgeAssignments.TryBuild(source, target, edgeTriangles[..foundEdgeTriangles], out wedgeMap);
        }

        private static double CalculateAnalyticalCost(
            TopologyNode source,
            TopologyNode target,
            float edgeLengthSquared)
        {
            var combinedQuadric = source.Quadric + target.Quadric;
            var quadricError = Math.Max(0d, combinedQuadric.Evaluate(target.Position));
            var area = Math.Max(source.SurfaceArea, 1e-12d);
            return quadricError + (edgeLengthSquared * area * MeshDecimationPolicy.EdgeLengthPenalty);
        }

        private bool PreservesRequiredVertices(ReadOnlySpan<int> removedTriangles)
        {
            var requiredVertices = _topology.RequiredVertices;
            if (requiredVertices == null)
            {
                return true;
            }

            foreach (var triangleId in removedTriangles)
            {
                ref readonly var triangle = ref _topology.Triangles[triangleId];
                if (!RemainsReferenced(triangle.Render0, requiredVertices, removedTriangles)
                    || !RemainsReferenced(triangle.Render1, requiredVertices, removedTriangles)
                    || !RemainsReferenced(triangle.Render2, requiredVertices, removedTriangles))
                {
                    return false;
                }
            }

            return true;
        }

        private bool RemainsReferenced(
            int render,
            IReadOnlyList<bool> requiredVertices,
            ReadOnlySpan<int> removedTriangles)
        {
            if (!requiredVertices[render])
            {
                return true;
            }

            var node = _topology.Nodes[_topology.VertexNodes[render]];
            foreach (var triangleId in node.Triangles)
            {
                ref readonly var triangle = ref _topology.Triangles[triangleId];
                if (triangle.Active
                    && !removedTriangles.Contains(triangleId)
                    && triangle.ContainsRender(render))
                {
                    return true;
                }
            }

            return false;
        }

        private int GetEdgeTriangles(int source, int target, Span<int> output)
        {
            var node = _topology.Nodes[source].Triangles.Count <= _topology.Nodes[target].Triangles.Count
                ? _topology.Nodes[source]
                : _topology.Nodes[target];
            var count = 0;
            foreach (var triangleId in node.Triangles)
            {
                ref readonly var triangle = ref _topology.Triangles[triangleId];
                if (triangle.Active && triangle.ContainsNode(source) && triangle.ContainsNode(target))
                {
                    if (count < output.Length)
                    {
                        output[count] = triangleId;
                    }

                    count++;
                }
            }

            output[..Math.Min(count, output.Length)].Sort();

            return count;
        }

        private bool SatisfiesLinkCondition(
            TopologyNode source,
            TopologyNode target,
            ReadOnlySpan<int> edgeTriangles,
            out int oppositeCount)
        {
            var opposites = GetBuffer(edgeTriangles.Length, ref _oppositeNodeBuffer);
            for (var index = 0; index < edgeTriangles.Length; index++)
            {
                var triangleId = edgeTriangles[index];
                ref readonly var triangle = ref _topology.Triangles[triangleId];
                opposites[index] = triangle.Node0 != source.Id && triangle.Node0 != target.Id
                    ? triangle.Node0
                    : triangle.Node1 != source.Id && triangle.Node1 != target.Id
                        ? triangle.Node1
                        : triangle.Node2;
            }

            opposites.Sort();
            oppositeCount = opposites.Length == 0 ? 0 : 1;
            for (var index = 1; index < opposites.Length; index++)
            {
                oppositeCount += opposites[index] != opposites[index - 1] ? 1 : 0;
            }

            if (source.Edges.Count <= target.Edges.Count)
            {
                return HasExpectedCommonNeighbors(
                    source.Edges,
                    target.Edges,
                    target.Id,
                    oppositeCount);
            }

            return HasExpectedCommonNeighbors(
                target.Edges,
                source.Edges,
                source.Id,
                oppositeCount);
        }

        private static bool HasExpectedCommonNeighbors(
            in TopologyEdgeMap edges,
            in TopologyEdgeMap otherEdges,
            int excludedNode,
            int expectedCount)
        {
            var commonNeighbors = 0;
            foreach (var neighbor in edges.Keys)
            {
                if (neighbor != excludedNode && otherEdges.ContainsKey(neighbor))
                {
                    commonNeighbors++;
                    if (commonNeighbors > expectedCount)
                    {
                        return false;
                    }
                }
            }

            return commonNeighbors == expectedCount;
        }

        private static bool PreservesBoundaries(TopologyNode source, TopologyNode target, bool boundaryEdge)
            => !source.IsBoundary || target.IsBoundary && boundaryEdge;

        private static bool PreservesSubMeshBoundaries(TopologyNode source, TopologyNode target)
            => source.SubMeshes.IsSubsetOf(target.SubMeshes);

        private static bool PreservesValence(TopologyNode source, TopologyNode target, int commonNeighbors)
        {
            var valence = source.Edges.Count + target.Edges.Count - commonNeighbors - 2;
            var currentMax = Math.Max(source.Edges.Count, target.Edges.Count);
            return valence <= MeshDecimationPolicy.MaxValence || valence < currentMax;
        }

        private bool TryEvaluateTriangleChange(
            in TopologyTriangle triangle,
            int source,
            int target,
            in WedgeMap wedgeMap,
            float localScale,
            out double uvPenalty,
            out double geometryPenalty)
        {
            uvPenalty = 0d;
            geometryPenalty = 0d;
            var node0 = triangle.Node0 == source ? target : triangle.Node0;
            var node1 = triangle.Node1 == source ? target : triangle.Node1;
            var node2 = triangle.Node2 == source ? target : triangle.Node2;
            if (node0 == node1 || node1 == node2 || node2 == node0)
            {
                return false;
            }

            var p0 = _topology.Nodes[node0].Position;
            var p1 = _topology.Nodes[node1].Position;
            var p2 = _topology.Nodes[node2].Position;
            if (!MeshTopology.TryCalculateFace(p0, p1, p2, _topology.AreaEpsilon, out var normal, out var area))
            {
                return false;
            }

            if (Vector3.Dot(triangle.CurrentNormal, normal) < MeshDecimationPolicy.MinCurrentFaceNormalSimilarity
                || Vector3.Dot(triangle.ReferenceNormal, normal) < MeshDecimationPolicy.MinReferenceFaceNormalSimilarity)
            {
                return false;
            }

            var oldP0 = _topology.Nodes[triangle.Node0].Position;
            var oldP1 = _topology.Nodes[triangle.Node1].Position;
            var oldP2 = _topology.Nodes[triangle.Node2].Position;
            var oldAspect = MeshTopology.AspectRatio(oldP0, oldP1, oldP2, triangle.CurrentArea);
            var newAspect = MeshTopology.AspectRatio(p0, p1, p2, area);
            if (newAspect > MeshDecimationPolicy.MaxTriangleAspectRatio
                && newAspect > oldAspect * MeshDecimationPolicy.MaxTriangleAspectGrowth)
            {
                return false;
            }

            var aspectGrowth = Math.Max(0d, newAspect - oldAspect);
            geometryPenalty = aspectGrowth
                * localScale
                * localScale
                * triangle.CurrentArea
                * 0.001d;
            if (_topology.Input.ClearanceConstraint is { } clearanceConstraint)
            {
                if (!clearanceConstraint.TryEvaluate(
                        triangle.Id,
                        p0,
                        p1,
                        p2,
                        triangle.CurrentArea,
                        out var clearancePenalty))
                {
                    return false;
                }

                geometryPenalty += clearancePenalty;
            }

            var textureCoordinates = _topology.Input.TextureCoordinates;
            if (textureCoordinates == null)
            {
                return true;
            }

            var sourceCorner = triangle.Node0 == source ? 0 : triangle.Node1 == source ? 1 : 2;
            var render0 = sourceCorner == 0 ? wedgeMap.Map(triangle.Render0) : triangle.Render0;
            var render1 = sourceCorner == 1 ? wedgeMap.Map(triangle.Render1) : triangle.Render1;
            var render2 = sourceCorner == 2 ? wedgeMap.Map(triangle.Render2) : triangle.Render2;
            var newUvArea = MeshTopology.SignedUvArea(
                textureCoordinates[render0],
                textureCoordinates[render1],
                textureCoordinates[render2]);
            var referenceMagnitude = MathF.Abs(triangle.ReferenceUvArea);
            var currentMagnitude = MathF.Abs(triangle.CurrentUvArea);
            var newMagnitude = MathF.Abs(newUvArea);
            var uvEpsilon = MathF.Max(referenceMagnitude * 1e-6f, 1e-10f);

            if (referenceMagnitude > uvEpsilon
                && (newMagnitude < referenceMagnitude * MeshDecimationPolicy.MinUvAreaRatio
                    || MathF.Sign(newUvArea) != MathF.Sign(triangle.ReferenceUvArea)))
            {
                return false;
            }

            if (currentMagnitude > uvEpsilon && newMagnitude < currentMagnitude * MeshDecimationPolicy.MinUvAreaRatio)
            {
                return false;
            }

            if (!PreservesUvEdges(
                    sourceCorner,
                    _topology.CurrentUvEdgeLengths![triangle.Id],
                    textureCoordinates[render0],
                    textureCoordinates[render1],
                    textureCoordinates[render2]))
            {
                return false;
            }

            uvPenalty = Math.Min(10d, Math.Abs(Math.Log((newMagnitude + uvEpsilon) / (currentMagnitude + uvEpsilon))));
            return true;
        }

        private static bool PreservesUvEdges(
            int sourceCorner,
            Vector3 currentLengths,
            Vector2 next0,
            Vector2 next1,
            Vector2 next2)
            => sourceCorner switch
            {
                0 => PreservesUvEdge(currentLengths.X, next0, next1)
                    && PreservesUvEdge(currentLengths.Z, next2, next0),
                1 => PreservesUvEdge(currentLengths.X, next0, next1)
                    && PreservesUvEdge(currentLengths.Y, next1, next2),
                _ => PreservesUvEdge(currentLengths.Y, next1, next2)
                    && PreservesUvEdge(currentLengths.Z, next2, next0),
            };

        private static bool PreservesUvEdge(float currentLength, Vector2 next0, Vector2 next1)
        {
            if (!float.IsFinite(currentLength) || currentLength <= 1e-8f)
            {
                return true;
            }

            var nextLength = Vector2.Distance(next0, next1);
            var ratio = nextLength / currentLength;
            return float.IsFinite(ratio)
                && ratio >= MeshDecimationPolicy.MinUvEdgeRatio
                && ratio <= MeshDecimationPolicy.MaxUvEdgeRatio;
        }

        private bool TryEvaluateAttributes(
            in WedgeMap wedgeMap,
            out double normalPenalty,
            out double skinningPenalty,
            out CandidateRejection rejection)
        {
            normalPenalty = 0d;
            skinningPenalty = 0d;
            rejection = CandidateRejection.None;
            for (var pair = 0; pair < wedgeMap.Count; pair++)
            {
                var source = wedgeMap.SourceAt(pair);
                var target = wedgeMap.TargetAt(pair);
                if (_topology.Input.Normals != null)
                {
                    var sourceNormal = _topology.Input.Normals[source];
                    var targetNormal = _topology.Input.Normals[target];
                    if (sourceNormal.LengthSquared() > 1e-12f && targetNormal.LengthSquared() > 1e-12f)
                    {
                        var similarity = Vector3.Dot(Vector3.Normalize(sourceNormal), Vector3.Normalize(targetNormal));
                        if (!float.IsFinite(similarity) || similarity < MeshDecimationPolicy.MinNormalSimilarity)
                        {
                            rejection = CandidateRejection.Attributes;
                            return false;
                        }

                        var difference = 1d - Math.Clamp(similarity, -1f, 1f);
                        normalPenalty += difference * difference;
                    }
                }

                if (_topology.Input.Skinning != null)
                {
                    var similarity = _topology.Input.Skinning[source].Similarity(_topology.Input.Skinning[target]);
                    if (similarity < MeshDecimationPolicy.MinSkinningSimilarity)
                    {
                        rejection = CandidateRejection.Skinning;
                        return false;
                    }

                    var difference = 1d - similarity;
                    skinningPenalty += difference * difference;
                }
            }

            return true;
        }

        private void PerformCollapse(int sourceId, int targetId, in WedgeMap wedgeMap)
        {
            var source = _topology.Nodes[sourceId];
            var target = _topology.Nodes[targetId];
            var affected = _affectedNodes;
            affected.Clear();
            foreach (var neighbor in source.Edges.Keys)
            {
                affected.Add(neighbor);
            }
            foreach (var neighbor in target.Edges.Keys)
            {
                affected.Add(neighbor);
            }
            affected.Add(sourceId);
            affected.Add(targetId);

            foreach (var triangleId in CopySorted(source.Triangles, ref _triangleBuffer))
            {
                ref var triangle = ref _topology.Triangles[triangleId];
                if (!triangle.Active)
                {
                    continue;
                }

                _topology.Nodes[triangle.Node0].Triangles.Remove(triangleId);
                _topology.Nodes[triangle.Node1].Triangles.Remove(triangleId);
                _topology.Nodes[triangle.Node2].Triangles.Remove(triangleId);

                triangle.ReplaceNode(sourceId, targetId, wedgeMap);
                var p0 = _topology.Nodes[triangle.Node0].Position;
                var p1 = _topology.Nodes[triangle.Node1].Position;
                var p2 = _topology.Nodes[triangle.Node2].Position;
                if (triangle.Node0 == triangle.Node1 || triangle.Node1 == triangle.Node2 || triangle.Node2 == triangle.Node0
                    || !MeshTopology.TryCalculateFace(p0, p1, p2, _topology.AreaEpsilon, out var normal, out var area))
                {
                    triangle.Active = false;
                    _topology.ActiveTriangleCount--;
                    continue;
                }

                triangle.CurrentNormal = normal;
                triangle.CurrentArea = area;
                if (_topology.Input.TextureCoordinates is { } textureCoordinates)
                {
                    var uv0 = textureCoordinates[triangle.Render0];
                    var uv1 = textureCoordinates[triangle.Render1];
                    var uv2 = textureCoordinates[triangle.Render2];
                    triangle.CurrentUvArea = MeshTopology.SignedUvArea(uv0, uv1, uv2);
                    _topology.CurrentUvEdgeLengths![triangleId] = MeshTopology.CalculateUvEdgeLengths(uv0, uv1, uv2);
                }

                _topology.Nodes[triangle.Node0].Triangles.Add(triangleId);
                _topology.Nodes[triangle.Node1].Triangles.Add(triangleId);
                _topology.Nodes[triangle.Node2].Triangles.Add(triangleId);
                affected.Add(triangle.Node0);
                affected.Add(triangle.Node1);
                affected.Add(triangle.Node2);
            }

            target.Quadric += source.Quadric;
            target.SurfaceArea += source.SurfaceArea;
            target.ReferenceEdgeLength = MathF.Min(target.ReferenceEdgeLength, source.ReferenceEdgeLength);
            source.Active = false;
            source.Triangles.Clear();
            source.Edges.Clear();
            source.SubMeshes.Clear();
            source.ActiveWedges.Clear();

            _topology.RebuildMetadata(affected);
            foreach (var nodeId in affected)
            {
                _topology.Nodes[nodeId].Revision++;
            }

        }

        private static ReadOnlySpan<int> CopySorted(ICollection<int> values, ref int[] buffer)
        {
            var sorted = GetBuffer(values.Count, ref buffer);
            values.CopyTo(buffer, 0);
            sorted.Sort();
            return sorted;
        }

        private static ReadOnlySpan<int> CopySorted(in TopologyTriangleSet values, ref int[] buffer)
        {
            var sorted = GetBuffer(values.Count, ref buffer);
            values.CopySortedTo(sorted);
            return sorted;
        }

        private static ReadOnlySpan<int> CopySorted(in TopologyEdgeMap values, ref int[] buffer)
        {
            var sorted = GetBuffer(values.Count, ref buffer);
            values.CopySortedKeysTo(sorted);
            return sorted;
        }

        private static Span<int> GetBuffer(int count, ref int[] buffer)
        {
            if (buffer.Length < count)
            {
                Array.Resize(ref buffer, Math.Max(count, buffer.Length * 2));
            }

            return buffer.AsSpan(0, count);
        }

        private void CountRejection(CandidateRejection rejection)
        {
            switch (rejection)
            {
                case CandidateRejection.Topology:
                    _rejectedTopology++;
                    break;
                case CandidateRejection.Geometry:
                    _rejectedGeometry++;
                    break;
                case CandidateRejection.Attributes:
                    _rejectedAttributes++;
                    break;
                case CandidateRejection.Skinning:
                    _rejectedSkinning++;
                    break;
            }
        }
    }

    private enum CandidateRejection
    {
        None,
        Topology,
        Geometry,
        Attributes,
        Skinning,
    }

    private readonly record struct AnalyticalCandidate(
        TopologyNode Source,
        TopologyNode Target,
        TopologyEdge Edge,
        float LocalScale,
        double Cost);
}
