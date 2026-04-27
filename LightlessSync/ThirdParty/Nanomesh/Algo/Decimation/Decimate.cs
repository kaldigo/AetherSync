using System.Diagnostics;

namespace Nanomesh;

public partial class DecimateModifier
{
    // Heuristics
    public readonly record struct DecimationSettings(
        bool UpdateFarNeighbors,
        float MergeNormalsThresholdDegrees,
        float NormalSimilarityThresholdDegrees,
        float CollapseToMidpointPenalty,
        bool CollapseToEndpointsOnly,
        float UvSimilarityThreshold,
        float UvSeamAngleCos,
        bool BlockUvSeamVertices,
        float BoneWeightSimilarityThreshold,
        bool LimitCollapseEdgeLength,
        float MaxCollapseEdgeLength,
        bool AllowBoundaryCollapses,
        float BodyCollisionPenetrationFactor);

    private static readonly DecimationSettings _defaultSettings = new(
        UpdateFarNeighbors: false,
        MergeNormalsThresholdDegrees: 90f,
        NormalSimilarityThresholdDegrees: 60f,
        CollapseToMidpointPenalty: 0.4716252f,
        CollapseToEndpointsOnly: false,
        UvSimilarityThreshold: 0.02f,
        UvSeamAngleCos: 0.99f,
        BlockUvSeamVertices: true,
        BoneWeightSimilarityThreshold: 0.85f,
        LimitCollapseEdgeLength: false,
        MaxCollapseEdgeLength: float.PositiveInfinity,
        AllowBoundaryCollapses: false,
        BodyCollisionPenetrationFactor: 0.75f);

    // Constants
    private const double _DeterminantEpsilon = 0.001f;
    private const float _MinTriangleAreaRatio = 0.05f;
    private const float _AttributePenaltyEpsilon = 1e-6f;
    private const double _OFFSET_HARD = 1e6;
    private const double _OFFSET_NOCOLLAPSE = 1e300;
    private const double _SoftProtectPenalty = 1.5d;
    private const double _PriorityProtectPenalty = 6d;
    private const double _NormalPenaltyScale = 8d;
    private const double _UvPenaltyScale = 6d;
    private const double _UvSeamVertexPenalty = 2d;
    private const double _BonePenaltyScale = 8d;

    // Instance
    private ConnectedMesh _mesh = default!;
    private SymmetricMatrix[] _matrices = default!;
    private FastHashSet<EdgeCollapse> _pairs = default!;
    private List<EdgeCollapse> _minHeap = default!;
    private int _lastProgress = int.MinValue;
    private int _initialTriangleCount;
    private DecimationSettings _settings;
    private float _mergeNormalsThresholdCos;
    private float _normalSimilarityThresholdCos;
    private float _uvSimilarityThresholdSq;
    private float _maxCollapseEdgeLengthSq;
    private int _evaluatedEdges;
    private int _collapsedEdges;
    private int _rejectedBoneWeights;
    private int _rejectedTopology;
    private int _rejectedInversion;
    private int _rejectedDegenerate;
    private int _rejectedArea;
    private int _rejectedFlip;
    private int _rejectedBodyCollision;
    private float[]? _bodyDistanceSq;
    private float _bodyDistanceThresholdSq;
    private Func<Vector3, float>? _bodyDistanceSqEvaluator;
    private bool[]? _protectedVertices;
    private VertexPolicy[]? _vertexPolicies;
    private PositionRingState[] _positionRingStates = [];
    private long _minHeapSequence;
    private int[] _positionVersions = [];
    private int[] _weightedNeighborStateIndices = [];
    private int[] _weightedNeighborStateVersions = [];
    private int _weightedNeighborStateVersion;
    private MetaAttributeList<FfxivVertexAttribute>? _ffxivAttributes;

    public ConnectedMesh Mesh => _mesh;
    public DecimationSettings Settings => _settings;

    public DecimateModifier()
    {
        SetSettings(_defaultSettings);
    }

    public static DecimationSettings CreateDefaultSettings()
    {
        return _defaultSettings;
    }

    public void SetSettings(DecimationSettings settings)
    {
        _settings = settings;
        _mergeNormalsThresholdCos = MathF.Cos(_settings.MergeNormalsThresholdDegrees * MathF.PI / 180f);
        _normalSimilarityThresholdCos = MathF.Cos(_settings.NormalSimilarityThresholdDegrees * MathF.PI / 180f);
        _uvSimilarityThresholdSq = _settings.UvSimilarityThreshold * _settings.UvSimilarityThreshold;
        _maxCollapseEdgeLengthSq = _settings.MaxCollapseEdgeLength * _settings.MaxCollapseEdgeLength;
    }

    public DecimationStats GetStats()
        => new DecimationStats(
            _evaluatedEdges,
            _collapsedEdges,
            _rejectedBoneWeights,
            _rejectedTopology,
            _rejectedInversion,
            _rejectedDegenerate,
            _rejectedArea,
            _rejectedFlip,
            _rejectedBodyCollision);

    public void SetBodyCollision(float[]? bodyDistanceSq, float bodyDistanceThresholdSq, Func<Vector3, float>? bodyDistanceSqEvaluator = null)
    {
        _bodyDistanceSq = bodyDistanceSq;
        _bodyDistanceThresholdSq = bodyDistanceThresholdSq;
        _bodyDistanceSqEvaluator = bodyDistanceSqEvaluator;
    }

    public void SetProtectedVertices(bool[]? protectedVertices)
    {
        _protectedVertices = protectedVertices;
    }

    public void SetVertexPolicies(VertexPolicy[]? vertexPolicies)
    {
        _vertexPolicies = vertexPolicies;
    }

    public void Initialize(ConnectedMesh mesh)
    {
        _mesh = mesh;
        ResetStats();

        _initialTriangleCount = mesh.FaceCount;

        _matrices = new SymmetricMatrix[mesh.positions.Length];
        _pairs = new FastHashSet<EdgeCollapse>();
        _minHeap = new List<EdgeCollapse>();
        _positionRingStates = new PositionRingState[mesh.positions.Length];
        _positionVersions = new int[mesh.positions.Length];
        _weightedNeighborStateIndices = new int[mesh.positions.Length];
        _weightedNeighborStateVersions = new int[mesh.positions.Length];
        _weightedNeighborStateVersion = 0;
        _minHeapSequence = 0;
        _ffxivAttributes = mesh.attributes as MetaAttributeList<FfxivVertexAttribute>;

        InitializePairs();

        for (int p = 0; p < _mesh.PositionToNode.Length; p++)
        {
            if (_mesh.PositionToNode[p] != -1)
                CalculateQuadric(p);
        }

        foreach (EdgeCollapse pair in _pairs)
        {
            CalculateError(pair);
            UpdatePairInHeap(pair);
        }
    }

    private struct PositionRingState
    {
        public bool IsValid;
        public int[] Neighbors;
        public WeightedNeighbor[] WeightedNeighbors;
        public RingTriangle[] RingTriangles;
        public bool WeightedNeighborsBuilt;
        public bool RingTrianglesBuilt;
        public bool ExpandedStateBuilt;
        public BoneWeight[]? BoneWeights;
    }

    private readonly record struct WeightedNeighbor(int Position, double Weight);

    private readonly record struct RingTriangle(int PositionC, int PositionD);

    private struct WeightedNeighborBuildState
    {
        public int Position;
        public double Weight;
        public int FacesAttached;
        public int AttributeA;
        public int AttributeB;
        public bool HasAttributePair;
    }

    private struct PairEdgeStripState
    {
        public int AttributeA;
        public int AttributeB;
        public int FacesAttached;
        public int Opposite0;
        public int Opposite1;
        public int UniqueOpposites;

        public bool Matches(int attributeA, int attributeB)
            => AttributeA == attributeA && AttributeB == attributeB;

        public void Initialize(int attributeA, int attributeB, int opposite)
        {
            AttributeA = attributeA;
            AttributeB = attributeB;
            FacesAttached = 1;
            Opposite0 = opposite;
            Opposite1 = -1;
            UniqueOpposites = 1;
        }

        public void AddFace(int opposite)
        {
            FacesAttached++;
            if (UniqueOpposites == 0)
            {
                Opposite0 = opposite;
                UniqueOpposites = 1;
                return;
            }

            if (Opposite0 == opposite)
            {
                return;
            }

            if (UniqueOpposites == 1)
            {
                Opposite1 = opposite;
                UniqueOpposites = 2;
                return;
            }

            if (Opposite1 == opposite)
            {
                return;
            }

            UniqueOpposites = 3;
        }
    }

