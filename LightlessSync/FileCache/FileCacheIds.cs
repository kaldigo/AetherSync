namespace LightlessSync.FileCache;

internal sealed class FileCacheIds
{
    private int _single;
    private List<int>? _multiple;

    private FileCacheIds(int single)
        => _single = single;

    public int Count => _multiple?.Count ?? 1;

    public int this[int index] => _multiple is null
        ? index == 0 ? _single : throw new ArgumentOutOfRangeException(nameof(index))
        : _multiple[index];

    public static FileCacheIds FromSingle(int id)
        => new(id);

    public int IndexOf(int id)
    {
        if (_multiple is null)
        {
            return _single == id ? 0 : -1;
        }

        return _multiple.IndexOf(id);
    }

    public void Add(int id)
    {
        if (_multiple is null)
        {
            _multiple = new List<int>(4) { _single };
        }

        _multiple.Add(id);
    }

    public void RemoveAt(int index)
    {
        if (_multiple is null)
        {
            throw new InvalidOperationException("The only file cache id cannot be removed from a shared hash group.");
        }

        if ((uint)index >= (uint)_multiple.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        _multiple.RemoveAt(index);
        if (_multiple.Count == 1)
        {
            _single = _multiple[0];
            _multiple = null;
        }
    }
}
