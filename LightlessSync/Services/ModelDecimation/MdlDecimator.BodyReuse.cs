using Microsoft.Extensions.Logging;
using MsLogger = Microsoft.Extensions.Logging.ILogger;
using Vector3d = Nanomesh.Vector3;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private sealed class MeshBodyDistanceFieldCache
    {
        private readonly object _sync = new();
        private readonly Vector3d[] _meshPositions;
        private readonly BodyCollisionData _bodyCollision;
        private readonly DecimationGpuContext? _gpuContext;
        private readonly object? _gpuStepSync;
        private readonly MsLogger _logger;

        private readonly Dictionary<int, PlannedBodyDistanceQuery> _plannedQueriesByBits = [];
        private readonly Dictionary<(int QueryBits, int ComponentPlanIndex), float[]?> _componentDistanceSqByQueryAndPlanIndex = [];

        public MeshBodyDistanceFieldCache(
            Vector3d[] meshPositions,
            BodyCollisionData bodyCollision,
            DecimationGpuContext? gpuContext,
            object? gpuStepSync,
            MsLogger logger)
        {
            _meshPositions = meshPositions;
            _bodyCollision = bodyCollision;
            _gpuContext = gpuContext;
            _gpuStepSync = gpuStepSync;
            _logger = logger;
        }

        public void RegisterComponent(int componentPlanIndex, int[] componentGlobalVertexIndices, float? baseQueryDistance)
        {
            if (componentPlanIndex < 0
                || componentGlobalVertexIndices.Length == 0
                || !baseQueryDistance.HasValue
                || baseQueryDistance.Value <= 0f)
            {
                return;
            }

            lock (_sync)
            {
                var queryBits = BitConverter.SingleToInt32Bits(baseQueryDistance.Value);
                if (!_plannedQueriesByBits.TryGetValue(queryBits, out var plannedQuery))
                {
                    plannedQuery = new PlannedBodyDistanceQuery(baseQueryDistance.Value);
                    _plannedQueriesByBits.Add(queryBits, plannedQuery);
                }

                plannedQuery.RegisterComponent(componentPlanIndex, componentGlobalVertexIndices, _meshPositions.Length);
            }
        }

        public float[]? BuildComponentDistances(
            int componentPlanIndex,
            Vector3d[] componentPositions,
            float queryDistance)
        {
            if (componentPositions.Length == 0 || queryDistance <= 0f)
            {
                return null;
            }

            lock (_sync)
            {
                var queryBits = BitConverter.SingleToInt32Bits(queryDistance);
                if (_plannedQueriesByBits.TryGetValue(queryBits, out var plannedQuery)
                    && plannedQuery.TryBuildComponentDistances(componentPlanIndex, this, out var plannedDistances))
                {
                    return plannedDistances;
                }

                return GetOrBuildComponentDistances(componentPlanIndex, componentPositions, queryBits, queryDistance);
            }
        }

        private float[]? GetOrBuildComponentDistances(
            int componentPlanIndex,
            Vector3d[] componentPositions,
            int queryBits,
            float queryDistance)
        {
            if (componentPlanIndex < 0)
            {
                return null;
            }

            var cacheKey = (queryBits, componentPlanIndex);
            if (_componentDistanceSqByQueryAndPlanIndex.TryGetValue(cacheKey, out var cachedDistanceSq))
            {
                return cachedDistanceSq;
            }

            var computedDistanceSq = ComputeDistanceSq(componentPositions, queryDistance);
            _componentDistanceSqByQueryAndPlanIndex[cacheKey] = computedDistanceSq;
            return computedDistanceSq;
        }

        private float[]? ComputeDistanceSq(Vector3d[] positions, float queryDistance)
        {
            if (_gpuContext == null || _gpuStepSync == null)
            {
                return _bodyCollision.ComputeDistanceSq(positions, queryDistance, _gpuContext, _logger);
            }

            lock (_gpuStepSync)
            {
                return _bodyCollision.ComputeDistanceSq(positions, queryDistance, _gpuContext, _logger);
            }
        }

        private sealed class PlannedBodyDistanceQuery
        {
            private readonly float _queryDistance;
            private readonly Dictionary<int, int[]> _globalVertexIndicesByPlanIndex = [];
            private readonly Dictionary<int, int> _queryIndexByGlobalIndex = [];

            private float[]? _distanceSq;
            private bool _logged;

            public PlannedBodyDistanceQuery(float queryDistance)
            {
                _queryDistance = queryDistance;
            }

            public void RegisterComponent(int componentPlanIndex, int[] componentGlobalVertexIndices, int meshVertexCount)
            {
                _globalVertexIndicesByPlanIndex[componentPlanIndex] = componentGlobalVertexIndices;
                for (var i = 0; i < componentGlobalVertexIndices.Length; i++)
                {
                    var globalIndex = componentGlobalVertexIndices[i];
                    if ((uint)globalIndex >= (uint)meshVertexCount)
                    {
                        continue;
                    }

                    _queryIndexByGlobalIndex.TryAdd(globalIndex, _queryIndexByGlobalIndex.Count);
                }
            }

            public bool TryBuildComponentDistances(
                int componentPlanIndex,
                MeshBodyDistanceFieldCache owner,
                out float[]? componentDistanceSq)
            {
                componentDistanceSq = null;
                if (!_globalVertexIndicesByPlanIndex.TryGetValue(componentPlanIndex, out var componentGlobalVertexIndices))
                {
                    return false;
                }

                var distanceSq = GetOrBuildDistances(owner);
                if (distanceSq == null || distanceSq.Length == 0)
                {
                    return false;
                }

                componentDistanceSq = new float[componentGlobalVertexIndices.Length];
                for (var i = 0; i < componentGlobalVertexIndices.Length; i++)
                {
                    var globalIndex = componentGlobalVertexIndices[i];
                    if (_queryIndexByGlobalIndex.TryGetValue(globalIndex, out var queryIndex)
                        && (uint)queryIndex < (uint)distanceSq.Length)
                    {
                        componentDistanceSq[i] = distanceSq[queryIndex];
                    }
                    else
                    {
                        componentDistanceSq[i] = float.PositiveInfinity;
                    }
                }

                return true;
            }

            private float[]? GetOrBuildDistances(MeshBodyDistanceFieldCache owner)
            {
                if (_distanceSq != null)
                {
                    return _distanceSq;
                }

                var uniqueVertexCount = _queryIndexByGlobalIndex.Count;
                if (uniqueVertexCount == 0)
                {
                    return null;
                }

                var queryPositions = new Vector3d[uniqueVertexCount];
                foreach (var (globalIndex, queryIndex) in _queryIndexByGlobalIndex)
                {
                    queryPositions[queryIndex] = owner._meshPositions[globalIndex];
                }

                _distanceSq = owner.ComputeDistanceSq(queryPositions, _queryDistance);
                if (!_logged && _globalVertexIndicesByPlanIndex.Count > 1)
                {
                    var totalVertexReferences = 0;
                    foreach (var componentGlobalVertexIndices in _globalVertexIndicesByPlanIndex.Values)
                    {
                        totalVertexReferences += componentGlobalVertexIndices.Length;
                    }

                    owner._logger.LogDebug(
                        "Body distance planned reuse query {QueryDistance:0.###} merged {ComponentCount} components into {UniqueVertexCount} unique vertices from {VertexReferenceCount} references.",
                        _queryDistance,
                        _globalVertexIndicesByPlanIndex.Count,
                        uniqueVertexCount,
                        totalVertexReferences);
                    _logged = true;
                }

                return _distanceSq;
            }
        }
    }
}