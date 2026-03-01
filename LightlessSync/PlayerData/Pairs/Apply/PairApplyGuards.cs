using LightlessSync.API.Data;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply guard decision coordinator backed by runtime callbacks </summary>
internal sealed class PairApplyGuards : IPairApplyGuards
{
    private readonly ILogger _logger;
    private readonly LightlessMediator _mediator;
    private readonly Func<string?> _playerName;
    private readonly Func<string> _logIdentifier;
    private readonly Func<bool> _isInCombat;
    private readonly Func<bool> _isPerforming;
    private readonly Func<bool> _isInCutscene;
    private readonly Func<bool> _isInGpose;
    private readonly Func<bool> _isPenumbraAvailable;
    private readonly Func<bool> _isGlamourerAvailable;
    private readonly Action<Guid, CharacterData, bool> _setDowntimeData;
    private readonly Action<bool> _setUploading;
    private readonly Action<string, string> _recordFailure;
    private readonly Func<bool> _isCharaHandlerNull;
    private readonly Func<bool> _isPlayerPointerZero;
    private readonly Action<Guid, string> _logApplyCheckState;
    private readonly Action<Guid, CharacterData, bool, string, string> _captureDeferredApplyState;

    public PairApplyGuards(
        ILogger logger,
        LightlessMediator mediator,
        Func<string?> playerName,
        Func<string> logIdentifier,
        Func<bool> isInCombat,
        Func<bool> isPerforming,
        Func<bool> isInCutscene,
        Func<bool> isInGpose,
        Func<bool> isPenumbraAvailable,
        Func<bool> isGlamourerAvailable,
        Action<Guid, CharacterData, bool> setDowntimeData,
        Action<bool> setUploading,
        Action<string, string> recordFailure,
        Func<bool> isCharaHandlerNull,
        Func<bool> isPlayerPointerZero,
        Action<Guid, string> logApplyCheckState,
        Action<Guid, CharacterData, bool, string, string> captureDeferredApplyState)
    {
        _logger = logger;
        _mediator = mediator;
        _playerName = playerName;
        _logIdentifier = logIdentifier;
        _isInCombat = isInCombat;
        _isPerforming = isPerforming;
        _isInCutscene = isInCutscene;
        _isInGpose = isInGpose;
        _isPenumbraAvailable = isPenumbraAvailable;
        _isGlamourerAvailable = isGlamourerAvailable;
        _setDowntimeData = setDowntimeData;
        _setUploading = setUploading;
        _recordFailure = recordFailure;
        _isCharaHandlerNull = isCharaHandlerNull;
        _isPlayerPointerZero = isPlayerPointerZero;
        _logApplyCheckState = logApplyCheckState;
        _captureDeferredApplyState = captureDeferredApplyState;
    }

    public bool TryDeferForRuntimeState(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user)
    {
        if (_isInCombat() || _isPerforming())
        {
            const string reason = "Cannot apply character data: you are in combat or performing music, deferring application";
            _mediator.Publish(new EventMessage(new Event(_playerName(), user, nameof(PairHandler), EventSeverity.Warning, reason)));
            _logger.LogDebug("[BASE-{appBase}] Received data but player is in combat or performing", applicationBase);
            _setDowntimeData(applicationBase, characterData, forceApplyCustomization);
            _setUploading(false);
            _logApplyCheckState(applicationBase, "CombatOrPerformance");
            return true;
        }

        if (_isInCutscene() || _isInGpose())
        {
            const string reason = "Cannot apply character data: you are in GPose, a Cutscene or Penumbra/Glamourer is not available";
            _mediator.Publish(new EventMessage(new Event(_playerName(), user, nameof(PairHandler), EventSeverity.Warning, reason)));
            _logger.LogInformation(
                "[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning",
                applicationBase,
                _logIdentifier());
            _recordFailure(reason, "CutsceneOrGpose");
            _setUploading(false);
            _logApplyCheckState(applicationBase, "CutsceneOrGpose");
            return true;
        }

        if (_isPenumbraAvailable() && _isGlamourerAvailable())
        {
            return false;
        }

        const string unavailableReason = "Cannot apply character data: you are in GPose, a Cutscene or Penumbra/Glamourer is not available";
        _mediator.Publish(new EventMessage(new Event(_playerName(), user, nameof(PairHandler), EventSeverity.Warning, unavailableReason)));
        _logger.Log(LogLevel.Information,
            "[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning", applicationBase, _logIdentifier());
        _recordFailure(unavailableReason, "PluginUnavailable");
        _setUploading(false);
        _logApplyCheckState(applicationBase, "PluginUnavailable");
        return true;
    }

    public void HandleInvalidHandlerApply(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user)
    {
        _mediator.Publish(new EventMessage(new Event(_playerName(), user, nameof(PairHandler), EventSeverity.Warning,
            "Cannot apply character data: Receiving Player is in an invalid state, deferring application")));
        _logger.LogDebug("[BASE-{appBase}] Received data but player was in invalid state, charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull}",
            applicationBase, _isCharaHandlerNull(), _isPlayerPointerZero());
        _logApplyCheckState(applicationBase, "InvalidState");
        _captureDeferredApplyState(applicationBase, characterData, forceApplyCustomization, "InvalidState", "Invalid state");
    }

    public void HandleNotReadyHandlerApply(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user)
    {
        _ = user;
        _logger.LogDebug("[BASE-{appBase}] Deferring apply for {handler}: tracked actor is present but handler is not ready yet (charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull})",
            applicationBase, _logIdentifier(), _isCharaHandlerNull(), _isPlayerPointerZero());
        _logApplyCheckState(applicationBase, "ActorNotReady");
        _captureDeferredApplyState(applicationBase, characterData, forceApplyCustomization, "ActorNotReady", "Actor not ready");
    }
}
