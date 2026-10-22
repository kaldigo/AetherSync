using System.Collections;
using System.Collections.Immutable;

namespace LightlessSync.Utils
{
    public sealed class SnapshotList<T> : ICollection<T>, IReadOnlyList<T>
    {
        private ImmutableList<T> _items = [];

        public ImmutableList<T> Snapshot => Volatile.Read(ref _items);
        public int Count => Snapshot.Count;
        public bool IsReadOnly => false;
        public T this[int index] => Snapshot[index];

        public bool Update(Func<ImmutableList<T>, ImmutableList<T>> update)
            => ImmutableInterlocked.Update(ref _items, update);

        public void Add(T item)
        {
            ImmutableInterlocked.Update(ref _items, static (items, value) => items.Add(value), item);
        }

        public bool AddIfAbsent(T item)
            => ImmutableInterlocked.Update(ref _items,
                static (items, value) => items.Contains(value) ? items : items.Add(value), item);

        public bool Remove(T item)
            => ImmutableInterlocked.Update(ref _items, static (items, value) => items.Remove(value), item);

        public void Clear()
        {
            Interlocked.Exchange(ref _items, ImmutableList<T>.Empty);
        }

        public void RemoveAt(int index)
        {
            ImmutableInterlocked.Update(ref _items, static (items, value) => items.RemoveAt(value), index);
        }

        public bool Contains(T item) => Snapshot.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => Snapshot.CopyTo(array, arrayIndex);
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Snapshot).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}