    public void DecimateToError(float maximumError)
    {
        while (GetPairWithMinimumError().error <= maximumError && _pairs.Count > 0)
        {
            Iterate();
        }
    }

    public void DecimateToRatio(float targetTriangleRatio)
    {
        targetTriangleRatio = MathF.Clamp(targetTriangleRatio, 0f, 1f);
        DecimateToPolycount((int)MathF.Round(targetTriangleRatio * _mesh.FaceCount));
    }

    public void DecimatePolycount(int polycount)
    {
        DecimateToPolycount((int)MathF.Round(_mesh.FaceCount - polycount));
    }

    public void DecimateToPolycount(int targetTriangleCount)
    {
        while (_mesh.FaceCount > targetTriangleCount && _pairs.Count > 0)
        {
            Iterate();

            int progress = (int)MathF.Round(100f * (_initialTriangleCount - _mesh.FaceCount) / (_initialTriangleCount - targetTriangleCount));
            if (progress >= _lastProgress + 10)
            {
                _lastProgress = progress;
            }
        }
    }

    public void Iterate()
    {
        EdgeCollapse pair = GetPairWithMinimumError();
        while (pair != null && pair.error >= _OFFSET_NOCOLLAPSE)
        {
            RemovePair(pair);
            pair = GetPairWithMinimumError();
        }

        if (pair == null)
            return;

        Debug.Assert(_mesh.CheckEdge(_mesh.PositionToNode[pair.posA], _mesh.PositionToNode[pair.posB]));

        RemovePair(pair);

        CollapseEdge(pair);
    }

    public double GetMinimumError()
    {
        return GetPairWithMinimumError()?.error ?? double.PositiveInfinity;
    }

    private EdgeCollapse GetPairWithMinimumError()
    {
        return _minHeap.Count > 0 ? _minHeap[0] : null;
    }

    private void UpdatePairInHeap(EdgeCollapse pair)
    {
        pair.HeapSequence = _minHeapSequence++;
        if (pair.HeapIndex >= 0)
        {
            SiftUp(pair.HeapIndex);
            SiftDown(pair.HeapIndex);
            return;
        }

        pair.HeapIndex = _minHeap.Count;
        _minHeap.Add(pair);
        SiftUp(pair.HeapIndex);
    }

    private void RemovePair(EdgeCollapse pair)
    {
        if (!_pairs.Remove(pair))
        {
            return;
        }

        RemovePairFromHeap(pair);
    }

    private void RemovePairFromHeap(EdgeCollapse pair)
    {
        var index = pair.HeapIndex;
        if ((uint)index >= (uint)_minHeap.Count)
        {
            pair.HeapIndex = -1;
            return;
        }

        var lastIndex = _minHeap.Count - 1;
        var lastPair = _minHeap[lastIndex];
        _minHeap.RemoveAt(lastIndex);
        pair.HeapIndex = -1;
        if (index == lastIndex)
        {
            return;
        }

        _minHeap[index] = lastPair;
        lastPair.HeapIndex = index;
        SiftUp(index);
        SiftDown(index);
    }

    private void SiftUp(int index)
    {
        while (index > 0)
        {
            var parentIndex = (index - 1) >> 1;
            if (!HasHigherPriority(_minHeap[index], _minHeap[parentIndex]))
            {
                break;
            }

            SwapHeapEntries(index, parentIndex);
            index = parentIndex;
        }
    }

    private void SiftDown(int index)
    {
        while (true)
        {
            var leftIndex = (index << 1) + 1;
            if (leftIndex >= _minHeap.Count)
            {
                break;
            }

            var bestIndex = leftIndex;
            var rightIndex = leftIndex + 1;
            if (rightIndex < _minHeap.Count && HasHigherPriority(_minHeap[rightIndex], _minHeap[leftIndex]))
            {
                bestIndex = rightIndex;
            }

            if (!HasHigherPriority(_minHeap[bestIndex], _minHeap[index]))
            {
                break;
            }

            SwapHeapEntries(index, bestIndex);
            index = bestIndex;
        }
    }

    private bool HasHigherPriority(EdgeCollapse left, EdgeCollapse right)
    {
        var errorCompare = left.error.CompareTo(right.error);
        return errorCompare != 0 ? errorCompare < 0 : left.HeapSequence < right.HeapSequence;
    }

    private void SwapHeapEntries(int indexA, int indexB)
    {
        if (indexA == indexB)
        {
            return;
        }

        var pairA = _minHeap[indexA];
        var pairB = _minHeap[indexB];
        _minHeap[indexA] = pairB;
        _minHeap[indexB] = pairA;
        pairA.HeapIndex = indexB;
        pairB.HeapIndex = indexA;
    }

    private void InitializePairs()
    {
        _pairs.Clear();
        _minHeap.Clear();

        for (int p = 0; p < _mesh.PositionToNode.Length; p++)
        {
            int nodeIndex = _mesh.PositionToNode[p];
            if (nodeIndex < 0)
            {
                continue;
            }

            int sibling = nodeIndex;
            do
            {
                int firstRelative = _mesh.nodes[sibling].relative;
                int secondRelative = _mesh.nodes[firstRelative].relative;

                EdgeCollapse pair = new EdgeCollapse(_mesh.nodes[firstRelative].position, _mesh.nodes[secondRelative].position);
                if (ShouldRegisterStaticPair(pair))
                {
                    _pairs.Add(pair);

                    Debug.Assert(_mesh.CheckEdge(_mesh.PositionToNode[pair.posA], _mesh.PositionToNode[pair.posB]));
                }

            } while ((sibling = _mesh.nodes[sibling].sibling) != nodeIndex);
        }
    }

    private bool ShouldRegisterStaticPair(EdgeCollapse pair)
    {
        return !IsProtectedVertex(pair.posA) && !IsProtectedVertex(pair.posB);
    }

    private void CalculateQuadric(int position)
    {
        int nodeIndex = _mesh.PositionToNode[position];

        Debug.Assert(nodeIndex >= 0);
        Debug.Assert(!_mesh.nodes[nodeIndex].IsRemoved);

        SymmetricMatrix symmetricMatrix = new SymmetricMatrix();

        int sibling = nodeIndex;
        do
        {
            Debug.Assert(_mesh.CheckRelatives(sibling));

            Vector3 faceNormal = _mesh.GetFaceNormal(sibling);
            double dot = Vector3.Dot(-faceNormal, _mesh.positions[_mesh.nodes[sibling].position]);
            symmetricMatrix += new SymmetricMatrix(faceNormal.x, faceNormal.y, faceNormal.z, dot);

        } while ((sibling = _mesh.nodes[sibling].sibling) != nodeIndex);

        _matrices[position] = symmetricMatrix;
    }

    private readonly HashSet<int> _adjacentEdges = new HashSet<int>();
    private readonly List<WeightedNeighborBuildState> _weightedNeighborStatesBuffer = new List<WeightedNeighborBuildState>(16);
    private readonly List<WeightedNeighbor> _weightedNeighborsBuffer = new List<WeightedNeighbor>(16);
    private readonly List<RingTriangle> _ringTrianglesBuffer = new List<RingTriangle>(8);
    private readonly List<BoneWeight> _boneWeightsBuffer = new List<BoneWeight>(8);
    private readonly List<PairEdgeStripState> _pairEdgeStripsBuffer = new List<PairEdgeStripState>(4);
    private readonly HashSet<int> _affectedPositions = new HashSet<int>();
    private readonly HashSet<int> _quadricRefreshPositions = new HashSet<int>();
    private readonly HashSet<int> _interpolatedAttributes = new HashSet<int>();

    private static void SetEmptyPositionRingState(ref PositionRingState state)
    {
        state.IsValid = true;
        state.Neighbors = Array.Empty<int>();
        state.WeightedNeighbors = Array.Empty<WeightedNeighbor>();
        state.RingTriangles = Array.Empty<RingTriangle>();
        state.WeightedNeighborsBuilt = true;
        state.RingTrianglesBuilt = true;
        state.ExpandedStateBuilt = true;
        state.BoneWeights = null;
    }

