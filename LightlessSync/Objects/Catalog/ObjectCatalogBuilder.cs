using Dalamud.Plugin.Services;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Utils;
using Lumina.Excel.Sheets;
using System.Numerics;

namespace LightlessSync.Objects.Catalog;

internal sealed class ObjectCatalogBuilder
{
    private readonly record struct CatalogCandidate(ObjectCatalogEntry Entry, int Priority);

    private static readonly SharedGroupAssetInfo EmptySharedGroupAssets = new([], [], [], []);
    private static readonly IComparer<ObjectCatalogEntry> NameSourcePathComparer = Comparer<ObjectCatalogEntry>.Create(static (left, right) =>
    {
        var nameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        if (nameComparison != 0)
        {
            return nameComparison;
        }

        var sourceComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Source, right.Source);
        if (sourceComparison != 0)
        {
            return sourceComparison;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left.DisplayPath, right.DisplayPath);
    });
    private static readonly IComparer<ObjectCatalogEntry> SourceNamePathComparer = Comparer<ObjectCatalogEntry>.Create(static (left, right) =>
    {
        var sourceComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Source, right.Source);
        if (sourceComparison != 0)
        {
            return sourceComparison;
        }

        var nameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        if (nameComparison != 0)
        {
            return nameComparison;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left.DisplayPath, right.DisplayPath);
    });

    private readonly IDataManager _gameData;
    private readonly IObjectAssetIndex _assetIndex;

    public ObjectCatalogBuilder(IDataManager gameData, IObjectAssetIndex assetIndex)
    {
        _gameData = gameData;
        _assetIndex = assetIndex;
    }

    public ObjectCatalogData Build()
        => new(
            BuildBgObjectEntries(),
            BuildFurnitureEntries(),
            BuildVfxEntries());

    public IReadOnlyList<ObjectCatalogEntry> BuildBgObjectEntries()
    {
        IReadOnlyList<GameDataBgObjectAsset> gameDataAssets = _assetIndex.GetGameDataBgObjectAssets();
        IReadOnlyList<ObservedBgAsset> observedAssets = _assetIndex.GetObservedBgObjectAssets();
        Dictionary<string, CatalogCandidate> entries = new(gameDataAssets.Count + observedAssets.Count, StringComparer.OrdinalIgnoreCase);

        foreach (GameDataBgObjectAsset asset in gameDataAssets)
        {
            AddBgObjectEntry(
                entries,
                asset.Source,
                11,
                asset.RowId,
                ObjectCatalogLabelResolver.BuildPathLabel(asset.Source, asset.SourcePath),
                asset.ModelPath,
                BuildBgObjectInfo(asset),
                asset.SearchTerms);
        }

        foreach (ObservedBgAsset observedAsset in observedAssets)
        {
            AddBgObjectEntry(
                entries,
                observedAsset.Source,
                20,
                rowId: 0,
                ObjectCatalogLabelResolver.BuildPathLabel(observedAsset.Source, observedAsset.Path),
                observedAsset.Path,
                BuildBgObjectInfo(observedAsset.TerritoryIds, observedAsset.TerritoryNames),
                observedAsset.SearchTerms);
        }

        return MaterializeEntries(entries, NameSourcePathComparer);
    }

    public IReadOnlyList<ObjectCatalogEntry> BuildFurnitureEntries()
    {
        var housingFurniture = _gameData.GetExcelSheet<HousingFurniture>()!;
        var housingYardObjects = _gameData.GetExcelSheet<HousingYardObject>()!;
        Dictionary<string, CatalogCandidate> entries = new(StringComparer.OrdinalIgnoreCase);

        foreach (HousingFurniture row in housingFurniture)
        {
            if (row.RowId == 0 || row.ModelKey == 0)
            {
                continue;
            }

            AddFurnitureEntry(entries, "housing furniture", 0, row, BuildIndoorHousingSharedGroupPath(row.ModelKey));
        }

        foreach (HousingYardObject row in housingYardObjects)
        {
            if (row.RowId == 0 || row.ModelKey == 0)
            {
                continue;
            }

            AddFurnitureEntry(entries, "housing yard object", 1, row, BuildOutdoorHousingSharedGroupPath(row.ModelKey));
        }

        return MaterializeEntries(entries, NameSourcePathComparer);
    }

    public IReadOnlyList<ObjectCatalogEntry> BuildVfxEntries()
    {
        IReadOnlyList<RuntimeVfxAsset> standaloneVfxAssets = _assetIndex.GetStandaloneVfxAssets();
        Dictionary<string, ObjectCatalogEntry> entries = new(standaloneVfxAssets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (RuntimeVfxAsset vfxAsset in standaloneVfxAssets)
        {
            entries[vfxAsset.Path] = new ObjectCatalogEntry(
                ObjectCatalogKind.Vfx,
                vfxAsset.Source,
                rowId: 0,
                ObjectCatalogLabelResolver.BuildPathLabel(vfxAsset.Source, vfxAsset.Path),
                vfxAsset.Path,
                vfxAsset.Path,
                additionalSearchTerms: vfxAsset.SearchTerms,
                searchProfile: ObjectCatalogSearchProfile.Vfx);
        }

        return MaterializeEntries(entries.Values, SourceNamePathComparer);
    }

    private void AddFurnitureEntry(
        Dictionary<string, CatalogCandidate> entries,
        string sourceName,
        int sourcePriority,
        HousingFurniture row,
        string sharedGroupPath)
    {
        if (!IsCatalogSharedGroupPathAvailable(sharedGroupPath))
        {
            return;
        }

        SharedGroupAssetInfo sharedGroupAssets = GetSharedGroupAssetsOrEmpty(sharedGroupPath);
        var name = ObjectCatalogLabelResolver.BuildItemLabel(row.Item, sourceName);
        AddFurnitureCatalogEntry(
            entries,
            sourceName,
            sourcePriority,
            row.RowId,
            name,
            sharedGroupPath,
            BuildFurnitureInfo(row),
            sharedGroupAssets);
    }

    private void AddFurnitureEntry(
        Dictionary<string, CatalogCandidate> entries,
        string sourceName,
        int sourcePriority,
        HousingYardObject row,
        string sharedGroupPath)
    {
        if (!IsCatalogSharedGroupPathAvailable(sharedGroupPath))
        {
            return;
        }

        SharedGroupAssetInfo sharedGroupAssets = GetSharedGroupAssetsOrEmpty(sharedGroupPath);
        var name = ObjectCatalogLabelResolver.BuildItemLabel(row.Item, sourceName);
        AddFurnitureCatalogEntry(
            entries,
            sourceName,
            sourcePriority,
            row.RowId,
            name,
            sharedGroupPath,
            BuildFurnitureInfo(row),
            sharedGroupAssets);
    }

    private static void AddBgObjectEntry(
        Dictionary<string, CatalogCandidate> entries,
        string sourceName,
        int sourcePriority,
        uint rowId,
        string name,
        string modelPath,
        ObjectCatalogBgObjectInfo? bgObjectInfo,
        IReadOnlyList<string> searchTerms)
    {
        if (entries.TryGetValue(modelPath, out CatalogCandidate existing) && existing.Priority <= sourcePriority)
        {
            return;
        }

        entries[modelPath] = new CatalogCandidate(
            new ObjectCatalogEntry(
                ObjectCatalogKind.BgObject,
                sourceName,
                rowId,
                name,
                modelPath,
                modelPath,
                bgObjectInfo: bgObjectInfo,
                previewModels: [new PreviewModelInfo(modelPath, Matrix4x4.Identity)],
                additionalSearchTerms: searchTerms),
            sourcePriority);
    }

    private static ObjectCatalogBgObjectInfo? BuildBgObjectInfo(GameDataBgObjectAsset asset)
        => ObjectCatalogBgObjectInfo.Create(asset.TerritoryIds, asset.TerritoryNames);

    private static ObjectCatalogBgObjectInfo? BuildBgObjectInfo(
        IReadOnlyList<uint> territoryIds,
        IReadOnlyList<string> territoryNames)
        => ObjectCatalogBgObjectInfo.Create(territoryIds, territoryNames);

    private static void AddFurnitureCatalogEntry(
        Dictionary<string, CatalogCandidate> entries,
        string sourceName,
        int sourcePriority,
        uint rowId,
        string name,
        string sharedGroupPath,
        ObjectCatalogFurnitureInfo furnitureInfo,
        SharedGroupAssetInfo sharedGroupAssets)
    {
        if (entries.TryGetValue(sharedGroupPath, out CatalogCandidate existing) && existing.Priority <= sourcePriority)
        {
            return;
        }

        entries[sharedGroupPath] = new CatalogCandidate(
            new ObjectCatalogEntry(
                ObjectCatalogKind.Furniture,
                sourceName,
                rowId,
                name,
                sharedGroupPath,
                sharedGroupPath,
                furnitureInfo: furnitureInfo,
                previewModels: sharedGroupAssets.PreviewModels,
                additionalSearchTerms: BuildFurnitureSearchTerms(sharedGroupAssets)),
            sourcePriority);
    }

    private bool IsCatalogSharedGroupPathAvailable(string sharedGroupPath)
        => ObjectPathRules.IsCatalogSharedGroupPath(sharedGroupPath)
        && _gameData.FileExists(sharedGroupPath);

    private SharedGroupAssetInfo GetSharedGroupAssetsOrEmpty(string sharedGroupPath)
    {
        if (_assetIndex.TryGetSharedGroupAssets(sharedGroupPath, out SharedGroupAssetInfo? resolvedSharedGroupAssets))
        {
            return resolvedSharedGroupAssets;
        }

        return EmptySharedGroupAssets;
    }

    private static ObjectCatalogFurnitureInfo BuildFurnitureInfo(HousingFurniture row)
        => BuildFurnitureInfo(
            row.Item,
            row.ModelKey,
            TryGetBooleanValue(row.DestroyOnRemoval),
            GetLabel(row.Placement),
            GetLabel(row.UsageType));

    private static ObjectCatalogFurnitureInfo BuildFurnitureInfo(HousingYardObject row)
        => BuildFurnitureInfo(
            row.Item,
            row.ModelKey,
            TryGetBooleanValue(row.DestroyOnRemoval),
            string.Empty,
            GetLabel(row.UsageType));

    private static ObjectCatalogFurnitureInfo BuildFurnitureInfo(
        object? itemLink,
        ushort modelKey,
        bool destroyOnRemoval,
        string? placement,
        string? usage)
    {
        var item = ObjectCatalogLabelResolver.ResolveLinkedValue(itemLink);
        var itemRowId = (uint)TryGetNumericValue(ObjectCatalogReflectionUtility.TryGetValue(item, "RowId"));
        var iconId = (uint)Math.Max(0, TryGetNumericValue(ObjectCatalogReflectionUtility.TryGetValue(item, "Icon")));
        var dyeCount = (byte)Math.Clamp(TryGetNumericValue(ObjectCatalogReflectionUtility.TryGetValue(item, "DyeCount")), byte.MinValue, byte.MaxValue);
        var category =
            GetPropertyLabel(item, "ItemSearchCategory")
            ?? GetPropertyLabel(item, "ItemUICategory");

        return new ObjectCatalogFurnitureInfo(
            itemRowId,
            iconId,
            modelKey,
            dyeCount,
            category ?? string.Empty,
            placement ?? string.Empty,
            usage ?? string.Empty,
            destroyOnRemoval);
    }

    private static string? GetLabel(object? value)
    {
        var label = ObjectCatalogLabelResolver.TryExtractLabel(value, 2);
        if (!string.IsNullOrWhiteSpace(label))
        {
            return label;
        }

        var resolvedValue = ObjectCatalogLabelResolver.ResolveLinkedValue(value);
        var fallbackLabel = ObjectCatalogLabelResolver.NormalizeLabel(resolvedValue?.ToString() ?? value?.ToString() ?? string.Empty);
        return fallbackLabel.All(static c => char.IsDigit(c))
            ? null
            : fallbackLabel;
    }

    private static IReadOnlyList<string> BuildFurnitureSearchTerms(SharedGroupAssetInfo sharedGroupAssets)
        => ObjectSearchTermUtility.BuildStableTerms(
            sharedGroupAssets.PreviewModelPaths,
            sharedGroupAssets.NestedSharedGroupPaths);

    private static ObjectCatalogEntry[] MaterializeEntries(
        Dictionary<string, CatalogCandidate> candidates,
        IComparer<ObjectCatalogEntry> comparer)
    {
        List<ObjectCatalogEntry> entries = new(candidates.Count);
        foreach (CatalogCandidate candidate in candidates.Values)
        {
            entries.Add(candidate.Entry);
        }

        entries.Sort(comparer);
        return entries.ToArray();
    }

    private static ObjectCatalogEntry[] MaterializeEntries(
        IEnumerable<ObjectCatalogEntry> entries,
        IComparer<ObjectCatalogEntry> comparer)
    {
        List<ObjectCatalogEntry> materializedEntries =
        [
            .. entries,
        ];
        if (materializedEntries.Count == 0)
        {
            return [];
        }

        materializedEntries.Sort(comparer);
        return materializedEntries.ToArray();
    }

    private static string? GetPropertyLabel(object? value, string propertyName)
        => GetLabel(ObjectCatalogReflectionUtility.TryGetValue(value, propertyName));

    private static int TryGetNumericValue(object? value)
    {
        if (value is null)
        {
            return 0;
        }

        try
        {
            return value switch
            {
                byte byteValue => byteValue,
                sbyte sbyteValue => sbyteValue,
                short shortValue => shortValue,
                ushort ushortValue => ushortValue,
                int intValue => intValue,
                uint uintValue when uintValue <= int.MaxValue => (int)uintValue,
                long longValue when longValue is >= int.MinValue and <= int.MaxValue => (int)longValue,
                ulong ulongValue when ulongValue <= int.MaxValue => (int)ulongValue,
                bool boolValue => boolValue ? 1 : 0,
                _ => Convert.ToInt32(value),
            };
        }
        catch
        {
            return 0;
        }
    }

    private static bool TryGetBooleanValue(object? value)
        => value switch
        {
            true => true,
            false => false,
            byte byteValue => byteValue != 0,
            sbyte sbyteValue => sbyteValue != 0,
            short shortValue => shortValue != 0,
            ushort ushortValue => ushortValue != 0,
            int intValue => intValue != 0,
            uint uintValue => uintValue != 0,
            long longValue => longValue != 0,
            ulong ulongValue => ulongValue != 0,
            _ => false,
        };

    private static string BuildIndoorHousingSharedGroupPath(ushort modelKey)
        => $"bgcommon/hou/indoor/general/{modelKey:D4}/asset/fun_b0_m{modelKey:D4}.sgb";

    private static string BuildOutdoorHousingSharedGroupPath(ushort modelKey)
        => $"bgcommon/hou/outdoor/general/{modelKey:D4}/asset/gar_b0_m{modelKey:D4}.sgb";
}
