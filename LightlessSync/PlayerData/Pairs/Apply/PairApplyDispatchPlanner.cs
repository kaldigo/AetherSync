using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply dispatch planning with state callbacks </summary>
internal sealed class PairApplyDispatchPlanner : IPairApplyDispatchPlanner
{
    private readonly Func<bool> _getForceApplyCustomization;
    private readonly Func<bool> _getForceApplyMods;
    private readonly Action<bool> _setForceApplyCustomization;
    private readonly Action<bool> _setForceApplyMods;
    private readonly Func<bool> _consumeForceApplyMods;
    private readonly Func<string?> _getCachedDataHash;
    private readonly Func<bool> _getRedrawOnNextApplication;
    private readonly Func<Guid, CharacterData, bool, bool, Dictionary<ObjectKind, HashSet<PlayerChanges>>> _resolveUpdatedData;

    public PairApplyDispatchPlanner(
        Func<bool> getForceApplyCustomization,
        Func<bool> getForceApplyMods,
        Action<bool> setForceApplyCustomization,
        Action<bool> setForceApplyMods,
        Func<bool> consumeForceApplyMods,
        Func<string?> getCachedDataHash,
        Func<bool> getRedrawOnNextApplication,
        Func<Guid, CharacterData, bool, bool, Dictionary<ObjectKind, HashSet<PlayerChanges>>> resolveUpdatedData)
    {
        _getForceApplyCustomization = getForceApplyCustomization;
        _getForceApplyMods = getForceApplyMods;
        _setForceApplyCustomization = setForceApplyCustomization;
        _setForceApplyMods = setForceApplyMods;
        _consumeForceApplyMods = consumeForceApplyMods;
        _getCachedDataHash = getCachedDataHash;
        _getRedrawOnNextApplication = getRedrawOnNextApplication;
        _resolveUpdatedData = resolveUpdatedData;
    }

    public bool TryPlanDispatch(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, out PairApplyDispatchPlan plan)
    {
        var effectiveForceApplyCustomization = forceApplyCustomization || _getForceApplyCustomization();
        var effectiveForceApplyMods = _getForceApplyMods() || effectiveForceApplyCustomization;

        if (string.Equals(characterData.DataHash.Value, _getCachedDataHash() ?? string.Empty, StringComparison.Ordinal)
            && !effectiveForceApplyCustomization
            && !effectiveForceApplyMods
            && !_getRedrawOnNextApplication())
        {
            plan = default;
            return false;
        }

        var updatedData = _resolveUpdatedData(applicationBase, characterData, effectiveForceApplyCustomization, effectiveForceApplyMods);
        if (updatedData.Count == 0)
        {
            plan = default;
            return false;
        }

        _setForceApplyCustomization(effectiveForceApplyCustomization);
        _setForceApplyMods(effectiveForceApplyMods);
        var consumedForceApplyMods = _consumeForceApplyMods();

        var updateModdedPaths = updatedData.Values.Any(v => v.Contains(PlayerChanges.ModFiles));
        var updateManip = updatedData.Values.Any(v => v.Contains(PlayerChanges.ModManip));
        plan = new PairApplyDispatchPlan(updatedData, updateModdedPaths, updateManip, consumedForceApplyMods);
        return true;
    }
}