    private ref PositionRingState GetOrBuildPositionRingState(int pos)
    {
        Debug.Assert((uint)pos < (uint)_positionRingStates.Length);
        ref var state = ref _positionRingStates[pos];
        if (state.IsValid)
        {
            return ref state;
        }

        var nodeIndex = _mesh.PositionToNode[pos];
        if (nodeIndex < 0)
        {
            SetEmptyPositionRingState(ref state);
            return ref state;
        }

        _adjacentEdges.Clear();
        _boneWeightsBuffer.Clear();

        var sibling = nodeIndex;
        var attrList = _ffxivAttributes;
        do
        {
            if (attrList != null)
            {
                var siblingAttr = ((MetaAttribute<FfxivVertexAttribute>)attrList[_mesh.nodes[sibling].attribute]).attr0;
                if ((siblingAttr.flags & FfxivAttributeFlags.BoneWeights) != 0
                    && !ListContainsBoneWeight(_boneWeightsBuffer, siblingAttr.boneWeight))
                {
                    _boneWeightsBuffer.Add(siblingAttr.boneWeight);
                }
            }

            for (var relative = sibling; (relative = _mesh.nodes[relative].relative) != sibling;)
            {
                var neighborPos = _mesh.nodes[relative].position;
                if (neighborPos != pos)
                {
                    _adjacentEdges.Add(neighborPos);
                }
            }
        } while ((sibling = _mesh.nodes[sibling].sibling) != nodeIndex);

        state.IsValid = true;
        state.Neighbors = _adjacentEdges.Count == 0 ? Array.Empty<int>() : CopySetToArray(_adjacentEdges);
        state.WeightedNeighbors = Array.Empty<WeightedNeighbor>();
        state.RingTriangles = Array.Empty<RingTriangle>();
        state.WeightedNeighborsBuilt = false;
        state.RingTrianglesBuilt = false;
        state.ExpandedStateBuilt = false;
        state.BoneWeights = _boneWeightsBuffer.Count == 0 ? null : _boneWeightsBuffer.ToArray();

        return ref state;
    }

    private void BuildExpandedPositionRingState(int pos)
    {
        ref var state = ref GetOrBuildPositionRingState(pos);
        if (state.ExpandedStateBuilt)
        {
            return;
        }

        var nodeIndex = _mesh.PositionToNode[pos];
        if (nodeIndex < 0)
        {
            state.WeightedNeighbors = Array.Empty<WeightedNeighbor>();
            state.RingTriangles = Array.Empty<RingTriangle>();
            state.WeightedNeighborsBuilt = true;
            state.RingTrianglesBuilt = true;
            state.ExpandedStateBuilt = true;
            return;
        }

        _weightedNeighborStatesBuffer.Clear();
        _weightedNeighborsBuffer.Clear();
        _ringTrianglesBuffer.Clear();
        BeginWeightedNeighborStateBuild();

        var sibling = nodeIndex;
        do
        {
            if (TryGetFaceVerticesForSibling(sibling, out var posC, out var posD))
            {
                _ringTrianglesBuffer.Add(new RingTriangle(posC, posD));
            }

            for (var relative = sibling; (relative = _mesh.nodes[relative].relative) != sibling;)
            {
                var neighborPos = _mesh.nodes[relative].position;
                if (neighborPos == pos)
                {
                    continue;
                }

                AccumulateWeightedNeighborState(neighborPos, sibling, relative);
            }
        } while ((sibling = _mesh.nodes[sibling].sibling) != nodeIndex);

        for (var i = 0; i < _weightedNeighborStatesBuffer.Count; i++)
        {
            var neighborState = _weightedNeighborStatesBuffer[i];
            if (neighborState.FacesAttached != 2)
            {
                neighborState.Weight += ConnectedMesh.EdgeBorderPenalty;
            }

            _weightedNeighborsBuffer.Add(new WeightedNeighbor(neighborState.Position, neighborState.Weight));
        }

        state.WeightedNeighbors = _weightedNeighborsBuffer.Count == 0
            ? Array.Empty<WeightedNeighbor>()
            : _weightedNeighborsBuffer.ToArray();
        state.RingTriangles = _ringTrianglesBuffer.Count == 0
            ? Array.Empty<RingTriangle>()
            : _ringTrianglesBuffer.ToArray();
        state.WeightedNeighborsBuilt = true;
        state.RingTrianglesBuilt = true;
        state.ExpandedStateBuilt = true;
    }

    private WeightedNeighbor[] GetOrBuildWeightedNeighbors(int pos)
    {
        ref var state = ref GetOrBuildPositionRingState(pos);
        if (state.WeightedNeighborsBuilt)
        {
            return state.WeightedNeighbors;
        }

        BuildExpandedPositionRingState(pos);
        return state.WeightedNeighbors;
    }

    private RingTriangle[] GetOrBuildRingTriangles(int pos)
    {
        ref var state = ref GetOrBuildPositionRingState(pos);
        if (state.RingTrianglesBuilt)
        {
            return state.RingTriangles;
        }

        BuildExpandedPositionRingState(pos);
        return state.RingTriangles;
    }

    private void InvalidatePositionRingState(int pos)
    {
        if ((uint)pos >= (uint)_positionRingStates.Length)
        {
            return;
        }

        _positionRingStates[pos].IsValid = false;
        unchecked
        {
            _positionVersions[pos]++;
        }
    }

    private void MarkAffectedPosition(int pos)
    {
        if ((uint)pos < (uint)_positionRingStates.Length)
        {
            _affectedPositions.Add(pos);
        }
    }

    private void MarkAffectedPositionAndNeighbors(int pos)
    {
        if ((uint)pos >= (uint)_positionRingStates.Length)
        {
            return;
        }

        MarkAffectedPosition(pos);
        ref var state = ref GetOrBuildPositionRingState(pos);
        for (var i = 0; i < state.Neighbors.Length; i++)
        {
            MarkAffectedPosition(state.Neighbors[i]);
        }
    }

    private void InvalidateAffectedPositionStates()
    {
        foreach (var pos in _affectedPositions)
        {
            InvalidatePositionRingState(pos);
        }

        _affectedPositions.Clear();
    }

    private void AccumulateWeightedNeighborState(int neighborPos, int siblingNode, int relativeNode)
    {
        var stateIndex = FindWeightedNeighborStateIndex(neighborPos);
        if (stateIndex < 0)
        {
            stateIndex = _weightedNeighborStatesBuffer.Count;
            _weightedNeighborStatesBuffer.Add(new WeightedNeighborBuildState
            {
                Position = neighborPos,
                Weight = 0d,
                FacesAttached = 1,
                AttributeA = _mesh.nodes[siblingNode].attribute,
                AttributeB = _mesh.nodes[relativeNode].attribute,
                HasAttributePair = _mesh.attributes != null,
            });
            RegisterWeightedNeighborStateIndex(neighborPos, stateIndex);
            return;
        }

        var neighborState = _weightedNeighborStatesBuffer[stateIndex];
        neighborState.FacesAttached++;

        if (_mesh.attributes != null)
        {
            var attributeA = _mesh.nodes[siblingNode].attribute;
            var attributeB = _mesh.nodes[relativeNode].attribute;
            if (neighborState.HasAttributePair)
            {
                for (var i = 0; i < _mesh.attributes.CountPerAttribute; i++)
                {
                    if (!_mesh.attributes.Equals(neighborState.AttributeB, attributeB, i))
                    {
                        neighborState.Weight += _mesh.attributeDefinitions[i].weight;
                    }

                    if (!_mesh.attributes.Equals(neighborState.AttributeA, attributeA, i))
                    {
                        neighborState.Weight += _mesh.attributeDefinitions[i].weight;
                    }
                }
            }

            neighborState.AttributeA = attributeA;
            neighborState.AttributeB = attributeB;
            neighborState.HasAttributePair = true;
        }

        _weightedNeighborStatesBuffer[stateIndex] = neighborState;
    }

    private void BeginWeightedNeighborStateBuild()
    {
        unchecked
        {
            _weightedNeighborStateVersion++;
            if (_weightedNeighborStateVersion == 0)
            {
                Array.Clear(_weightedNeighborStateVersions, 0, _weightedNeighborStateVersions.Length);
                _weightedNeighborStateVersion = 1;
            }
        }
    }

    private void RegisterWeightedNeighborStateIndex(int neighborPos, int stateIndex)
    {
        if ((uint)neighborPos >= (uint)_weightedNeighborStateVersions.Length)
        {
            return;
        }

        _weightedNeighborStateVersions[neighborPos] = _weightedNeighborStateVersion;
        _weightedNeighborStateIndices[neighborPos] = stateIndex;
    }

