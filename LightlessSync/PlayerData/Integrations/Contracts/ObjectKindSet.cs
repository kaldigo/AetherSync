using LightlessSync.API.Data.Enum;
using System.Collections;
using System.Numerics;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Allocation-free set for ObjectKind in particular, using a bit field.
/// We use sets of ObjectKinds all over the place, so this makes a surprising
/// difference in the number of allocations we do in our critical paths.
/// </summary>
internal readonly struct ObjectKindSet : IEnumerable<ObjectKind>
{
    private readonly uint _bits;

    private ObjectKindSet(uint bits)
    {
        _bits = bits;
    }

    public static ObjectKindSet Empty => new(0);

    public int Count => BitOperations.PopCount(_bits);

    public bool IsEmpty => _bits == 0;

    public bool Contains(ObjectKind objectKind)
    {
        return (_bits & Bit(objectKind)) != 0;
    }

    public ObjectKindSet Add(ObjectKind objectKind)
    {
        return new ObjectKindSet(_bits | Bit(objectKind));
    }

    public ObjectKindSet Remove(ObjectKind objectKind)
    {
        return new ObjectKindSet(_bits & ~Bit(objectKind));
    }

    public ObjectKindSet Union(ObjectKindSet other)
    {
        return new ObjectKindSet(_bits | other._bits);
    }

    public ObjectKindSet Intersect(ObjectKindSet other)
    {
        return new ObjectKindSet(_bits & other._bits);
    }

    public bool Overlaps(ObjectKindSet other)
    {
        return (_bits & other._bits) != 0;
    }

    public bool SetEquals(ObjectKindSet other)
    {
        return _bits == other._bits;
    }

    public ObjectKind[] ToArray()
    {
        var result = new ObjectKind[Count];
        var index = 0;
        foreach (var objectKind in this)
        {
            result[index++] = objectKind;
        }

        return result;
    }

    public static ObjectKindSet From(IEnumerable<ObjectKind> objectKinds)
    {
        return objectKinds.Aggregate(Empty, (current, objectKind) => current.Add(objectKind));
    }

    public static ObjectKindSet From(ObjectKind objectKind)
    {
        return Empty.Add(objectKind);
    }

    public Enumerator GetEnumerator()
    {
        return new Enumerator(_bits);
    }

    IEnumerator<ObjectKind> IEnumerable<ObjectKind>.GetEnumerator()
    {
        return GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    private static uint Bit(ObjectKind objectKind)
    {
        var value = (int)objectKind;
        if ((uint)value >= 32)
        {
            throw new ArgumentOutOfRangeException(nameof(objectKind), objectKind, null);
        }

        return 1u << value;
    }

    internal struct Enumerator(uint remaining) : IEnumerator<ObjectKind>
    {
        private uint _remaining = remaining;

        public ObjectKind Current { get; private set; }

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (_remaining == 0)
            {
                return false;
            }

            var value = BitOperations.TrailingZeroCount(_remaining);
            _remaining &= _remaining - 1;
            Current = (ObjectKind)value;
            return true;
        }

        public void Reset()
        {
            throw new NotSupportedException();
        }

        public void Dispose() { }
    }
}