namespace LightlessSync.FileCache;

internal readonly struct FileCacheEntries
{
    private readonly FileCacheEntity? _single;
    private readonly FileCacheEntity[]? _multiple;

    private FileCacheEntries(FileCacheEntity? single, FileCacheEntity[]? multiple)
    {
        _single = single;
        _multiple = multiple;
    }

    public int Count => _multiple?.Length ?? (_single is null ? 0 : 1);

    public bool IsEmpty => _single is null && _multiple is null;

    public FileCacheEntity this[int index] => _multiple is not null
        ? _multiple[index]
        : index == 0 && _single is not null
            ? _single
            : throw new ArgumentOutOfRangeException(nameof(index));

    public static FileCacheEntries FromSingle(FileCacheEntity entry)
        => new(entry, null);

    public static FileCacheEntries FromMultiple(FileCacheEntity[] entries)
        => new(null, entries);

    public Enumerator GetEnumerator()
        => new(_single, _multiple);

    internal struct Enumerator
    {
        private readonly FileCacheEntity? _single;
        private readonly FileCacheEntity[]? _multiple;
        private int _index;

        public Enumerator(FileCacheEntity? single, FileCacheEntity[]? multiple)
        {
            _single = single;
            _multiple = multiple;
            _index = -1;
        }

        public readonly FileCacheEntity Current
            => _multiple is null ? _single! : _multiple[_index];

        public bool MoveNext()
        {
            var next = _index + 1;
            var count = _multiple?.Length ?? (_single is null ? 0 : 1);
            if (next >= count)
            {
                return false;
            }

            _index = next;
            return true;
        }
    }
}
