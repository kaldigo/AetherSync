using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal struct SmallIntSet
{
    private int _first;
    private int _second;
    private int _count;
    private HashSet<int>? _overflow;

    public readonly int Count => _overflow?.Count ?? _count;

    public bool Add(int value)
    {
        if (_overflow != null)
        {
            return _overflow.Add(value);
        }

        if (_count > 0 && _first == value || _count > 1 && _second == value)
        {
            return false;
        }

        if (_count++ == 0)
        {
            _first = value;
            return true;
        }

        if (_count == 2)
        {
            _second = value;
            return true;
        }

        _overflow = new HashSet<int>(4) { _first, _second, value };
        _count = 0;
        return true;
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

    public readonly bool Contains(int value)
        => _overflow?.Contains(value)
        ?? (_count > 0 && _first == value || _count > 1 && _second == value);

    public readonly bool IsSubsetOf(in SmallIntSet other)
    {
        foreach (var value in this)
        {
            if (!other.Contains(value))
            {
                return false;
            }
        }

        return true;
    }

    public void EnsureCapacity(int capacity)
    {
        if (capacity <= 2)
        {
            return;
        }

        if (_overflow != null)
        {
            _overflow.EnsureCapacity(capacity);
            return;
        }

        _overflow = new HashSet<int>(capacity);
        if (_count > 0)
        {
            _overflow.Add(_first);
        }
        if (_count > 1)
        {
            _overflow.Add(_second);
        }

        _count = 0;
    }

    public readonly Enumerator GetEnumerator()
        => new(this);

    internal struct Enumerator
    {
        private readonly int _first;
        private readonly int _second;
        private readonly int _count;
        private readonly bool _usesOverflow;
        private HashSet<int>.Enumerator _overflow;
        private int _index;

        public Enumerator(in SmallIntSet values)
        {
            _first = values._first;
            _second = values._second;
            _count = values._count;
            _usesOverflow = values._overflow != null;
            _overflow = values._overflow?.GetEnumerator() ?? default;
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

            Current = _index++ == 0 ? _first : _second;
            return true;
        }
    }
}

[InlineArray(8)]
internal struct InlineTriangleBuffer
{
    [SuppressMessage("CodeQuality", "S1144", Justification = "required InlineArray backing field")]
    private int _element0;
}

internal struct TopologyTriangleSet
{
    private const int InlineCapacity = 8;

    private InlineTriangleBuffer _values;
    private int _count;
    private HashSet<int>? _overflow;

    public readonly int Count => _overflow?.Count ?? _count;

    public bool Add(int value)
    {
        if (_overflow != null)
        {
            return _overflow.Add(value);
        }

        var index = 0;
        while (index < _count && _values[index] < value)
        {
            index++;
        }

        if (index < _count && _values[index] == value)
        {
            return false;
        }

        if (_count < InlineCapacity)
        {
            for (var move = _count; move > index; move--)
            {
                _values[move] = _values[move - 1];
            }

            _values[index] = value;
            _count++;
            return true;
        }

        MoveToOverflow(InlineCapacity * 2);
        return _overflow!.Add(value);
    }

    public bool Remove(int value)
    {
        if (_overflow != null)
        {
            return _overflow.Remove(value);
        }

        for (var index = 0; index < _count; index++)
        {
            if (_values[index] > value)
            {
                return false;
            }

            if (_values[index] != value)
            {
                continue;
            }

            _count--;
            for (var move = index; move < _count; move++)
            {
                _values[move] = _values[move + 1];
            }

            _values[_count] = default;
            return true;
        }

        return false;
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

    public readonly void CopySortedTo(Span<int> output)
    {
        if (_overflow != null)
        {
            var index = 0;
            foreach (var value in _overflow)
            {
                output[index++] = value;
            }

            output[..index].Sort();
            return;
        }

        for (var index = 0; index < _count; index++)
        {
            output[index] = _values[index];
        }
    }

    public readonly Enumerator GetEnumerator()
        => new(this);

    private void MoveToOverflow(int capacity)
    {
        var overflow = new HashSet<int>(capacity);
        for (var index = 0; index < _count; index++)
        {
            overflow.Add(_values[index]);
        }

        _overflow = overflow;
        _count = 0;
    }

    internal struct Enumerator
    {
        private readonly InlineTriangleBuffer _values;
        private readonly int _count;
        private readonly bool _usesOverflow;
        private HashSet<int>.Enumerator _overflow;
        private int _index;

        public Enumerator(in TopologyTriangleSet values)
        {
            _values = values._values;
            _count = values._count;
            _usesOverflow = values._overflow != null;
            _overflow = values._overflow?.GetEnumerator() ?? default;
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

            Current = _values[_index++];
            return true;
        }
    }
}
