using System.Collections;

namespace LightlessSync.Utils;

public class RollingList<T> : IEnumerable<T>
{
    private readonly object _addLock = new();
    private readonly LinkedList<T> _list = new();

    public RollingList(int maximumCount)
    {
        if (maximumCount <= 0)
            throw new ArgumentException(message: null, nameof(maximumCount));

        MaximumCount = maximumCount;
    }

    public int Count => _list.Count;
    public int MaximumCount { get; }

    public T this[int index]
    {
        get
        {
            if (index < 0 || index >= Count)
                throw new ArgumentOutOfRangeException(nameof(index));

            return _list.Skip(index).First();
        }
    }

    public bool TryGetLast(out T value)
    {
        lock (_addLock)
        {
            if (_list.Count == 0)
            {
                value = default!;
                return false;
            }

            value = _list.Last!.Value;
            return true;
        }
    }

    public List<T> Snapshot()
    {
        lock (_addLock)
        {
            return new List<T>(_list);
        }
    }

    public void Add(T value)
    {
        lock (_addLock)
        {
            if (_list.Count == MaximumCount)
            {
                _list.RemoveFirst();
            }
            _list.AddLast(value);
        }
    }

    public IEnumerator<T> GetEnumerator() => _list.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}