using System.Collections;

namespace LightlessSync.Utils;

public class RollingList<T> : IEnumerable<T>
{
    private readonly Lock _addLock = new();
    private T[] _items;
    private int _start;
    private int _count;

    public RollingList(int maximumCount)
    {
        if (maximumCount <= 0)
            throw new ArgumentException(message: null, nameof(maximumCount));

        MaximumCount = maximumCount;
        _items = new T[Math.Min(maximumCount, 16)];
    }

    public int Count
    {
        get
        {
            lock (_addLock)
                return _count;
        }
    }

    public int MaximumCount { get; }

    public T this[int index]
    {
        get
        {
            lock (_addLock)
            {
                if ((uint)index >= (uint)_count)
                    throw new ArgumentOutOfRangeException(nameof(index));

                return _items[GetPhysicalIndex(index)];
            }
        }
    }

    public bool TryGetLast(out T value)
    {
        lock (_addLock)
        {
            if (_count == 0)
            {
                value = default!;
                return false;
            }

            value = _items[GetPhysicalIndex(_count - 1)];
            return true;
        }
    }

    public List<T> Snapshot()
    {
        lock (_addLock)
        {
            var snapshot = new List<T>(_count);
            for (var index = 0; index < _count; index++)
                snapshot.Add(_items[GetPhysicalIndex(index)]);
            return snapshot;
        }
    }

    public void Add(T value)
    {
        lock (_addLock)
        {
            if (_count < MaximumCount)
            {
                if (_count == _items.Length)
                    Grow();

                _items[GetPhysicalIndex(_count)] = value;
                _count++;
                return;
            }

            _items[_start] = value;
            _start = (_start + 1) % MaximumCount;
        }
    }

    public IEnumerator<T> GetEnumerator() => Snapshot().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private int GetPhysicalIndex(int index)
        => (_start + index) % _items.Length;

    private void Grow()
    {
        var resized = new T[Math.Min(MaximumCount, _items.Length * 2)];
        for (var index = 0; index < _count; index++)
            resized[index] = _items[GetPhysicalIndex(index)];

        _items = resized;
        _start = 0;
    }
}