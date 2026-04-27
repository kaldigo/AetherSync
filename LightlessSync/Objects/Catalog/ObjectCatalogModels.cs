using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Utils;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.Objects.Catalog;

internal enum ObjectCatalogKind
{
    BgObject = 0,
    Furniture = 1,
    Vfx = 2,
}

internal readonly record struct ObjectCatalogFilterCount(string Label, int Count);

internal sealed record ObjectCatalogFurnitureInfo(
    uint ItemRowId,
    uint IconId,
    ushort ModelKey,
    byte DyeCount,
    string Category,
    string Placement,
    string Usage,
    bool DestroyOnRemoval)
{
    private string? _searchText;

    public string SearchText
        => _searchText ??= BuildSearchText();

    private string BuildSearchText()
        => ObjectSearchTermUtility.BuildSearchText(
        [
            ItemRowId.ToString(),
            IconId.ToString(),
            ModelKey.ToString(),
            DyeCount.ToString(),
            Category,
            Placement,
            Usage,
            DestroyOnRemoval ? "destroy on removal" : "persistent",
        ]);
}

internal sealed record ObjectCatalogBgObjectInfo(
    IReadOnlyList<uint> TerritoryIds,
    IReadOnlyList<string> TerritoryNames)
{
    private string? _searchText;

    public static ObjectCatalogBgObjectInfo? Create(
        IReadOnlyList<uint> territoryIds,
        IReadOnlyList<string> territoryNames)
        => territoryIds.Count == 0 && territoryNames.Count == 0
            ? null
            : new ObjectCatalogBgObjectInfo(territoryIds, territoryNames);

    public string SearchText
        => _searchText ??= BuildSearchText();

    private string BuildSearchText()
        => ObjectSearchTermUtility.BuildSearchText(BuildSearchTerms());

    private IEnumerable<string> BuildSearchTerms()
    {
        foreach (uint territoryId in TerritoryIds)
        {
            yield return territoryId.ToString(CultureInfo.InvariantCulture);
        }

        foreach (string territoryName in TerritoryNames)
        {
            yield return territoryName;
        }
    }
}

internal enum ObjectCatalogSearchProfile
{
    Default,
    Vfx,
}

internal sealed record ObjectCatalogEntry
{
    private readonly string _searchText;

    public ObjectCatalogEntry(
        ObjectCatalogKind kind,
        string source,
        uint rowId,
        string name,
        string placementPath,
        string assetPath,
        ObjectCatalogFurnitureInfo? furnitureInfo = null,
        ObjectCatalogBgObjectInfo? bgObjectInfo = null,
        IReadOnlyList<PreviewModelInfo>? previewModels = null,
        IReadOnlyList<string>? previewModelPaths = null,
        IReadOnlyList<string>? additionalSearchTerms = null,
        ObjectCatalogSearchProfile searchProfile = ObjectCatalogSearchProfile.Default)
    {
        Kind              = kind;
        Source            = source;
        RowId             = rowId;
        Name              = name;
        PlacementPath     = placementPath;
        AssetPath         = assetPath;
        FurnitureInfo     = furnitureInfo;
        BgObjectInfo      = bgObjectInfo;
        PreviewModels     = ResolvePreviewModels(kind, placementPath, previewModels, previewModelPaths);
        PreviewModelPaths = ResolvePreviewModelPaths(PreviewModels, previewModelPaths);
        _searchText       = BuildSearchText(source, rowId, name, placementPath, assetPath, furnitureInfo, bgObjectInfo, PreviewModelPaths, additionalSearchTerms, searchProfile);
    }

    public ObjectCatalogKind Kind { get; }
    public string Source { get; }
    public uint RowId { get; }
    public string Name { get; }
    public string PlacementPath { get; }
    public string AssetPath { get; }
    public ObjectCatalogFurnitureInfo? FurnitureInfo { get; }
    public ObjectCatalogBgObjectInfo? BgObjectInfo { get; }
    public IReadOnlyList<PreviewModelInfo> PreviewModels { get; }
    public IReadOnlyList<string> PreviewModelPaths { get; }

    public string DisplayPath
        => string.IsNullOrWhiteSpace(AssetPath)
            ? PlacementPath
            : AssetPath;

