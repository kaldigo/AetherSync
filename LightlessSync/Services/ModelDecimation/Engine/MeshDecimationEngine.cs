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

        var decimator = new Decimator(topology, cancellationToken);
        decimator.Run(targetTriangles);
        var indices = topology.BuildOutputIndices();
        var outputTriangles = indices.Sum(static subMesh => subMesh.Length / 3);
        if (outputTriangles <= 0 || outputTriangles >= activeSourceTriangles)
        {
            reason = "No safe triangle reduction was found.";
            return false;
        }

        if (!MeshDecimationOutputValidator.TryValidate(input, indices, out reason))
        {
            return false;
        }

        var stats = decimator.BuildStats(outputTriangles, topology.CountOutputVertices());
        output = new MeshDecimationOutput(indices, stats);
        reason = null;
        return true;
    }

    private sealed class Decimator
    {
        private readonly MeshTopology _topology;
        private readonly CancellationToken _cancellationToken;
        private readonly PriorityQueue<QueuedCollapse, CollapsePriority> _queue = new();

        private int _collapsedEdges;
        private int _dequeuedCandidates;
        private int _evaluatedEdges;
        private int _rejectedTopology;
        private int _rejectedGeometry;
        private int _rejectedAttributes;
        private int _rejectedSkinning;

        public Decimator(MeshTopology topology, CancellationToken cancellationToken)
        {
            _topology = topology;
            _cancellationToken = cancellationToken;
        }

        public void Run(int targetTriangles)
        {
            var componentTriangles = _topology.Components.Select(static component => component.SourceTriangles).ToArray();
            var componentTargets = BuildComponentTargets(targetTriangles);
            for (var node = 0; node < _topology.Nodes.Length; node++)
            {
                if ((node & 0x3ff) == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                EnqueueNode(node);
            }

            while (_topology.ActiveTriangleCount > targetTriangles && _queue.TryDequeue(out var collapse, out _))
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

                var affected = PerformCollapse(collapse.Source, collapse.Target, collapse.WedgeMap);
                componentTriangles[component] -= removedTriangles;
                _collapsedEdges++;
                foreach (var node in affected.Order())
                {
                    EnqueueNode(node);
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
            return _topology.Components
                .Select(component => component.Locked
                    ? component.SourceTriangles
                    : Math.Max(1, (int)Math.Floor(component.SourceTriangles * ratio)))
                .ToArray();
        }

        public MeshDecimationStats BuildStats(int outputTriangles, int outputVertices)
            => new(
                _topology.SourceTriangleCount,
                outputTriangles,
                _topology.Input.Positions.Length,
                outputVertices,
                _collapsedEdges,
                _evaluatedEdges,
                _rejectedTopology,
                _rejectedGeometry,
                _rejectedAttributes,
                _rejectedSkinning,
                _topology.LockedComponents,
                _topology.NonManifoldEdges);

        private void EnqueueNode(int sourceId)
        {
            var source = _topology.Nodes[sourceId];
            if (!source.Active || source.SourceLocked)
            {
                return;
            }

            foreach (var targetId in source.Edges.Keys.Order())
            {
                _evaluatedEdges++;
                if ((_evaluatedEdges & 0x3ff) == 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                }

                if (!TryEvaluateCollapse(sourceId, targetId, out var wedgeMap, out var cost, out var rejection))
                {
                    CountRejection(rejection);
                    continue;
                }

                var target = _topology.Nodes[targetId];
                var collapse = new QueuedCollapse(
                    sourceId,
                    targetId,
                    source.Revision,
                    target.Revision,
                    wedgeMap);
                _queue.Enqueue(collapse, new CollapsePriority(cost, sourceId, targetId));
            }
        }

        private bool TryEvaluateCollapse(
            int sourceId,
            int targetId,
            out WedgeMap wedgeMap,
            out double cost,
            out CandidateRejection rejection)
        {
            wedgeMap = default;
            cost = 0d;
            rejection = CandidateRejection.Topology;

            var source = _topology.Nodes[sourceId];
            var target = _topology.Nodes[targetId];
            if (!source.Active || !target.Active || source.SourceLocked || target.TargetLocked
                || target.Protected && target.ActiveWedges.Count != 1)
            {
                return false;
            }

            var edge = source.Edges.GetValueOrDefault(targetId);
            var edgeTriangleCount = edge.TriangleCount;
            if (edgeTriangleCount < 1 || edgeTriangleCount > MeshDecimationPolicy.MaxEdgeTriangles || edge.IsNonManifold)
            {
                return false;
            }

            Span<int> edgeTriangleBuffer = stackalloc int[MeshDecimationPolicy.MaxEdgeTriangles];
            var foundEdgeTriangles = GetEdgeTriangles(sourceId, targetId, edgeTriangleBuffer);
            if (foundEdgeTriangles != edgeTriangleCount)
            {
                return false;
            }

            var edgeTriangles = edgeTriangleBuffer[..foundEdgeTriangles];
            if (!PreservesProtectedVertices(edgeTriangles)
                || !TryBuildWedgeMap(source, target, edgeTriangles, out wedgeMap)
                || !SatisfiesLinkCondition(source, target, edgeTriangles, out var commonNeighbors)
                || !PreservesBoundaries(source, target, edge.HasBoundary)
                || !PreservesSubMeshBoundaries(source, target)
                || !PreservesValence(source, target, commonNeighbors)
                || ((edgeTriangleCount > 2 || edge.HasCoincidentLayers)
                    && !_topology.PreservesMergedEdgeIncidence(sourceId, targetId, wedgeMap)))
            {
                return false;
            }

            var survivingSourceFaces = source.Triangles.Count - edgeTriangles.Length;
            if (survivingSourceFaces < 1)
            {
                return false;
            }

            var localScale = MathF.Max(
                MathF.Min(source.ReferenceEdgeLength, target.ReferenceEdgeLength),
                _topology.Scale * 1e-6f);
            var geometryPenalty = 0d;
            var uvPenalty = 0d;
            foreach (var triangleId in source.Triangles.Order())
            {
                var triangle = _topology.Triangles[triangleId];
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
                    rejection = CandidateRejection.Geometry;
                    return false;
                }

                uvPenalty += triangleUvPenalty * triangle.CurrentArea;
                geometryPenalty += triangleGeometryPenalty;
            }

            if (!TryEvaluateAttributes(wedgeMap, out var normalPenalty, out var skinningPenalty, out rejection))
            {
                return false;
            }

            var combinedQuadric = source.Quadric + target.Quadric;
            var quadricError = Math.Max(0d, combinedQuadric.Evaluate(target.Position));
            var edgeLengthSquared = Vector3.DistanceSquared(source.Position, target.Position);
            var maximumEdgeLength = localScale * MeshDecimationPolicy.MaxCollapseEdgeLengthFactor;
            if (edgeLengthSquared > maximumEdgeLength * maximumEdgeLength)
            {
                rejection = CandidateRejection.Geometry;
                return false;
            }

            var area = Math.Max(source.SurfaceArea, 1e-12d);
            var localScaleSquared = localScale * localScale;
            var attributeScale = localScaleSquared * area;
            cost = quadricError
                 + (edgeLengthSquared * area * MeshDecimationPolicy.EdgeLengthPenalty)
                 + geometryPenalty
                 + (normalPenalty * attributeScale * MeshDecimationPolicy.NormalPenalty)
                 + (skinningPenalty * attributeScale * MeshDecimationPolicy.SkinningPenalty)
                 + (uvPenalty * localScaleSquared * MeshDecimationPolicy.UvPenalty);

            if (!double.IsFinite(cost))
            {
                rejection = CandidateRejection.Geometry;
                return false;
            }

            rejection = CandidateRejection.None;
            return true;
        }

        private bool PreservesProtectedVertices(ReadOnlySpan<int> removedTriangles)
        {
            var protectedVertices = _topology.Input.ProtectedVertices;
            if (protectedVertices == null)
            {
                return true;
            }

            foreach (var triangleId in removedTriangles)
            {
                var triangle = _topology.Triangles[triangleId];
                if (!RemainsReferenced(triangle.Render0, protectedVertices, removedTriangles)
                    || !RemainsReferenced(triangle.Render1, protectedVertices, removedTriangles)
                    || !RemainsReferenced(triangle.Render2, protectedVertices, removedTriangles))
                {
                    return false;
                }
            }

            return true;
        }

        private bool RemainsReferenced(
            int render,
            IReadOnlyList<bool> protectedVertices,
            ReadOnlySpan<int> removedTriangles)
        {
            if (!protectedVertices[render])
            {
                return true;
            }

            var node = _topology.Nodes[_topology.VertexNodes[render]];
            foreach (var triangleId in node.Triangles)
            {
                var triangle = _topology.Triangles[triangleId];
                if (triangle.Active
                    && !removedTriangles.Contains(triangleId)
                    && triangle.ContainsRender(render))
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryBuildWedgeMap(
            TopologyNode source,
            TopologyNode target,
            ReadOnlySpan<int> edgeTriangles,
            out WedgeMap map)
        {
            map = default;
            if (source.ActiveWedges.Count == 0
                || source.ActiveWedges.Count > target.ActiveWedges.Count
                || source.ActiveWedges.Count > MeshDecimationPolicy.MaxWedgesPerPosition)
            {
                return false;
            }

            Span<int> sources = stackalloc int[MeshDecimationPolicy.MaxWedgesPerPosition];
            Span<int> targets = stackalloc int[MeshDecimationPolicy.MaxWedgesPerPosition];
            var count = 0;
            foreach (var sourceWedge in source.ActiveWedges)
            {
                sources[count++] = sourceWedge;
            }

            if (count == 2 && sources[1] < sources[0])
            {
                (sources[0], sources[1]) = (sources[1], sources[0]);
            }

            for (var sourceIndex = 0; sourceIndex < count; sourceIndex++)
            {
                var sourceWedge = sources[sourceIndex];
                var targetWedge = -1;
                for (var edgeIndex = 0; edgeIndex < edgeTriangles.Length; edgeIndex++)
                {
                    var triangleId = edgeTriangles[edgeIndex];
                    var triangle = _topology.Triangles[triangleId];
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

                for (var i = 0; i < sourceIndex; i++)
                {
                    if (targets[i] == targetWedge)
                    {
                        return false;
                    }
                }

                targets[sourceIndex] = targetWedge;
            }

            map = count == 1
                ? new WedgeMap(sources[0], targets[0])
                : new WedgeMap(sources[0], targets[0], sources[1], targets[1]);
            return true;
        }

        private int GetEdgeTriangles(int source, int target, Span<int> output)
        {
            var node = _topology.Nodes[source].Triangles.Count <= _topology.Nodes[target].Triangles.Count
                ? _topology.Nodes[source]
                : _topology.Nodes[target];
            var count = 0;
            foreach (var triangleId in node.Triangles)
            {
                var triangle = _topology.Triangles[triangleId];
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
            Span<int> opposites = stackalloc int[MeshDecimationPolicy.MaxEdgeTriangles];
            oppositeCount = 0;
            for (var index = 0; index < edgeTriangles.Length; index++)
            {
                var triangleId = edgeTriangles[index];
                var triangle = _topology.Triangles[triangleId];
                var opposite = triangle.Node0 != source.Id && triangle.Node0 != target.Id
                    ? triangle.Node0
                    : triangle.Node1 != source.Id && triangle.Node1 != target.Id
                        ? triangle.Node1
                        : triangle.Node2;
                var duplicate = false;
                for (var i = 0; i < oppositeCount; i++)
                {
                    if (opposites[i] == opposite)
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                {
                    opposites[oppositeCount++] = opposite;
                }
            }

            var sourceEdges = source.Edges;
            var targetEdges = target.Edges;
            var edges = sourceEdges.Count <= targetEdges.Count ? sourceEdges : targetEdges;
            var otherEdges = ReferenceEquals(edges, sourceEdges) ? targetEdges : sourceEdges;
            var excludedNode = ReferenceEquals(edges, sourceEdges) ? target.Id : source.Id;
            var commonNeighbors = 0;
            foreach (var neighbor in edges.Keys)
            {
                if (neighbor != excludedNode && otherEdges.ContainsKey(neighbor))
                {
                    commonNeighbors++;
                    if (commonNeighbors > oppositeCount)
                    {
                        return false;
                    }
                }
            }

            return commonNeighbors == oppositeCount;
        }

        private bool PreservesBoundaries(TopologyNode source, TopologyNode target, bool boundaryEdge)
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
            TopologyTriangle triangle,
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

            var textureCoordinates = _topology.Input.TextureCoordinates;
            if (textureCoordinates == null)
            {
                return true;
            }

            var render0 = triangle.Node0 == source ? wedgeMap.Map(triangle.Render0) : triangle.Render0;
            var render1 = triangle.Node1 == source ? wedgeMap.Map(triangle.Render1) : triangle.Render1;
            var render2 = triangle.Node2 == source ? wedgeMap.Map(triangle.Render2) : triangle.Render2;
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
                    textureCoordinates[triangle.Render0],
                    textureCoordinates[triangle.Render1],
                    textureCoordinates[triangle.Render2],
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
            Vector2 old0,
            Vector2 old1,
            Vector2 old2,
            Vector2 next0,
            Vector2 next1,
            Vector2 next2)
            => PreservesUvEdge(old0, old1, next0, next1)
            && PreservesUvEdge(old1, old2, next1, next2)
            && PreservesUvEdge(old2, old0, next2, next0);

        private static bool PreservesUvEdge(Vector2 old0, Vector2 old1, Vector2 next0, Vector2 next1)
        {
            var oldLength = Vector2.Distance(old0, old1);
            if (!float.IsFinite(oldLength) || oldLength <= 1e-8f)
            {
                return true;
            }

            var nextLength = Vector2.Distance(next0, next1);
            var ratio = nextLength / oldLength;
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
                var source = pair == 0 ? wedgeMap.Source0 : wedgeMap.Source1;
                var target = pair == 0 ? wedgeMap.Target0 : wedgeMap.Target1;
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

        private HashSet<int> PerformCollapse(int sourceId, int targetId, in WedgeMap wedgeMap)
        {
            var source = _topology.Nodes[sourceId];
            var target = _topology.Nodes[targetId];
            var affected = new HashSet<int>(source.Edges.Keys);
            affected.UnionWith(target.Edges.Keys);
            affected.Add(sourceId);
            affected.Add(targetId);

            foreach (var triangleId in source.Triangles.Order().ToArray())
            {
                var triangle = _topology.Triangles[triangleId];
                if (!triangle.Active)
                {
                    continue;
                }

                _topology.Nodes[triangle.Node0].Triangles.Remove(triangleId);
                _topology.Nodes[triangle.Node1].Triangles.Remove(triangleId);
                _topology.Nodes[triangle.Node2].Triangles.Remove(triangleId);

                triangle.ReplaceNode(sourceId, targetId, wedgeMap);
                if (triangle.Node0 == triangle.Node1 || triangle.Node1 == triangle.Node2 || triangle.Node2 == triangle.Node0
                    || !MeshTopology.TryCalculateFace(
                        _topology.Nodes[triangle.Node0].Position,
                        _topology.Nodes[triangle.Node1].Position,
                        _topology.Nodes[triangle.Node2].Position,
                        _topology.AreaEpsilon,
                        out var normal,
                        out var area))
                {
                    triangle.Active = false;
                    _topology.ActiveTriangleCount--;
                    continue;
                }

                triangle.CurrentNormal = normal;
                triangle.CurrentArea = area;
                if (_topology.Input.TextureCoordinates != null)
                {
                    triangle.CurrentUvArea = MeshTopology.SignedUvArea(
                        _topology.Input.TextureCoordinates[triangle.Render0],
                        _topology.Input.TextureCoordinates[triangle.Render1],
                        _topology.Input.TextureCoordinates[triangle.Render2]);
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

            return affected;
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

    private readonly record struct QueuedCollapse(
        int Source,
        int Target,
        int SourceRevision,
        int TargetRevision,
        WedgeMap WedgeMap);

    private readonly record struct CollapsePriority(double Cost, int Source, int Target) : IComparable<CollapsePriority>
    {
        public static bool operator <(CollapsePriority left, CollapsePriority right)
            => left.CompareTo(right) < 0;

        public static bool operator <=(CollapsePriority left, CollapsePriority right)
            => left.CompareTo(right) <= 0;

        public static bool operator >(CollapsePriority left, CollapsePriority right)
            => left.CompareTo(right) > 0;

        public static bool operator >=(CollapsePriority left, CollapsePriority right)
            => left.CompareTo(right) >= 0;

        public int CompareTo(CollapsePriority other)
        {
            var comparison = Cost.CompareTo(other.Cost);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = Source.CompareTo(other.Source);
            return comparison != 0 ? comparison : Target.CompareTo(other.Target);
        }
    }
}