    private int FindWeightedNeighborStateIndex(int neighborPos)
    {
        if ((uint)neighborPos >= (uint)_weightedNeighborStateVersions.Length)
        {
            return -1;
        }

        return _weightedNeighborStateVersions[neighborPos] == _weightedNeighborStateVersion
            ? _weightedNeighborStateIndices[neighborPos]
            : -1;
    }

    private static int[] CopySetToArray(HashSet<int> set)
    {
        var output = new int[set.Count];
        var index = 0;
        foreach (var value in set)
        {
            output[index++] = value;
        }

        return output;
    }

    private static bool ListContainsBoneWeight(List<BoneWeight> values, in BoneWeight target)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i].Equals(target))
            {
                return true;
            }
        }

        return false;
    }

    private void GetOrBuildPairAnalysis(EdgeCollapse pair, out PairConstraintState constraintState, out double maxEdgeAttributePenalty, out bool hasEdgeAttributes)
    {
        var versionA = (uint)pair.posA < (uint)_positionVersions.Length ? _positionVersions[pair.posA] : -1;
        var versionB = (uint)pair.posB < (uint)_positionVersions.Length ? _positionVersions[pair.posB] : -1;
        if (pair.CachedVersionA == versionA
            && pair.CachedVersionB == versionB
            && pair.CachedConstraintState != PairConstraintState.Unknown)
        {
            constraintState = pair.CachedConstraintState;
            maxEdgeAttributePenalty = pair.CachedMaxAttributePenalty;
            hasEdgeAttributes = pair.CachedHasEdgeAttributes;
            return;
        }

        AnalyzePair(pair.posA, pair.posB, out constraintState, out maxEdgeAttributePenalty, out hasEdgeAttributes);
        pair.CachedVersionA = versionA;
        pair.CachedVersionB = versionB;
        pair.CachedConstraintState = constraintState;
        pair.CachedMaxAttributePenalty = maxEdgeAttributePenalty;
        pair.CachedHasEdgeAttributes = hasEdgeAttributes;
    }

    private void AnalyzePair(int posA, int posB, out PairConstraintState constraintState, out double maxEdgeAttributePenalty, out bool hasEdgeAttributes)
    {
        var localMaxEdgeAttributePenalty = 0d;
        var localHasEdgeAttributes = false;

        if (IsProtectedVertex(posA) || IsProtectedVertex(posB))
        {
            constraintState = PairConstraintState.Protected;
            maxEdgeAttributePenalty = 0d;
            hasEdgeAttributes = false;
            return;
        }

        if (_mesh.PositionToNode[posA] < 0 || _mesh.PositionToNode[posB] < 0)
        {
            constraintState = PairConstraintState.Allowed;
            maxEdgeAttributePenalty = 0d;
            hasEdgeAttributes = false;
            return;
        }

        _pairEdgeStripsBuffer.Clear();
        VisitPairEdgeInstances(posA, posB, (nodeA, nodeB) =>
        {
            if (TryGetNodeAttribute(nodeA, out var attrA) && TryGetNodeAttribute(nodeB, out var attrB))
            {
                localHasEdgeAttributes = true;
                var edgePenalty = CalculateBoneWeightPenalty(in attrA, in attrB)
                    + CalculateNormalPenalty(in attrA, in attrB)
                    + CalculateUvPenalty(nodeA, nodeB, in attrA, in attrB);
                if (edgePenalty > localMaxEdgeAttributePenalty)
                {
                    localMaxEdgeAttributePenalty = edgePenalty;
                }
            }

            if (TryGetPairOppositePosition(nodeA, nodeB, out var oppositePosition))
            {
                AccumulatePairEdgeStrip(nodeA, nodeB, oppositePosition);
            }

            return true;
        });

        if (_pairEdgeStripsBuffer.Count == 0)
        {
            constraintState = PairConstraintState.Topology;
            maxEdgeAttributePenalty = localMaxEdgeAttributePenalty;
            hasEdgeAttributes = localHasEdgeAttributes;
            return;
        }

        for (var i = 0; i < _pairEdgeStripsBuffer.Count; i++)
        {
            var strip = _pairEdgeStripsBuffer[i];
            if (strip.FacesAttached > 2 || strip.UniqueOpposites > 2)
            {
                constraintState = PairConstraintState.Topology;
                maxEdgeAttributePenalty = localMaxEdgeAttributePenalty;
                hasEdgeAttributes = localHasEdgeAttributes;
                return;
            }

            if (_settings.AllowBoundaryCollapses)
            {
                if (strip.UniqueOpposites < 1)
                {
                    constraintState = PairConstraintState.Topology;
                    maxEdgeAttributePenalty = localMaxEdgeAttributePenalty;
                    hasEdgeAttributes = localHasEdgeAttributes;
                    return;
                }

                continue;
            }

            if (strip.UniqueOpposites != 2)
            {
                constraintState = PairConstraintState.Topology;
                maxEdgeAttributePenalty = localMaxEdgeAttributePenalty;
                hasEdgeAttributes = localHasEdgeAttributes;
                return;
            }
        }

        constraintState = PairConstraintState.Allowed;
        maxEdgeAttributePenalty = localMaxEdgeAttributePenalty;
        hasEdgeAttributes = localHasEdgeAttributes;
    }

    private void CalculateError(EdgeCollapse pair)
    {
        Debug.Assert(_mesh.CheckEdge(_mesh.PositionToNode[pair.posA], _mesh.PositionToNode[pair.posB]));

        Vector3 posA = _mesh.positions[pair.posA];
        Vector3 posB = _mesh.positions[pair.posB];
        _evaluatedEdges++;

        GetOrBuildPairAnalysis(pair, out var constraintState, out var maxEdgeAttributePenalty, out var hasEdgeAttributes);
        switch (constraintState)
        {
            case PairConstraintState.Topology:
                _rejectedTopology++;
                pair.error = _OFFSET_NOCOLLAPSE;
                return;
            case PairConstraintState.Protected:
                _rejectedBodyCollision++;
                pair.error = _OFFSET_NOCOLLAPSE;
                return;
        }

        int nodeA = _mesh.PositionToNode[pair.posA];
        int nodeB = _mesh.PositionToNode[pair.posB];

        var edgeVector = posB - posA;
        var lengthSq = edgeVector.LengthSquared;
        if (_settings.LimitCollapseEdgeLength && lengthSq > _maxCollapseEdgeLengthSq)
        {
            _rejectedTopology++;
            pair.error = _OFFSET_NOCOLLAPSE;
            return;
        }
        var length = Math.Sqrt(lengthSq);

        var allowCollapseToA = true;
        var allowCollapseToB = true;
        if (_settings.CollapseToEndpointsOnly && _bodyDistanceSq != null && _bodyDistanceThresholdSq > 0f)
        {
            if (!TryApplyEndpointBodyRestriction(pair.posA, pair.posB, out allowCollapseToA, out allowCollapseToB))
            {
                _rejectedBodyCollision++;
                pair.error = _OFFSET_NOCOLLAPSE;
                return;
            }
        }

        // If a node is smooth (no hard edge connected, no uv break or no border), we can compute a quadric error
        // Otherwise, we add up linear errors for every non smooth source.
        // If both nodes of the edge are smooth, we can find the optimal position to collapse to by inverting the
        // quadric matrix, otherwise, we pick the best between A, B, and the position in the middle, C.

        SymmetricMatrix q = _matrices[pair.posA] + _matrices[pair.posB];
        var errorCollapseToA = allowCollapseToA
            ? ComputeVertexError(q, posA.x, posA.y, posA.z)
            : _OFFSET_NOCOLLAPSE;
        var errorCollapseToB = allowCollapseToB
            ? ComputeVertexError(q, posB.x, posB.y, posB.z)
            : _OFFSET_NOCOLLAPSE;
        var errorCollapseToO = _OFFSET_NOCOLLAPSE;
        var errorCollapseToC = _OFFSET_NOCOLLAPSE;
        var posO = Vector3.PositiveInfinity;
        var posC = Vector3.Zero;

        if (!_settings.CollapseToEndpointsOnly)
        {
            posC = (posB + posA) / 2;
            double det = q.DeterminantXYZ();

            if (det > _DeterminantEpsilon || det < -_DeterminantEpsilon)
            {
                posO = new Vector3(
                    -1d / det * q.DeterminantX(),
                    +1d / det * q.DeterminantY(),
                    -1d / det * q.DeterminantZ());
                errorCollapseToO = ComputeVertexError(q, posO.x, posO.y, posO.z);
            }

            errorCollapseToC = ComputeVertexError(q, posC.x, posC.y, posC.z);
        }

        int pA = _mesh.nodes[nodeA].position;
        int pB = _mesh.nodes[nodeB].position;
        var weightedNeighborsA = GetOrBuildWeightedNeighbors(pA);
        var weightedNeighborsB = GetOrBuildWeightedNeighbors(pB);

        for (var i = 0; i < weightedNeighborsA.Length; i++)
        {
            var weightedNeighbor = weightedNeighborsA[i];
            var pD = weightedNeighbor.Position;
            if (pD == pB)
            {
                continue;
            }

            Vector3 posD = _mesh.positions[pD];
            var weight = weightedNeighbor.Weight;
            if (allowCollapseToB)
            {
                errorCollapseToB += weight * length * ComputeLineicError(posB, posD, posA);
            }

            if (!_settings.CollapseToEndpointsOnly)
            {
                errorCollapseToC += weight * length * ComputeLineicError(posC, posD, posA);
            }
        }

        for (var i = 0; i < weightedNeighborsB.Length; i++)
        {
            var weightedNeighbor = weightedNeighborsB[i];
            var pD = weightedNeighbor.Position;
            if (pD == pA)
            {
                continue;
            }

            Vector3 posD = _mesh.positions[pD];
            var weight = weightedNeighbor.Weight;
            if (allowCollapseToA)
            {
                errorCollapseToA += weight * length * ComputeLineicError(posA, posD, posB);
            }

            if (!_settings.CollapseToEndpointsOnly)
            {
                errorCollapseToC += weight * length * ComputeLineicError(posC, posD, posB);
            }
        }

        if (_settings.CollapseToEndpointsOnly)
        {
            if (errorCollapseToA >= _OFFSET_NOCOLLAPSE && errorCollapseToB >= _OFFSET_NOCOLLAPSE)
            {
                _rejectedBodyCollision++;
                pair.error = _OFFSET_NOCOLLAPSE;
                return;
            }
        }
        else
        {
            errorCollapseToC *= _settings.CollapseToMidpointPenalty;
        }

        if (!_settings.CollapseToEndpointsOnly && IsPointNearBody((posA + posB) * 0.5))
        {
            _rejectedBodyCollision++;
            pair.error = _OFFSET_NOCOLLAPSE;
            return;
        }

        var attributePenalty = CalculateAttributePenalty(pair, length, maxEdgeAttributePenalty, hasEdgeAttributes);
        if (attributePenalty > 0d)
        {
            if (errorCollapseToA < _OFFSET_NOCOLLAPSE)
            {
                errorCollapseToA += attributePenalty;
            }

            if (errorCollapseToB < _OFFSET_NOCOLLAPSE)
            {
                errorCollapseToB += attributePenalty;
            }

            if (errorCollapseToC < _OFFSET_NOCOLLAPSE)
            {
                errorCollapseToC += attributePenalty;
            }

            if (errorCollapseToO < _OFFSET_NOCOLLAPSE)
            {
                errorCollapseToO += attributePenalty;
            }
        }

        if (_settings.CollapseToEndpointsOnly)
        {
            if (errorCollapseToA < errorCollapseToB)
            {
                pair.error = errorCollapseToA;
                pair.result = posA;
            }
            else
            {
                pair.error = errorCollapseToB;
                pair.result = posB;
            }
        }
        else
        {
            MathUtils.SelectMin(
                errorCollapseToO, errorCollapseToA, errorCollapseToB, errorCollapseToC,
                posO, posA, posB, posC,
                out pair.error, out pair.result);
        }

        pair.error = Math.Max(0d, pair.error);

        if (!CollapseWillInvert(pair))
        {
            pair.error = _OFFSET_NOCOLLAPSE;
        }
    }

    private double CalculateAttributePenalty(EdgeCollapse pair, double edgeLength, double maxEdgeAttributePenalty, bool hasEdgeAttributes)
    {
        var penalty = CalculateVertexPolicyPenalty(pair.posA, pair.posB);
        if (_ffxivAttributes == null || !hasEdgeAttributes)
        {
            return penalty;
        }

        return penalty + (maxEdgeAttributePenalty * (1d + edgeLength));
    }

    private double CalculateVertexPolicyPenalty(int posA, int posB)
    {
        var combinedPolicy = GetVertexPolicy(posA) | GetVertexPolicy(posB);
        var penalty = 0d;
        if ((combinedPolicy & VertexPolicy.SoftProtect) != 0)
        {
            penalty += _SoftProtectPenalty;
        }

        if ((combinedPolicy & VertexPolicy.Priority) != 0)
        {
            penalty += _PriorityProtectPenalty;
        }

        return penalty;
    }

    private double CalculateBoneWeightPenalty(in FfxivVertexAttribute attrA, in FfxivVertexAttribute attrB)
    {
        if (((attrA.flags | attrB.flags) & FfxivAttributeFlags.BoneWeights) == 0)
        {
            return 0d;
        }

        var overlap = GetBoneWeightOverlapNormalized(attrA.boneWeight, attrB.boneWeight);
        if (HasMatchingDominantBone(attrA.boneWeight, attrB.boneWeight) && overlap >= _settings.BoneWeightSimilarityThreshold)
        {
            return 0d;
        }

        var threshold = MathF.Max(_settings.BoneWeightSimilarityThreshold, _AttributePenaltyEpsilon);
        var normalizedGap = Math.Clamp((threshold - overlap) / threshold, 0f, 1f);
        if (!HasMatchingDominantBone(attrA.boneWeight, attrB.boneWeight))
        {
            normalizedGap = MathF.Max(normalizedGap, 1f);
        }

        return _BonePenaltyScale * normalizedGap;
    }

    private double CalculateNormalPenalty(in FfxivVertexAttribute attrA, in FfxivVertexAttribute attrB)
    {
        if ((attrA.flags & FfxivAttributeFlags.Normal) == 0 || (attrB.flags & FfxivAttributeFlags.Normal) == 0)
        {
            return 0d;
        }

        var dot = Math.Clamp(Vector3F.Dot(attrA.normal, attrB.normal), -1f, 1f);
        if (dot >= _normalSimilarityThresholdCos)
        {
            return 0d;
        }

        var normalizedGap = (_normalSimilarityThresholdCos - dot) / MathF.Max(_normalSimilarityThresholdCos + 1f, _AttributePenaltyEpsilon);
        return _NormalPenaltyScale * normalizedGap;
    }

    private double CalculateUvPenalty(int nodeA, int nodeB, in FfxivVertexAttribute attrA, in FfxivVertexAttribute attrB)
    {
        if (((attrA.flags | attrB.flags) & FfxivAttributeFlags.Uv0) == 0)
        {
            return 0d;
        }

        var uvDistanceSq = UvDistanceSq(in attrA.uv0, in attrB.uv0);
        var penalty = 0d;
        if (uvDistanceSq > _uvSimilarityThresholdSq)
        {
            var normalizedDistance = uvDistanceSq / MathF.Max(_uvSimilarityThresholdSq, _AttributePenaltyEpsilon);
            penalty += _UvPenaltyScale * Math.Min(4d, normalizedDistance);
        }

        if (_settings.BlockUvSeamVertices)
        {
            if (HasAdditionalUvSeamAtNode(nodeA, nodeB, in attrA))
            {
                penalty += _UvSeamVertexPenalty;
            }

            if (HasAdditionalUvSeamAtNode(nodeB, nodeA, in attrB))
            {
                penalty += _UvSeamVertexPenalty;
            }
        }

        return penalty;
    }

    private static float UvDistanceSq(in Vector2F a, in Vector2F b)
    {
        var dx = a.x - b.x;
        var dy = a.y - b.y;
        return (dx * dx) + (dy * dy);
    }

    private bool TryGetNodeAttribute(int nodeIndex, out FfxivVertexAttribute attribute)
    {
        attribute = default;
        var attrList = _ffxivAttributes;
        if (attrList == null || (uint)nodeIndex >= (uint)_mesh.nodes.Length)
        {
            return false;
        }

        var attributeIndex = _mesh.nodes[nodeIndex].attribute;
        if ((uint)attributeIndex >= (uint)attrList.Count)
        {
            return false;
        }

        attribute = ((MetaAttribute<FfxivVertexAttribute>)attrList[attributeIndex]).attr0;
        return true;
    }

    private bool TryGetPairOppositePosition(int nodeA, int nodeB, out int oppositePosition)
    {
        oppositePosition = -1;
        if ((uint)nodeA >= (uint)_mesh.nodes.Length || (uint)nodeB >= (uint)_mesh.nodes.Length)
        {
            return false;
        }

        var relativeA = _mesh.nodes[nodeA].relative;
        if ((uint)relativeA >= (uint)_mesh.nodes.Length || _mesh.nodes[relativeA].IsRemoved)
        {
            return false;
        }

        var relativeB = _mesh.nodes[relativeA].relative;
        if ((uint)relativeB >= (uint)_mesh.nodes.Length || _mesh.nodes[relativeB].IsRemoved)
        {
            return false;
        }

        var relativeC = _mesh.nodes[relativeB].relative;
        if (relativeC != nodeA)
        {
            return false;
        }

        if (relativeA == nodeB)
        {
            oppositePosition = _mesh.nodes[relativeB].position;
        }
        else if (relativeB == nodeB)
        {
            oppositePosition = _mesh.nodes[relativeA].position;
        }
        else
        {
            return false;
        }

        return (uint)oppositePosition < (uint)_mesh.positions.Length;
    }

    private void AccumulatePairEdgeStrip(int nodeA, int nodeB, int oppositePosition)
    {
        var attributeA = _mesh.nodes[nodeA].attribute;
        var attributeB = _mesh.nodes[nodeB].attribute;
        for (var i = 0; i < _pairEdgeStripsBuffer.Count; i++)
        {
            if (!_pairEdgeStripsBuffer[i].Matches(attributeA, attributeB))
            {
                continue;
            }

            var strip = _pairEdgeStripsBuffer[i];
            strip.AddFace(oppositePosition);
            _pairEdgeStripsBuffer[i] = strip;
            return;
        }

        var newStrip = new PairEdgeStripState();
        newStrip.Initialize(attributeA, attributeB, oppositePosition);
        _pairEdgeStripsBuffer.Add(newStrip);
    }

    private void VisitPairEdgeInstances(int posA, int posB, Func<int, int, bool> visitor)
    {
        if ((uint)posA >= (uint)_mesh.PositionToNode.Length || (uint)posB >= (uint)_mesh.PositionToNode.Length)
        {
            return;
        }

        var nodeIndexA = _mesh.PositionToNode[posA];
        if (nodeIndexA < 0)
        {
            return;
        }

        var siblingOfA = nodeIndexA;
        do
        {
            for (var relativeOfA = siblingOfA; (relativeOfA = _mesh.nodes[relativeOfA].relative) != siblingOfA;)
            {
                if (_mesh.nodes[relativeOfA].position != posB)
                {
                    continue;
                }

                if (!visitor(siblingOfA, relativeOfA))
                {
                    return;
                }
            }
        } while ((siblingOfA = _mesh.nodes[siblingOfA].sibling) != nodeIndexA);
    }

    private bool HasAdditionalUvSeamAtNode(int nodeCenter, int nodeOther, in FfxivVertexAttribute centerAttr)
    {
        var attrList = _ffxivAttributes;
        if (attrList == null || (centerAttr.flags & FfxivAttributeFlags.Uv0) == 0 || (uint)nodeCenter >= (uint)_mesh.nodes.Length)
        {
            return false;
        }

        var centerPosition = _mesh.nodes[nodeCenter].position;
        var centerAttribute = _mesh.nodes[nodeCenter].attribute;
        var otherPosition = (uint)nodeOther < (uint)_mesh.nodes.Length ? _mesh.nodes[nodeOther].position : -1;
        var sibling = nodeCenter;
        do
        {
            if (_mesh.nodes[sibling].attribute != centerAttribute)
            {
                continue;
            }

            for (var relative = sibling; (relative = _mesh.nodes[relative].relative) != sibling;)
            {
                var neighborPosition = _mesh.nodes[relative].position;
                if (neighborPosition == centerPosition || neighborPosition == otherPosition)
                {
                    continue;
                }

                if (!TryGetNodeAttribute(relative, out var neighborAttr) || (neighborAttr.flags & FfxivAttributeFlags.Uv0) == 0)
                {
                    continue;
                }

                if (UvDistanceSq(in centerAttr.uv0, in neighborAttr.uv0) > _uvSimilarityThresholdSq)
                {
                    return true;
                }
            }
        } while ((sibling = _mesh.nodes[sibling].sibling) != nodeCenter);

        return false;
    }

    private bool TryGetBodyDistanceSq(int pos, out float distanceSq)
    {
        distanceSq = float.NaN;
        if (_bodyDistanceSq == null)
        {
            return false;
        }

        if ((uint)pos >= (uint)_bodyDistanceSq.Length)
        {
            return false;
        }

        distanceSq = _bodyDistanceSq[pos];
        return !float.IsNaN(distanceSq);
    }

    private bool TryApplyEndpointBodyRestriction(int posA, int posB, out bool allowCollapseToA, out bool allowCollapseToB)
    {
        allowCollapseToA = true;
        allowCollapseToB = true;

        var hasA = TryGetBodyDistanceSq(posA, out var distASq);
        var hasB = TryGetBodyDistanceSq(posB, out var distBSq);
        if (hasA && hasB)
        {
            if (distASq > distBSq)
            {
                allowCollapseToB = false;
            }
            else if (distBSq > distASq)
            {
                allowCollapseToA = false;
            }
            else if (distASq <= _bodyDistanceThresholdSq)
            {
                allowCollapseToA = false;
                allowCollapseToB = false;
            }
        }
        else
        {
            if (hasA && distASq <= _bodyDistanceThresholdSq)
            {
                allowCollapseToA = false;
            }

            if (hasB && distBSq <= _bodyDistanceThresholdSq)
            {
                allowCollapseToB = false;
            }
        }

        return allowCollapseToA || allowCollapseToB;
    }

    private static float GetBoneWeightOverlapNormalized(in BoneWeight a, in BoneWeight b)
    {
        var overlap = GetBoneWeightOverlap(a, b);
        var sumA = GetBoneWeightSum(a);
        var sumB = GetBoneWeightSum(b);
        var denom = MathF.Max(sumA, sumB);
        if (denom <= 1e-6f)
        {
            return 1f;
        }

        return overlap / denom;
    }

    private static bool HasMatchingDominantBone(in BoneWeight a, in BoneWeight b)
    {
        var dominantA = GetDominantBoneIndex(a);
        if (dominantA < 0)
        {
            return true;
        }

        var dominantB = GetDominantBoneIndex(b);
        if (dominantB < 0)
        {
            return true;
        }

        return dominantA == dominantB;
    }

    private static int GetDominantBoneIndex(in BoneWeight weight)
    {
        var max = weight.weight0;
        var index = weight.index0;

        if (weight.weight1 > max)
        {
            max = weight.weight1;
            index = weight.index1;
        }
        if (weight.weight2 > max)
        {
            max = weight.weight2;
            index = weight.index2;
        }
        if (weight.weight3 > max)
        {
            max = weight.weight3;
            index = weight.index3;
        }

        return max > 0f ? index : -1;
    }

    private static float GetBoneWeightOverlap(in BoneWeight a, in BoneWeight b)
    {
        float overlap = 0f;
        AddSharedWeight(a.index0, a.weight0, b, ref overlap);
        AddSharedWeight(a.index1, a.weight1, b, ref overlap);
        AddSharedWeight(a.index2, a.weight2, b, ref overlap);
        AddSharedWeight(a.index3, a.weight3, b, ref overlap);
        return overlap;
    }

    private static float GetBoneWeightSum(in BoneWeight weight)
        => weight.weight0 + weight.weight1 + weight.weight2 + weight.weight3;

    private static void AddSharedWeight(int index, float weight, in BoneWeight other, ref float overlap)
    {
        if (weight <= 0f)
        {
            return;
        }

        if (index == other.index0)
        {
            overlap += MathF.Min(weight, other.weight0);
        }
        else if (index == other.index1)
        {
            overlap += MathF.Min(weight, other.weight1);
        }
        else if (index == other.index2)
        {
            overlap += MathF.Min(weight, other.weight2);
        }
        else if (index == other.index3)
        {
            overlap += MathF.Min(weight, other.weight3);
        }
    }

    public bool CollapseWillInvert(EdgeCollapse edge)
    {
        int nodeIndexA = _mesh.PositionToNode[edge.posA];
        int nodeIndexB = _mesh.PositionToNode[edge.posB];
        if ((uint)nodeIndexA >= (uint)_mesh.nodes.Length || (uint)nodeIndexB >= (uint)_mesh.nodes.Length)
        {
            _rejectedTopology++;
            _rejectedInversion++;
            return false;
        }

        Vector3 positionA = _mesh.positions[edge.posA];
        Vector3 positionB = _mesh.positions[edge.posB];
        var minAreaRatioSq = _MinTriangleAreaRatio * _MinTriangleAreaRatio;

        if (!ValidateCollapsedNodeRing(nodeIndexA, edge.posB, positionA, edge.result, minAreaRatioSq))
        {
            return false;
        }

        if (!ValidateCollapsedNodeRing(nodeIndexB, edge.posA, positionB, edge.result, minAreaRatioSq))
        {
            return false;
        }

        return true;
    }

    private bool ValidateCollapsedNodeRing(int startNodeIndex, int oppositePosition, in Vector3 collapseSourcePosition, in Vector3 collapseResult, float minAreaRatioSq)
    {
        var collapsePosition = _mesh.nodes[startNodeIndex].position;
        var ringTriangles = GetOrBuildRingTriangles(collapsePosition);
        for (var i = 0; i < ringTriangles.Length; i++)
        {
            var ringTriangle = ringTriangles[i];
            var posC = ringTriangle.PositionC;
            var posD = ringTriangle.PositionD;

            if (posC != oppositePosition && posD != oppositePosition
                && !ValidateCollapsedTriangle(collapseSourcePosition, collapseResult, posC, posD, minAreaRatioSq))
            {
                return false;
            }
        }

        return true;
    }

    private bool TryGetFaceVerticesForSibling(int siblingIndex, out int posC, out int posD)
    {
        posC = -1;
        posD = -1;

        if ((uint)siblingIndex >= (uint)_mesh.nodes.Length)
        {
            return false;
        }

        int relativeA = _mesh.nodes[siblingIndex].relative;
        if ((uint)relativeA >= (uint)_mesh.nodes.Length || _mesh.nodes[relativeA].IsRemoved)
        {
            return false;
        }

        int relativeB = _mesh.nodes[relativeA].relative;
        if ((uint)relativeB >= (uint)_mesh.nodes.Length || _mesh.nodes[relativeB].IsRemoved)
        {
            return false;
        }

        int relativeC = _mesh.nodes[relativeB].relative;
        if (relativeC != siblingIndex)
        {
            return false;
        }

        posC = _mesh.nodes[relativeA].position;
        posD = _mesh.nodes[relativeB].position;

        return (uint)posC < (uint)_mesh.positions.Length && (uint)posD < (uint)_mesh.positions.Length;
    }

    private bool ValidateCollapsedTriangle(in Vector3 collapseSourcePosition, in Vector3 collapseResult, int posC, int posD, float minAreaRatioSq)
    {
        var positionC = _mesh.positions[posC];
        var positionD = _mesh.positions[posD];
        Vector3F edgeAC = positionC - collapseSourcePosition;
        Vector3F edgeAD = positionD - collapseSourcePosition;
        Vector3F edgeCD = positionD - positionC;
        var normalBefore = Vector3F.Cross(edgeAC, edgeAD);
        var normalBeforeSq = normalBefore.SqrMagnitude;

        Vector3F edgeRC = positionC - collapseResult;
        Vector3F edgeRD = positionD - collapseResult;
        var normalAfter = Vector3F.Cross(edgeRC, edgeRD);
        var normalAfterSq = normalAfter.SqrMagnitude;
        if (ShouldRejectBodyTriangle(collapseResult, positionC, positionD))
        {
            _rejectedBodyCollision++;
            return false;
        }

        if (IsDegenerateTriangle(edgeAC, edgeAD, edgeCD, normalBeforeSq)
            || IsDegenerateTriangle(edgeRC, edgeRD, edgeCD, normalAfterSq))
        {
            _rejectedDegenerate++;
            _rejectedInversion++;
            return false;
        }

        if (normalAfterSq < normalBeforeSq * minAreaRatioSq)
        {
            _rejectedArea++;
            _rejectedInversion++;
            return false;
        }

        var dot = Vector3F.Dot(normalBefore, normalAfter);
        if (dot <= 0f)
        {
            _rejectedFlip++;
            _rejectedInversion++;
            return false;
        }

        return true;
    }

    /// <summary>
    /// A |\
    ///   | \
    ///   |__\ X
    ///   |  /
    ///   | /
    /// B |/
    /// </summary>
    /// <param name="A"></param>
    /// <param name="B"></param>
    /// <param name="X"></param>
    /// <returns></returns>
    private double ComputeLineicError(in Vector3 A, in Vector3 B, in Vector3 X)
    {
        var line = B - A;
        var point = X - A;
        var lineLengthSq = line.LengthSquared;
        if (lineLengthSq <= 0d)
        {
            return 0d;
        }

        var cross = Vector3.Cross(point, line);
        return Math.Sqrt(cross.LengthSquared / lineLengthSq);
    }

    private double ComputeVertexError(in SymmetricMatrix q, double x, double y, double z)
    {
        return q.m0 * x * x + 2 * q.m1 * x * y + 2 * q.m2 * x * z + 2 * q.m3 * x
             + q.m4 * y * y + 2 * q.m5 * y * z + 2 * q.m6 * y
             + q.m7 * z * z + 2 * q.m8 * z
             + q.m9;
    }

    private void InterpolateAttributes(EdgeCollapse pair)
    {
        int posA = pair.posA;
        int posB = pair.posB;

        int nodeIndexA = _mesh.PositionToNode[posA];
        int nodeIndexB = _mesh.PositionToNode[posB];

        Vector3 positionA = _mesh.positions[posA];
        Vector3 positionB = _mesh.positions[posB];

        Vector3 positionN = pair.result;
        double ratio;
        if (positionN == positionA)
        {
            ratio = 0d;
        }
        else if (positionN == positionB)
        {
            ratio = 1d;
        }
        else
        {
            double AN = Vector3.Magnitude(positionA - positionN);
            double BN = Vector3.Magnitude(positionB - positionN);
            ratio = MathUtils.DivideSafe(AN, AN + BN);
        }

        var procAttributes = _interpolatedAttributes;
        procAttributes.Clear();

        int siblingOfA = nodeIndexA;
        do // Iterator over faces around A
        {
            int relativeOfA = siblingOfA;
            do // Circulate around face
            {
                if (_mesh.nodes[relativeOfA].position == posB)
                {
                    if (!procAttributes.Add(_mesh.nodes[siblingOfA].attribute))
                        continue;

                    if (!procAttributes.Add(_mesh.nodes[relativeOfA].attribute))
                        continue;

                    if (_mesh.attributes != null && _mesh.attributeDefinitions.Length > 0)
                    {
                        IMetaAttribute attributeA = _mesh.attributes[_mesh.nodes[siblingOfA].attribute];
                        IMetaAttribute attributeB = _mesh.attributes[_mesh.nodes[relativeOfA].attribute];

                        for (int i = 0; i < _mesh.attributeDefinitions.Length; i++)
                        {
                            if (_mesh.attributeDefinitions[i].type == AttributeType.Normals)
                            {
                                Vector3F normalA = attributeA.Get<Vector3F>(i);
                                Vector3F normalB = attributeB.Get<Vector3F>(i);

                                float dot = Vector3F.Dot(normalA, normalB);

                                if (dot < _mergeNormalsThresholdCos)
                                {
                                    continue;
                                }
                            }

                            _mesh.attributes.Interpolate(i, _mesh.nodes[siblingOfA].attribute, _mesh.nodes[relativeOfA].attribute, ratio);
                        }
                    }
                }
            } while ((relativeOfA = _mesh.nodes[relativeOfA].relative) != siblingOfA);

        } while ((siblingOfA = _mesh.nodes[siblingOfA].sibling) != nodeIndexA);


        /*
        int attrIndex = _mesh.nodes[nodeIndexA].attribute;

        int siblingOfA = nodeIndexA;
        do
        {
            _mesh.nodes[siblingOfA].attribute = attrIndex;
        } while ((siblingOfA = _mesh.nodes[siblingOfA].sibling) != nodeIndexA);

        int siblingOfB = nodeIndexB;
        do
        {
            _mesh.nodes[siblingOfB].attribute = attrIndex;
        } while ((siblingOfB = _mesh.nodes[siblingOfB].sibling) != nodeIndexB);
        */
    }

    private readonly Dictionary<IMetaAttribute, int> _uniqueAttributes = new Dictionary<IMetaAttribute, int>();

    private void MergeAttributes(int nodeIndex)
    {
        if (_mesh.attributeDefinitions.Length == 0)
            return;

        _uniqueAttributes.Clear();

        int sibling = nodeIndex;
        do
        {
            _uniqueAttributes.TryAdd(_mesh.attributes[_mesh.nodes[sibling].attribute], _mesh.nodes[sibling].attribute);
        } while ((sibling = _mesh.nodes[sibling].sibling) != nodeIndex);

        sibling = nodeIndex;
        do
        {
            _mesh.nodes[sibling].attribute = _uniqueAttributes[_mesh.attributes[_mesh.nodes[sibling].attribute]];
        } while ((sibling = _mesh.nodes[sibling].sibling) != nodeIndex);
    }

    private readonly HashSet<EdgeCollapse> _edgeToRefresh = new HashSet<EdgeCollapse>();
    private readonly List<EdgeCollapse> _edgesToRescore = new List<EdgeCollapse>(32);

    private void CollapseEdge(EdgeCollapse pair)
    {
        _collapsedEdges++;
        int nodeIndexA = _mesh.PositionToNode[pair.posA];
        int nodeIndexB = _mesh.PositionToNode[pair.posB];

        int posA = pair.posA;
        int posB = pair.posB;
        var neighborsA = GetOrBuildPositionRingState(posA).Neighbors;
        var neighborsB = GetOrBuildPositionRingState(posB).Neighbors;
        _affectedPositions.Clear();
        MarkAffectedPositionAndNeighbors(posA);
        MarkAffectedPositionAndNeighbors(posB);

        // Remove all edges around A
        for (var i = 0; i < neighborsA.Length; i++)
        {
            var posC = neighborsA[i];
            var pairAC = new EdgeCollapse(posA, posC);
            if (_pairs.TryGetValue(pairAC, out var livePairAC))
            {
                RemovePair(livePairAC);
            }
        }

        // Remove all edges around B
        for (var i = 0; i < neighborsB.Length; i++)
        {
            var posC = neighborsB[i];
            var pairBC = new EdgeCollapse(posB, posC);
            if (_pairs.TryGetValue(pairBC, out var livePairBC))
            {
                RemovePair(livePairBC);
            }
        }

        // Interpolates attributes
        InterpolateAttributes(pair);

        // Collapse edge
        int validNode = _mesh.CollapseEdge(nodeIndexA, nodeIndexB);

        // A disconnected triangle has been collapsed, there are no edges to register
        if (validNode < 0)
        {
            return;
        }

        posA = _mesh.nodes[validNode].position;

        _mesh.positions[posA] = pair.result;

        MergeAttributes(validNode);

        MarkAffectedPositionAndNeighbors(posA);
        InvalidateAffectedPositionStates();

        CalculateQuadric(posA);

        _edgeToRefresh.Clear();

        var sibling = validNode;
        do
        {
            for (int relative = sibling; (relative = _mesh.nodes[relative].relative) != sibling;)
            {
                int posC = _mesh.nodes[relative].position;
                _edgeToRefresh.Add(new EdgeCollapse(posA, posC));

                if (_settings.UpdateFarNeighbors)
                {
                    int sibling2 = relative;
                    while ((sibling2 = _mesh.nodes[sibling2].sibling) != relative)
                    {
                        int relative2 = sibling2;
                        while ((relative2 = _mesh.nodes[relative2].relative) != sibling2)
                        {
                            int posD = _mesh.nodes[relative2].position;
                            if (posD != posC)
                            {
                                _edgeToRefresh.Add(new EdgeCollapse(posC, posD));
                            }
                        }
                    }
                }
            }
        } while ((sibling = _mesh.nodes[sibling].sibling) != validNode);

        _quadricRefreshPositions.Clear();
        _edgesToRescore.Clear();
        foreach (EdgeCollapse edge in _edgeToRefresh)
        {
            if (!ShouldRegisterStaticPair(edge))
            {
                if (_pairs.TryGetValue(edge, out var blockedEdge))
                {
                    RemovePair(blockedEdge);
                }

                continue;
            }

            EdgeCollapse liveEdge;
            if (_pairs.TryGetValue(edge, out var existingEdge))
            {
                liveEdge = existingEdge;
                liveEdge.SetWeight(-1);
            }
            else
            {
                liveEdge = edge;
                _pairs.Add(liveEdge);
            }

            liveEdge.CachedConstraintState = PairConstraintState.Unknown;
            liveEdge.CachedVersionA = -1;
            liveEdge.CachedVersionB = -1;
            _quadricRefreshPositions.Add(liveEdge.posB);
            _edgesToRescore.Add(liveEdge);
        }

        foreach (var refreshPos in _quadricRefreshPositions)
        {
            CalculateQuadric(refreshPos);
        }

        foreach (var edge in _edgesToRescore)
        {
            CalculateError(edge);
            UpdatePairInHeap(edge);
        }
    }

    private void ResetStats()
    {
        _evaluatedEdges = 0;
        _collapsedEdges = 0;
        _rejectedBoneWeights = 0;
        _rejectedTopology = 0;
        _rejectedInversion = 0;
        _rejectedDegenerate = 0;
        _rejectedArea = 0;
        _rejectedFlip = 0;
        _rejectedBodyCollision = 0;
    }

    private bool IsPointNearBody(in Vector3 point)
    {
        if (_bodyDistanceSqEvaluator == null || _bodyDistanceThresholdSq <= 0f)
        {
            return false;
        }

        var sq = _bodyDistanceSqEvaluator(point);
        return !float.IsNaN(sq) && sq <= _bodyDistanceThresholdSq;
    }

    private bool IsPointNearBody(in Vector3 point, float thresholdSq)
    {
        if (_bodyDistanceSqEvaluator == null || thresholdSq <= 0f)
        {
            return false;
        }

        var sq = _bodyDistanceSqEvaluator(point);
        return !float.IsNaN(sq) && sq <= thresholdSq;
    }

    private bool ShouldRejectBodyTriangle(in Vector3 a, in Vector3 b, in Vector3 c)
    {
        if (_bodyDistanceSqEvaluator == null || _bodyDistanceThresholdSq <= 0f)
        {
            return false;
        }

        var centroid = (a + b + c) / 3d;
        if (!_settings.CollapseToEndpointsOnly)
        {
            return IsPointNearBody(centroid);
        }

        var penetrationFactor = MathF.Max(0f, _settings.BodyCollisionPenetrationFactor);
        var penetrationThresholdSq = _bodyDistanceThresholdSq * penetrationFactor * penetrationFactor;
        if (IsPointNearBody(centroid, penetrationThresholdSq))
        {
            return true;
        }

        var ab = (a + b) * 0.5;
        var bc = (b + c) * 0.5;
        var ca = (c + a) * 0.5;
        return IsPointNearBody(ab, penetrationThresholdSq)
            || IsPointNearBody(bc, penetrationThresholdSq)
            || IsPointNearBody(ca, penetrationThresholdSq);
    }

    private bool IsProtectedVertex(int pos)
    {
        if (_protectedVertices != null && (uint)pos < (uint)_protectedVertices.Length && _protectedVertices[pos])
        {
            return true;
        }

        return (GetVertexPolicy(pos) & VertexPolicy.HardLock) != 0;
    }

    private VertexPolicy GetVertexPolicy(int pos)
    {
        if (_vertexPolicies == null || (uint)pos >= (uint)_vertexPolicies.Length)
        {
            return VertexPolicy.None;
        }

        return _vertexPolicies[pos];
    }

    private static bool IsDegenerateTriangle(in Vector3F edge0, in Vector3F edge1, in Vector3F edge2, float normalSq)
    {
        var maxEdgeSq = MathF.Max(edge0.SqrMagnitude, MathF.Max(edge1.SqrMagnitude, edge2.SqrMagnitude));
        if (maxEdgeSq <= 0f)
        {
            return true;
        }

        var minNormalSq = (float)(_DeterminantEpsilon * _DeterminantEpsilon) * maxEdgeSq * maxEdgeSq;
        return normalSq <= minNormalSq;
    }
}

public readonly record struct DecimationStats(
    int EvaluatedEdges,
    int CollapsedEdges,
    int RejectedBoneWeights,
    int RejectedTopology,
    int RejectedInversion,
    int RejectedDegenerate,
    int RejectedArea,
    int RejectedFlip,
    int RejectedBodyCollision);
