using System.Collections;
using System.Collections.Immutable;

namespace LightlessSync.Utils
{
    public sealed class SnapshotSet<T> : ICollection<T>, IReadOnlyCollection<T>
    {
        private ImmutableHashSet<T> _items;

        public SnapshotSet() : this(EqualityComparer<T>.Default) { }

        public SnapshotSet(IEqualityComparer<T> comparer)
        {
            _items = ImmutableHashSet.Create(comparer);
        }

        public ImmutableHashSet<T> Snapshot => Volatile.Read(ref _items);
        public int Count => Snapshot.Count;
        public bool IsReadOnly => false;

        public bool Update(Func<ImmutableHashSet<T>, ImmutableHashSet<T>> update)
            => ImmutableInterlocked.Update(ref _items, update);

        public bool Add(T item)
            => ImmutableInterlocked.Update(ref _items, static (items, value) => items.Add(value), item);

        void ICollection<T>.Add(T item) => Add(item);

        public bool Remove(T item)
            => ImmutableInterlocked.Update(ref _items, static (items, value) => items.Remove(value), item);

        public void Clear() => Update(static items => items.Clear());
        public bool Contains(T item) => Snapshot.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => ((ICollection<T>)Snapshot).CopyTo(array, arrayIndex);
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Snapshot).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}