namespace LightlessSync.UI.Optimization;

internal sealed class UiDerivedListCache<TKey, TItem>
    where TKey : notnull
{
    private readonly IEqualityComparer<TKey> _comparer;
    private bool _hasValue;
    private TKey _key = default!;
    private IReadOnlyList<TItem> _items = [];

    public UiDerivedListCache(IEqualityComparer<TKey>? comparer = null)
    {
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    public IReadOnlyList<TItem> Get(TKey key, Func<IReadOnlyList<TItem>> build)
    {
        if (_hasValue && _comparer.Equals(_key, key))
        {
            return _items;
        }

        IReadOnlyList<TItem> items = build();
        _key = key;
        _items = items;
        _hasValue = true;
        return _items;
    }

    public void Clear()
    {
        _hasValue = false;
        _key = default!;
        _items = [];
    }
}
