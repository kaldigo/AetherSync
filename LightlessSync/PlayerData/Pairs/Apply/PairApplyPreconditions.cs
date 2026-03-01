using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> pre dispatch apply checks with delegate callbacks </summary>
internal sealed class PairApplyPreconditions : IPairApplyPreconditions
{
    private const string ApplyCharacterDataOperation = "ApplyCharacterData";

    private readonly Func<UserData> _getPrimaryUserData;
    private readonly Func<string, Guid, bool> _blockIfBlacklisted;
    private readonly Action _setLastApplyAttemptAtNow;
    private readonly Action _clearFailureState;
    private readonly Func<Guid, CharacterData?, bool> _tryValidateCharacterDataForApply;
    private readonly Func<Guid, CharacterData, bool, UserData, bool> _tryDeferForRuntimeState;
    private readonly Func<bool> _hasReadyHandler;
    private readonly Func<bool> _tryConstructHandlerFromTracking;
    private readonly Func<bool> _hasTrackedActorCandidate;
    private readonly ILogger _logger;
    private readonly Func<string> _getLogIdentifier;
    private readonly Func<bool> _getForceApplyMods;
    private readonly Func<string?> _getCachedDataHash;

    public PairApplyPreconditions(
        Func<UserData> getPrimaryUserData,
        Func<string, Guid, bool> blockIfBlacklisted,
        Action setLastApplyAttemptAtNow,
        Action clearFailureState,
        Func<Guid, CharacterData?, bool> tryValidateCharacterDataForApply,
        Func<Guid, CharacterData, bool, UserData, bool> tryDeferForRuntimeState,
        Func<bool> hasReadyHandler,
        Func<bool> tryConstructHandlerFromTracking,
        Func<bool> hasTrackedActorCandidate,
        ILogger logger,
        Func<string> getLogIdentifier,
        Func<bool> getForceApplyMods,
        Func<string?> getCachedDataHash)
    {
        _getPrimaryUserData = getPrimaryUserData;
        _blockIfBlacklisted = blockIfBlacklisted;
        _setLastApplyAttemptAtNow = setLastApplyAttemptAtNow;
        _clearFailureState = clearFailureState;
        _tryValidateCharacterDataForApply = tryValidateCharacterDataForApply;
        _tryDeferForRuntimeState = tryDeferForRuntimeState;
        _hasReadyHandler = hasReadyHandler;
        _tryConstructHandlerFromTracking = tryConstructHandlerFromTracking;
        _hasTrackedActorCandidate = hasTrackedActorCandidate;
        _logger = logger;
        _getLogIdentifier = getLogIdentifier;
        _getForceApplyMods = getForceApplyMods;
        _getCachedDataHash = getCachedDataHash;
    }

    public bool TryPrepare(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, out UserData user)
    {
        user = _getPrimaryUserData();

        if (_blockIfBlacklisted(ApplyCharacterDataOperation, applicationBase))
        {
            return false;
        }

        _setLastApplyAttemptAtNow();
        _clearFailureState();

        if (!_tryValidateCharacterDataForApply(applicationBase, characterData))
        {
            return false;
        }

        return !_tryDeferForRuntimeState(applicationBase, characterData, forceApplyCustomization, user);
    }

    public PairApplyHandlerReadyState EnsureHandlerReady()
    {
        if (_hasReadyHandler())
        {
            return PairApplyHandlerReadyState.Ready;
        }

        if (_tryConstructHandlerFromTracking())
        {
            return PairApplyHandlerReadyState.Ready;
        }

        return _hasTrackedActorCandidate()
            ? PairApplyHandlerReadyState.NotReady
            : PairApplyHandlerReadyState.Invalid;
    }

    public void LogApplyCharacterDataState(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization)
    {
        _logger.LogDebug("[BASE-{appbase}] Applying data for {player}, forceApplyCustomization: {forced}, forceApplyMods: {forceMods}",
            applicationBase, _getLogIdentifier(), forceApplyCustomization, _getForceApplyMods());
        _logger.LogDebug("[BASE-{appbase}] Hash for data is {newHash}, cached hash is {oldHash}",
            applicationBase, characterData.DataHash.Value, _getCachedDataHash() ?? "NODATA");
    }
}
