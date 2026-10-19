using System.Buffers;

namespace LightlessSync.Services.Animation;

internal sealed class PapHavokBuffer : IDisposable
{
    private Storage? _storage;

    private PapHavokBuffer(Storage storage)
        => _storage = storage;

    internal Memory<byte> Memory => GetStorage().Memory;
    internal int Capacity => GetStorage().Bytes.Length;
    internal byte[] Array => GetStorage().Bytes;

    internal static PapHavokBuffer Own(byte[] bytes)
        => new(new Storage(bytes, bytes.Length, null));

    internal static PapHavokBuffer Rent(int length, ArrayPool<byte>? pool = null)
    {
        pool ??= PapHavokBufferPool.Shared;
        return new(new Storage(pool.Rent(length), length, pool));
    }

    internal PapHavokBuffer Retain()
    {
        Storage storage = GetStorage();
        storage.Retain();
        return new(storage);
    }

    public void Dispose()
        => Interlocked.Exchange(ref _storage, null)?.Release();

    private Storage GetStorage()
        => Volatile.Read(ref _storage) ?? throw new ObjectDisposedException(nameof(PapHavokBuffer));

    private sealed class Storage
    {
        private readonly ArrayPool<byte>? _pool;
        private readonly int _length;
        private byte[]? _bytes;
        private int _references = 1;

        internal Storage(byte[] bytes, int length, ArrayPool<byte>? pool)
        {
            _bytes = bytes;
            _length = length;
            _pool = pool;
        }

        internal byte[] Bytes => Volatile.Read(ref _bytes) ?? throw new ObjectDisposedException(nameof(PapHavokBuffer));
        internal Memory<byte> Memory => Bytes.AsMemory(0, _length);

        internal void Retain()
        {
            int count = Volatile.Read(ref _references);
            while (count > 0)
            {
                int previous = Interlocked.CompareExchange(ref _references, count + 1, count);
                if (previous == count)
                    return;
                count = previous;
            }
            throw new ObjectDisposedException(nameof(PapHavokBuffer));
        }

        internal void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0)
                return;
            ReturnBuffer();
        }

        private void ReturnBuffer()
        {
            byte[]? bytes = Interlocked.Exchange(ref _bytes, null);
            if (bytes is not null)
                _pool?.Return(bytes);
        }
    }
}

internal sealed class PapHavokBufferPool : ArrayPool<byte>
{
    internal static new PapHavokBufferPool Shared { get; } = new();
    private const int BlockSize = 4096;
    private static readonly TimeSpan SpareLifetime = TimeSpan.FromMinutes(1);
    private readonly Lock _lock = new();
    private readonly List<(byte[] Bytes, long ReturnedAt)> _buffers = [];
    private readonly TimeProvider _time;
    private int _storedBytes;

    internal PapHavokBufferPool(TimeProvider? time = null)
        => _time = time ?? TimeProvider.System;

    public override byte[] Rent(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumLength, AnimationGuardPolicy.MaximumPapBytes);
        if (minimumLength == 0)
            return [];
        int capacity = (minimumLength + BlockSize - 1) / BlockSize * BlockSize;
        lock (_lock)
        {
            int index = FindCapacity(capacity);
            if (index < _buffers.Count && _buffers[index].Bytes.Length <= capacity + capacity / 8)
            {
                byte[] buffer = _buffers[index].Bytes;
                _buffers.RemoveAt(index);
                _storedBytes -= buffer.Length;
                return buffer;
            }
        }
        return new byte[capacity];
    }

    public override void Return(byte[] array, bool clearArray = false)
    {
        if (array.Length == 0 || array.Length > AnimationGuardPolicy.MaximumPapBytes)
            return;
        if (clearArray)
            System.Array.Clear(array);
        lock (_lock)
        {
            if (array.Length > AnimationGuardPolicy.MaximumPapBytes - _storedBytes)
                return;
            _buffers.Insert(FindCapacity(array.Length), (array, _time.GetTimestamp()));
            _storedBytes += array.Length;
        }
    }

    internal void TrimExpired()
    {
        long now = _time.GetTimestamp();
        lock (_lock)
        {
            for (int index = _buffers.Count - 1; index >= 0; index--)
            {
                var buffer = _buffers[index];
                if (_time.GetElapsedTime(buffer.ReturnedAt, now) < SpareLifetime)
                    continue;
                _buffers.RemoveAt(index);
                _storedBytes -= buffer.Bytes.Length;
            }
        }
    }

    internal void Clear()
    {
        lock (_lock)
        {
            _buffers.Clear();
            _storedBytes = 0;
        }
    }

    private int FindCapacity(int capacity)
    {
        int low = 0, high = _buffers.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_buffers[middle].Bytes.Length < capacity)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