    public bool Matches(string filter)
        => string.IsNullOrWhiteSpace(filter)
            || _searchText.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static string BuildSearchText(
        string source,
        uint rowId,
        string name,
        string placementPath,
        string assetPath,
        ObjectCatalogFurnitureInfo? furnitureInfo,
        ObjectCatalogBgObjectInfo? bgObjectInfo,
        IReadOnlyList<string> previewModelPaths,
        IReadOnlyList<string>? additionalSearchTerms,
        ObjectCatalogSearchProfile searchProfile)
    {
        return ObjectSearchTermUtility.BuildSearchText(EnumerateSearchTerms());

        IEnumerable<string?> EnumerateSearchTerms()
        {
            yield return name;

            if (searchProfile != ObjectCatalogSearchProfile.Vfx)
            {
                yield return source;
                yield return rowId.ToString();
            }

            yield return placementPath;
            yield return assetPath;

            foreach (string previewModelPath in previewModelPaths)
            {
                yield return previewModelPath;
            }

            if (additionalSearchTerms is not null)
            {
                foreach (string additionalTerm in additionalSearchTerms)
                {
                    yield return additionalTerm;
                }
            }

            if (furnitureInfo is not null)
            {
                yield return furnitureInfo.SearchText;
            }

            if (bgObjectInfo is not null)
            {
                yield return bgObjectInfo.SearchText;
            }
        }
    }

    private static IReadOnlyList<PreviewModelInfo> ResolvePreviewModels(
        ObjectCatalogKind kind,
        string placementPath,
        IReadOnlyList<PreviewModelInfo>? previewModels,
        IReadOnlyList<string>? previewModelPaths)
    {
        if (previewModels is { Count: > 0 })
        {
            return previewModels;
        }

        if (previewModelPaths is { Count: > 0 })
        {
            return previewModelPaths
                .Select(static modelPath => new PreviewModelInfo(modelPath, Matrix4x4.Identity))
                .ToArray();
        }

        return kind == ObjectCatalogKind.BgObject && !string.IsNullOrWhiteSpace(placementPath)
            ? [new PreviewModelInfo(placementPath, Matrix4x4.Identity)]
            : [];
    }

