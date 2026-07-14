using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal struct EdgeIncidence
{
    private ulong _pair0;
    private ulong _pair1;
    private int _pair0Count;
    private int _pair1Count;
    private int _inlinePairCount;
    private int _triangleCount;
    private Dictionary<ulong, int>? _extraPairCounts;
    private SmallIntSet _opposites;
    private bool _isNonManifold;

    public readonly int TriangleCount => _triangleCount;
    public readonly bool IsNonManifold => _isNonManifold;
    public readonly bool HasBoundary => !IsNonManifold && _opposites.Count == 1;
    public readonly bool HasCoincidentLayers => TriangleCount > _opposites.Count;

    public static EdgeIncidence Create(int render, int otherRender, int oppositeNode)
    {
        var edge = new EdgeIncidence();
        edge.Add(render, otherRender, oppositeNode);
        return edge;
    }

    public void Add(int render, int otherRender, int oppositeNode)
    {
        _triangleCount++;
        var pair = ((ulong)(uint)render << 32) | (uint)otherRender;
        if (_inlinePairCount == 0)
        {
            _pair0 = pair;
            _pair0Count = 1;
            _inlinePairCount = 1;
        }
        else if (_pair0 == pair)
        {
            UpdatePairCount(ref _pair0Count);
        }
        else if (_inlinePairCount == 1)
        {
            _pair1 = pair;
            _pair1Count = 1;
            _inlinePairCount = 2;
        }
        else if (_pair1 == pair)
        {
            UpdatePairCount(ref _pair1Count);
        }
        else
        {
            AddOverflowPair(pair);
        }

        _opposites.Add(oppositeNode);
    }

    private void AddOverflowPair(ulong pair)
    {
        _extraPairCounts ??= new Dictionary<ulong, int>(2);
        ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(_extraPairCounts, pair, out var exists);
        if (!exists)
        {
            count = 1;
            return;
        }

        UpdatePairCount(ref count);
    }

    private void UpdatePairCount(ref int count)
    {
        count++;
        if (count > 2)
        {
            _isNonManifold = true;
        }
    }
}

internal readonly struct TopologyEdge
{
    private const byte NonManifold = 1 << 0;
    private const byte Boundary = 1 << 1;
    private const byte CoincidentLayers = 1 << 2;

    private readonly byte _flags;

    public TopologyEdge(in EdgeIncidence incidence)
    {
        TriangleCount = incidence.TriangleCount;
        _flags = (byte)((incidence.IsNonManifold ? NonManifold : 0)
            | (incidence.HasBoundary ? Boundary : 0)
            | (incidence.HasCoincidentLayers ? CoincidentLayers : 0));
    }

    public int TriangleCount { get; }
    public bool IsNonManifold => (_flags & NonManifold) != 0;
    public bool HasBoundary => (_flags & Boundary) != 0;
    public bool HasCoincidentLayers => (_flags & CoincidentLayers) != 0;
}

[InlineArray(8)]
internal struct InlineEdgeKeyBuffer
{
    [SuppressMessage("CodeQuality", "S1144", Justification = "required InlineArray backing field")]
    private int _element0;
}

[InlineArray(8)]
internal struct InlineEdgeValueBuffer
{
    [SuppressMessage("CodeQuality", "S1144", Justification = "required InlineArray backing field")]
    private TopologyEdge _element0;
}

internal struct TopologyEdgeMap
{
    private const int InlineCapacity = 8;

    private InlineEdgeKeyBuffer _keys;
    private InlineEdgeValueBuffer _values;
    private int _count;
    private Dictionary<int, TopologyEdge>? _overflow;

    public readonly int Count => _overflow?.Count ?? _count;
    public readonly KeyEnumerable Keys => new(this);

    public void Add(int key, TopologyEdge value)
    {
        if (_overflow != null)
        {
            _overflow.Add(key, value);
            return;
        }

        var index = 0;
        while (index < _count && _keys[index] < key)
        {
            index++;
        }

        if (index < _count && _keys[index] == key)
        {
            throw new ArgumentException("An edge with the same target already exists.", nameof(key));
        }

        if (_count < InlineCapacity)
        {
            for (var move = _count; move > index; move--)
            {
                _keys[move] = _keys[move - 1];
                _values[move] = _values[move - 1];
            }

            _keys[index] = key;
            _values[index] = value;
            _count++;
            return;
        }

        MoveToOverflow(InlineCapacity * 2);
        _overflow!.Add(key, value);
    }

