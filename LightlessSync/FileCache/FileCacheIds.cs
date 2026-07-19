namespace LightlessSync.FileCache;

internal readonly struct FileCacheIds
{
    private readonly int _single;
    private readonly int[]? _multiple;

    private FileCacheIds(int single, int[]? multiple)
    {
        _single = single;
        _multiple = multiple;
    }

    public int Count => _multiple?.Length ?? 1;

    public int this[int index] => _multiple is null
        ? index == 0 ? _single : throw new ArgumentOutOfRangeException(nameof(index))
        : _multiple[index];

    public static FileCacheIds FromSingle(int id)
        => new(id, null);

    public int IndexOf(int id)
    {
        if (_multiple is null)
        {
            return _single == id ? 0 : -1;
        }

        return Array.IndexOf(_multiple, id);
    }

    public FileCacheIds Add(int id)
    {
        if (_multiple is null)
        {
            return new FileCacheIds(0, [_single, id]);
        }

        var replacement = new int[_multiple.Length + 1];
        _multiple.CopyTo(replacement, 0);
        replacement[^1] = id;
        return new FileCacheIds(0, replacement);
    }

    public FileCacheIds RemoveAt(int index)
    {
        if (_multiple is null)
        {
            if (index != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return default;
        }

        if ((uint)index >= (uint)_multiple.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (_multiple.Length == 2)
        {
            return FromSingle(_multiple[index == 0 ? 1 : 0]);
        }

        var replacement = new int[_multiple.Length - 1];
        _multiple.AsSpan(0, index).CopyTo(replacement);
        _multiple.AsSpan(index + 1).CopyTo(replacement.AsSpan(index));
        return new FileCacheIds(0, replacement);
    }
}