    private static IReadOnlyList<string> ResolvePreviewModelPaths(
        IReadOnlyList<PreviewModelInfo> previewModels,
        IReadOnlyList<string>? previewModelPaths)
    {
        if (previewModelPaths is { Count: > 0 })
        {
            return previewModelPaths;
        }

        return previewModels
            .Select(static model => model.ModelPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}

internal sealed class ObjectCatalogSection
{
    private readonly Lock _cacheLock = new();
    private readonly ObjectCatalogEntry[] _entries;
    private readonly ObjectCatalogFilterCount[] _sourceFilters;
    private readonly ObjectCatalogFilterCount[] _categoryFilters;
    private string _cachedSourceFilterText = string.Empty;
    private string _cachedSourceGroup = string.Empty;
    private ObjectCatalogEntry[]? _cachedSourceEntries;
    private string _cachedCategoryFilterText = string.Empty;
    private string _cachedCategoryGroup = string.Empty;
    private ObjectCatalogEntry[]? _cachedCategoryEntries;

    public ObjectCatalogSection(ObjectCatalogKind kind, string displayName, IReadOnlyList<ObjectCatalogEntry> entries)
    {
        Kind = kind;
        DisplayName = displayName;
        _entries = entries as ObjectCatalogEntry[] ?? entries.ToArray();
        _sourceFilters = BuildFilterCounts(_entries, static entry => entry.Source);
        _categoryFilters = BuildFilterCounts(_entries, static entry => entry.FurnitureInfo?.Category);
    }

    public ObjectCatalogKind Kind { get; }
    public string DisplayName { get; }
    public IReadOnlyList<ObjectCatalogEntry> Entries => _entries;
    public IReadOnlyList<ObjectCatalogFilterCount> SourceFilters => _sourceFilters;
    public IReadOnlyList<ObjectCatalogFilterCount> CategoryFilters => _categoryFilters;
    public int Count => _entries.Length;

    public IReadOnlyList<ObjectCatalogEntry> FilterBySource(string filter, string source)
    {
        string normalizedFilter = ObjectStringUtility.TrimOrEmpty(filter);
        string normalizedSource = ObjectStringUtility.TrimOrEmpty(source);
        if (normalizedFilter.Length == 0 && normalizedSource.Length == 0)
        {
            return _entries;
        }

        lock (_cacheLock)
        {
            if (string.Equals(_cachedSourceFilterText, normalizedFilter, StringComparison.Ordinal)
             && string.Equals(_cachedSourceGroup, normalizedSource, StringComparison.Ordinal)
             && _cachedSourceEntries is not null)
            {
                return _cachedSourceEntries;
            }
        }

        ObjectCatalogEntry[] filteredEntries = FilterEntries(_entries, normalizedFilter, normalizedSource, null);
        lock (_cacheLock)
        {
            _cachedSourceFilterText = normalizedFilter;
            _cachedSourceGroup = normalizedSource;
            _cachedSourceEntries = filteredEntries;
            return _cachedSourceEntries;
        }
    }

    public IReadOnlyList<ObjectCatalogEntry> FilterByCategory(string filter, string category)
    {
        string normalizedFilter = ObjectStringUtility.TrimOrEmpty(filter);
        string normalizedCategory = ObjectStringUtility.TrimOrEmpty(category);
        if (normalizedFilter.Length == 0 && normalizedCategory.Length == 0)
        {
            return _entries;
        }

        lock (_cacheLock)
        {
            if (string.Equals(_cachedCategoryFilterText, normalizedFilter, StringComparison.Ordinal)
             && string.Equals(_cachedCategoryGroup, normalizedCategory, StringComparison.Ordinal)
             && _cachedCategoryEntries is not null)
            {
                return _cachedCategoryEntries;
            }
        }

        ObjectCatalogEntry[] filteredEntries = FilterEntries(_entries, normalizedFilter, null, normalizedCategory);
        lock (_cacheLock)
        {
            _cachedCategoryFilterText = normalizedFilter;
            _cachedCategoryGroup = normalizedCategory;
            _cachedCategoryEntries = filteredEntries;
            return _cachedCategoryEntries;
        }
    }

    private static ObjectCatalogEntry[] FilterEntries(
        ObjectCatalogEntry[] entries,
        string filter,
        string? source,
        string? category)
    {
        List<ObjectCatalogEntry> filteredEntries = [];
        foreach (ObjectCatalogEntry entry in entries)
        {
            if (source is not null
             && source.Length > 0
             && !string.Equals(entry.Source, source, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (category is not null
             && category.Length > 0
             && !string.Equals(entry.FurnitureInfo?.Category, category, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (filter.Length > 0 && !entry.Matches(filter))
            {
                continue;
            }

            filteredEntries.Add(entry);
        }

        return filteredEntries.ToArray();
    }

    private static ObjectCatalogFilterCount[] BuildFilterCounts(
        ObjectCatalogEntry[] entries,
        Func<ObjectCatalogEntry, string?> selector)
    {
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        foreach (ObjectCatalogEntry entry in entries)
        {
            string? label = selector(entry);
            if (string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            counts[label] = counts.TryGetValue(label, out int count)
                ? count + 1
                : 1;
        }

        if (counts.Count == 0)
        {
            return [];
        }

        ObjectCatalogFilterCount[] filterCounts = new ObjectCatalogFilterCount[counts.Count];
        var index = 0;
        foreach ((string label, int count) in counts)
        {
            filterCounts[index++] = new ObjectCatalogFilterCount(label, count);
        }

        Array.Sort(filterCounts, static (left, right) =>
        {
            var countComparison = right.Count.CompareTo(left.Count);
            return countComparison != 0
                ? countComparison
                : StringComparer.OrdinalIgnoreCase.Compare(left.Label, right.Label);
        });

        return filterCounts;
    }
}

internal sealed class ObjectCatalogData
{
    private sealed class CatalogState
    {
        public CatalogState(
            ObjectCatalogSection bgObjects,
            ObjectCatalogSection furniture,
            ObjectCatalogSection vfx,
            IReadOnlyDictionary<ObjectCatalogEntryKey, ObjectCatalogEntry> entriesByPlacementPath)
        {
            BgObjects = bgObjects;
            Furniture = furniture;
            Vfx = vfx;
            EntriesByPlacementPath = entriesByPlacementPath;
            EntryCount = bgObjects.Count + furniture.Count + vfx.Count;
        }

        public ObjectCatalogSection BgObjects { get; }
        public ObjectCatalogSection Furniture { get; }
        public ObjectCatalogSection Vfx { get; }
        public int EntryCount { get; }
        public IReadOnlyDictionary<ObjectCatalogEntryKey, ObjectCatalogEntry> EntriesByPlacementPath { get; }
    }

    private static readonly IEqualityComparer<ObjectCatalogEntryKey> EntryKeyComparer = ObjectCatalogEntryKeyComparer.Instance;

    private CatalogState _state;

    public ObjectCatalogData(
        IReadOnlyList<ObjectCatalogEntry> bgObjectEntries,
        IReadOnlyList<ObjectCatalogEntry> furnitureEntries,
        IReadOnlyList<ObjectCatalogEntry> vfxEntries)
    {
        _state = BuildState(bgObjectEntries, furnitureEntries, vfxEntries);
    }

    public ObjectCatalogSection BgObjects => Volatile.Read(ref _state).BgObjects;
    public ObjectCatalogSection Furniture => Volatile.Read(ref _state).Furniture;
    public ObjectCatalogSection Vfx => Volatile.Read(ref _state).Vfx;
    public int EntryCount => Volatile.Read(ref _state).EntryCount;

    public void ReplaceSections(
        IReadOnlyList<ObjectCatalogEntry>? bgObjectEntries = null,
        IReadOnlyList<ObjectCatalogEntry>? furnitureEntries = null,
        IReadOnlyList<ObjectCatalogEntry>? vfxEntries = null)
    {
        CatalogState currentState = Volatile.Read(ref _state);
        ObjectCatalogSection nextBgObjects = bgObjectEntries is not null
            ? new ObjectCatalogSection(ObjectCatalogKind.BgObject, currentState.BgObjects.DisplayName, bgObjectEntries)
            : currentState.BgObjects;
        ObjectCatalogSection nextFurniture = furnitureEntries is not null
            ? new ObjectCatalogSection(ObjectCatalogKind.Furniture, currentState.Furniture.DisplayName, furnitureEntries)
            : currentState.Furniture;
        ObjectCatalogSection nextVfx = vfxEntries is not null
            ? new ObjectCatalogSection(ObjectCatalogKind.Vfx, currentState.Vfx.DisplayName, vfxEntries)
            : currentState.Vfx;

        CatalogState nextState = BuildState(nextBgObjects, nextFurniture, nextVfx);
        Volatile.Write(ref _state, nextState);
    }

    public IReadOnlyList<string> ResolvePreviewModelPaths(ObjectCatalogKind kind, string placementPath)
    {
        CatalogState state = Volatile.Read(ref _state);
        return state.EntriesByPlacementPath.TryGetValue(new ObjectCatalogEntryKey(kind, placementPath), out ObjectCatalogEntry? entry)
            ? entry.PreviewModelPaths
            : [];
    }

    public IReadOnlyList<PreviewModelInfo> ResolvePreviewModels(ObjectCatalogKind kind, string placementPath)
    {
        CatalogState state = Volatile.Read(ref _state);
        return state.EntriesByPlacementPath.TryGetValue(new ObjectCatalogEntryKey(kind, placementPath), out ObjectCatalogEntry? entry)
            ? entry.PreviewModels
            : [];
    }

    private static CatalogState BuildState(
        IReadOnlyList<ObjectCatalogEntry> bgObjectEntries,
        IReadOnlyList<ObjectCatalogEntry> furnitureEntries,
        IReadOnlyList<ObjectCatalogEntry> vfxEntries)
        => BuildState(
            new ObjectCatalogSection(ObjectCatalogKind.BgObject, "BgObjects", bgObjectEntries),
            new ObjectCatalogSection(ObjectCatalogKind.Furniture, "Furniture", furnitureEntries),
            new ObjectCatalogSection(ObjectCatalogKind.Vfx, "VFX", vfxEntries));

    private static CatalogState BuildState(
        ObjectCatalogSection bgObjects,
        ObjectCatalogSection furniture,
        ObjectCatalogSection vfx)
    {
        Dictionary<ObjectCatalogEntryKey, ObjectCatalogEntry> entriesByPlacementPath = BuildEntryIndex(bgObjects, furniture, vfx);
        return new CatalogState(bgObjects, furniture, vfx, entriesByPlacementPath);
    }

    private static Dictionary<ObjectCatalogEntryKey, ObjectCatalogEntry> BuildEntryIndex(
        ObjectCatalogSection bgObjects,
        ObjectCatalogSection furniture,
        ObjectCatalogSection vfx)
    {
        var entriesByPlacementPath = new Dictionary<ObjectCatalogEntryKey, ObjectCatalogEntry>(
            bgObjects.Count + furniture.Count + vfx.Count,
            EntryKeyComparer);

        AddEntries(entriesByPlacementPath, bgObjects.Entries);
        AddEntries(entriesByPlacementPath, furniture.Entries);
        AddEntries(entriesByPlacementPath, vfx.Entries);
        return entriesByPlacementPath;
    }

    private static void AddEntries(
        Dictionary<ObjectCatalogEntryKey, ObjectCatalogEntry> entriesByPlacementPath,
        IReadOnlyList<ObjectCatalogEntry> entries)
    {
        foreach (ObjectCatalogEntry entry in entries)
        {
            entriesByPlacementPath[new ObjectCatalogEntryKey(entry.Kind, entry.PlacementPath)] = entry;
        }
    }

    private readonly record struct ObjectCatalogEntryKey(ObjectCatalogKind Kind, string PlacementPath);

    private sealed class ObjectCatalogEntryKeyComparer : IEqualityComparer<ObjectCatalogEntryKey>
    {
        public static ObjectCatalogEntryKeyComparer Instance { get; } = new();

        public bool Equals(ObjectCatalogEntryKey x, ObjectCatalogEntryKey y)
            => x.Kind == y.Kind
            && StringComparer.OrdinalIgnoreCase.Equals(x.PlacementPath, y.PlacementPath);

        public int GetHashCode(ObjectCatalogEntryKey obj)
            => HashCode.Combine((int)obj.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PlacementPath));
    }
}