    public void Clear()
    {
        if (_overflow != null)
        {
            _overflow.Clear();
        }
        else
        {
            _count = 0;
        }
    }

    public void EnsureCapacity(int capacity)
    {
        if (capacity <= InlineCapacity)
        {
            return;
        }

        if (_overflow != null)
        {
            _overflow.EnsureCapacity(capacity);
            return;
        }

        MoveToOverflow(capacity);
    }

    public readonly bool ContainsKey(int key)
    {
        if (_overflow != null)
        {
            return _overflow.ContainsKey(key);
        }

        for (var index = 0; index < _count; index++)
        {
            if (_keys[index] > key)
            {
                return false;
            }

            if (_keys[index] == key)
            {
                return true;
            }
        }

        return false;
    }

    public readonly TopologyEdge GetValueOrDefault(int key)
    {
        if (_overflow != null)
        {
            return _overflow.GetValueOrDefault(key);
        }

        for (var index = 0; index < _count; index++)
        {
            if (_keys[index] > key)
            {
                return default;
            }

            if (_keys[index] == key)
            {
                return _values[index];
            }
        }

        return default;
    }

    public readonly void CopySortedKeysTo(Span<int> output)
    {
        if (_overflow != null)
        {
            var index = 0;
            foreach (var key in _overflow.Keys)
            {
                output[index++] = key;
            }

            output[..index].Sort();
            return;
        }

        for (var index = 0; index < _count; index++)
        {
            output[index] = _keys[index];
        }
    }

    public readonly Enumerator GetEnumerator()
        => new(this);

    private void MoveToOverflow(int capacity)
    {
        var overflow = new Dictionary<int, TopologyEdge>(capacity);
        for (var index = 0; index < _count; index++)
        {
            overflow.Add(_keys[index], _values[index]);
        }

        _overflow = overflow;
        _count = 0;
    }

    internal readonly struct KeyEnumerable
    {
        private readonly InlineEdgeKeyBuffer _keys;
        private readonly int _count;
        private readonly Dictionary<int, TopologyEdge>? _overflow;

        public KeyEnumerable(in TopologyEdgeMap edges)
        {
            _keys = edges._keys;
            _count = edges._count;
            _overflow = edges._overflow;
        }

        public KeyEnumerator GetEnumerator()
            => new(_keys, _count, _overflow);
    }

    internal struct KeyEnumerator
    {
        private readonly InlineEdgeKeyBuffer _keys;
        private readonly int _count;
        private readonly bool _usesOverflow;
        private Dictionary<int, TopologyEdge>.KeyCollection.Enumerator _overflow;
        private int _index;

        public KeyEnumerator(
            InlineEdgeKeyBuffer keys,
            int count,
            Dictionary<int, TopologyEdge>? overflow)
        {
            _keys = keys;
            _count = count;
            _usesOverflow = overflow != null;
            _overflow = overflow?.Keys.GetEnumerator() ?? default;
            _index = 0;
        }

        public int Current { get; private set; }

        public bool MoveNext()
        {
            if (_usesOverflow)
            {
                if (!_overflow.MoveNext())
                {
                    return false;
                }

                Current = _overflow.Current;
                return true;
            }

            if (_index >= _count)
            {
                return false;
            }

            Current = _keys[_index++];
            return true;
        }
    }

    internal struct Enumerator
    {
        private readonly InlineEdgeKeyBuffer _keys;
        private readonly InlineEdgeValueBuffer _values;
        private readonly int _count;
        private readonly bool _usesOverflow;
        private Dictionary<int, TopologyEdge>.Enumerator _overflow;
        private int _index;

        public Enumerator(in TopologyEdgeMap edges)
        {
            _keys = edges._keys;
            _values = edges._values;
            _count = edges._count;
            _usesOverflow = edges._overflow != null;
            _overflow = edges._overflow?.GetEnumerator() ?? default;
            _index = 0;
        }

        public KeyValuePair<int, TopologyEdge> Current { get; private set; }

        public bool MoveNext()
        {
            if (_usesOverflow)
            {
                if (!_overflow.MoveNext())
                {
                    return false;
                }

                Current = _overflow.Current;
                return true;
            }

            if (_index >= _count)
            {
                return false;
            }

            Current = new KeyValuePair<int, TopologyEdge>(_keys[_index], _values[_index]);
            _index++;
            return true;
        }
    }
}
