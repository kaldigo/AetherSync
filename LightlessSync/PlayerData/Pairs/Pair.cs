using Dalamud.Game.Gui.ContextMenu;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.RuntimeCompatibility;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     pair model that owns received state and delegates runtime lifecycle
/// </summary>
public class Pair
{
    private readonly ILogger<Pair>                      _logger;
    private readonly LightlessMediator                  _mediator;
    private readonly PairRuntimeController              _runtime;
    private readonly RuntimeCompatibilityService        _runtimeCompatibility;
    private readonly ServerConfigurationManager         _serverConfigurationManager;
    private readonly string                             _pairUid;
    private readonly Lock                               _receivedStateLock = new();
    private readonly ConcurrentDictionary<string, byte> _forceOriginalTextureHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _forceOriginalModelHashes   = new(StringComparer.OrdinalIgnoreCase);
    private readonly PairLiveState                      _receivedState = new();
    private readonly PairRelationshipState              _relationships;
    private bool _hasReceivedState;
    private long _originalAssetOverrideVersion;
    private CharacterData? _lastReceivedCharacterData;
    private bool _lastReceivedCharacterDataDirty;
    private PairInboundUpdateType _lastReceivedUpdateType = PairInboundUpdateType.Full;
    private PairInboundDeltaHint[] _lastReceivedDeltaHints = Array.Empty<PairInboundDeltaHint>();
    private bool _hasReceivedBaseline;
    private readonly List<PairReceivedUpdate> _pendingBeforeBaseline = new();
    private const int MaxPendingBeforeBaselineUpdates = 32;
    private UserFullPairDto _userPair;

    private const int _lightlessPrefixColor = 708;

    internal Pair(
        ILogger<Pair> logger,
        ILoggerFactory loggerFactory,
        UserFullPairDto userPair,
        PairHandlerFactory cachedPlayerFactory,
        LightlessMediator mediator,
        PairRuntimeDisposalService runtimeDisposalService,
        RuntimeCompatibilityService runtimeCompatibility,
        ServerConfigurationManager serverConfigurationManager)
    {
        _logger                     = logger;
        ArgumentNullException.ThrowIfNull(userPair);
        _pairUid                    = userPair.User.UID;
        _userPair                   = userPair;
        _relationships              = new(userPair.OwnPermissions, userPair.OtherPermissions);
        _mediator                   = mediator;
        _runtimeCompatibility       = runtimeCompatibility;
        _runtime                    = new PairRuntimeController(
            loggerFactory.CreateLogger<PairRuntimeController>(),
            this,
            cachedPlayerFactory,
            runtimeDisposalService);
        _serverConfigurationManager = serverConfigurationManager;
    }

    public bool HasCachedPlayer => _runtime.HasCachedPlayer;
    public IndividualPairStatus IndividualPairStatus => UserPair.IndividualPairStatus;
    public bool IsDirectlyPaired => IndividualPairStatus != IndividualPairStatus.None;
    public bool IsOneSidedPair => IndividualPairStatus == IndividualPairStatus.OneSided;
    public bool HasPersistentConnection => UserPair.Groups.Count != 0 || IndividualPairStatus != IndividualPairStatus.None;
    public bool HasTemporaryConnection => _relationships.HasTemporaryConnection;
    public bool IsTemporaryOnly => HasTemporaryConnection && !HasPersistentConnection;
    public TemporarySyncSource TemporarySources => _relationships.TemporarySources;
    public bool IsOnline => _runtime.IsOnline;
    internal bool CanSync => _runtimeCompatibility.CanSync(_pairUid);
    public ClientCapabilitiesDto? Capabilities => _runtime.Capabilities;
    public bool IsPaired => IndividualPairStatus == IndividualPairStatus.Bidirectional || UserPair.Groups.Count != 0 || HasTemporaryConnection;
    public bool IsPaused => UserPair.OwnPermissions.IsPaused();
    internal bool IsEffectivelyPaused => IsEffectivelyPausedWithOwnPaused(UserPair.OwnPermissions.IsPaused());
    public bool IsVisible => _runtime.GetCachedPlayerValue(static handler => handler.IsVisible, false);
    public CharacterData? LastReceivedCharacterData => GetOrCreateLastReceivedCharacterData();
    public string? PlayerName => _runtime.GetCachedPlayerValue(static handler => handler.PlayerName ?? string.Empty, string.Empty);
    public nint PlayerCharacter => _runtime.GetCachedPlayerValue(static handler => handler.PlayerCharacter, nint.Zero);
    public long LastAppliedDataBytes => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedDataBytes, -1L);
    public long LastAppliedDataTris => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedDataTris, -1L);
    public long LastAppliedApproximateEffectiveTris => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedApproximateEffectiveTris, -1L);
    public long LastAppliedApproximateVRAMBytes => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedApproximateVRAMBytes, -1L);
    public long LastAppliedApproximateEffectiveVRAMBytes => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedApproximateEffectiveVRAMBytes, -1L);
    public IReadOnlyDictionary<string, string>? LastAppliedModPaths => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedModPaths, null);
    public string? LastAppliedManipulationData => _runtime.GetCachedPlayerValue(static handler => handler.LastAppliedManipulationData, null);
    public AnimationValidationSnapshot? LastAnimationValidationSnapshot => _runtime.GetCachedPlayerValue(static handler => handler.LastAnimationValidationSnapshot, null);
    public string Ident => _runtime.Ident;
    public string LastKnownIdent => _runtime.LastKnownIdent;
    public uint PlayerCharacterId => _runtime.GetCachedPlayerValue(static handler => handler.PlayerCharacterId, uint.MaxValue);
    public PairUniqueIdentifier UniqueIdent => new(_pairUid);
    public UserData UserData => _userPair.User;
    public UserFullPairDto UserPair => _userPair;
    internal PairSoundActivityInfo? RecentSoundActivity => _runtime.GetCachedPlayerValue(
        static handler => handler is PairHandler pairHandler ? pairHandler.GetRecentSoundActivity() : null,
        null);

    internal bool HasReceivedState
    {
        get
        {
            lock (_receivedStateLock)
            {
                return _hasReceivedState;
            }
        }
    }
    public long OriginalAssetOverrideVersion => Interlocked.Read(ref _originalAssetOverrideVersion);

    public bool ShouldUseOriginalAsset(string hash, string gamePath)
    {
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(gamePath))
        {
            return false;
        }

        if (AssetPathClassifier.IsTexturePath(gamePath))
        {
            return ShouldUseOriginalTexture(hash);
        }

        if (AssetPathClassifier.IsModelPath(gamePath))
        {
            return ShouldUseOriginalModel(hash);
        }

        return false;
    }

    public bool ShouldUseOriginalTexture(string hash)
        => !string.IsNullOrWhiteSpace(hash) && _forceOriginalTextureHashes.ContainsKey(hash);

    public bool ShouldUseOriginalModel(string hash)
        => !string.IsNullOrWhiteSpace(hash) && _forceOriginalModelHashes.ContainsKey(hash);

    public void SetUseOriginalTextureOverrides(IEnumerable<string> hashes, bool useOriginal)
        => SetUseOriginalOverrides(_forceOriginalTextureHashes, hashes, useOriginal, ref _originalAssetOverrideVersion);

    public void SetUseOriginalModelOverrides(IEnumerable<string> hashes, bool useOriginal)
        => SetUseOriginalOverrides(_forceOriginalModelHashes, hashes, useOriginal, ref _originalAssetOverrideVersion);

    private static void SetUseOriginalOverrides(ConcurrentDictionary<string, byte> store, IEnumerable<string> hashes, bool useOriginal, ref long overrideVersion)
    {
        var changed = false;
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            if (useOriginal)
            {
                changed |= store.TryAdd(hash, 1);
            }
            else
            {
                changed |= store.TryRemove(hash, out _);
            }
        }

        if (changed)
        {
            Interlocked.Increment(ref overrideVersion);
        }
    }

    public void AddContextMenu(IMenuOpenedArgs args)
    {
        var playerObjectId = GetCachedPlayerValue(static handler => handler.PlayerObjectId, 0UL);
        if (playerObjectId == 0
            || (args.Target is not MenuTargetDefault target)
            || target.TargetObjectId != playerObjectId
            || IsPaused)
        {
            return;
        }

        if (!IsPaused)
        {
            UiSharedService.AddContextMenuItem(args, name: "Open Profile", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
            {
                _mediator.Publish(new ProfileOpenStandaloneMessage(this));
                return Task.CompletedTask;
            });

            UiSharedService.AddContextMenuItem(args, name: "Reapply last data", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
            {
                ApplyLastReceivedData(forced: true);
                return Task.CompletedTask;
            });
        }

        UiSharedService.AddContextMenuItem(args, name: "Change Permissions", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
        {
            _mediator.Publish(new OpenPermissionWindow(this));
            return Task.CompletedTask;
        });

        UiSharedService.AddContextMenuItem(args, name: "Cycle Pause State", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
        {
            _mediator.Publish(new CyclePauseMessage(UserData));
            return Task.CompletedTask;
        });
    }

    internal void ApplyReceivedUpdate(PairReceivedUpdate update)
    {
        var shouldDispatch = false;
        PairInboundUpdateType dispatchUpdateType = default;
        PairInboundDeltaHint[] dispatchDeltaHints = Array.Empty<PairInboundDeltaHint>();

        lock (_receivedStateLock)
        {
            if (update.UpdateType != PairInboundUpdateType.Full && !CanApplyDeltaBeforeBaselineUnsafe(update))
            {
                _pendingBeforeBaseline.Add(update);
                if (_pendingBeforeBaseline.Count > MaxPendingBeforeBaselineUpdates)
                {
                    var droppedCount = _pendingBeforeBaseline.Count - MaxPendingBeforeBaselineUpdates;
                    _pendingBeforeBaseline.RemoveRange(0, droppedCount);
                }

                _logger.LogDebug(
                    "Buffering inbound {type} for {uid} until full baseline is received",
                    update.UpdateType,
                    update.User.UID);
                return;
            }

            if (update.UpdateType == PairInboundUpdateType.Full)
            {
                if (update.FullCharacterData is null)
                {
                    _logger.LogDebug("Received full character data for {uid} without payload, skipping", update.User.UID);
                    return;
                }

                ReplaceReceivedCharacterDataUnsafe(update.FullCharacterData);
                if (_pendingBeforeBaseline.Count > 0)
                {
                    var bufferedUpdates = _pendingBeforeBaseline.ToArray();
                    _pendingBeforeBaseline.Clear();
                    foreach (var bufferedUpdate in bufferedUpdates)
                    {
                        ApplyReceivedUpdateCoreUnsafe(bufferedUpdate);
                    }
                }

                _lastReceivedUpdateType = PairInboundUpdateType.Full;
                _lastReceivedDeltaHints = NormalizeDeltaHints(update.DeltaHints);
                dispatchUpdateType = _lastReceivedUpdateType;
                dispatchDeltaHints = _lastReceivedDeltaHints;
                shouldDispatch = true;
            }
            else if (ApplyReceivedUpdateCoreUnsafe(update))
            {
                _lastReceivedUpdateType = update.UpdateType;
                _lastReceivedDeltaHints = NormalizeDeltaHints(update.DeltaHints);
                dispatchUpdateType = _lastReceivedUpdateType;
                dispatchDeltaHints = _lastReceivedDeltaHints;
                shouldDispatch = true;
            }
        }

        if (shouldDispatch)
        {
            ApplyCurrentState(dispatchUpdateType, update.User.UID, dispatchDeltaHints);
        }
    }

    private bool ApplyReceivedUpdateCoreUnsafe(PairReceivedUpdate update)
    {
        switch (update.UpdateType)
        {
            case PairInboundUpdateType.VisualBatch:
                if (update.VisualPayload is null)
                {
                    return false;
                }

                _receivedState.ApplyVisualBatch(update.VisualPayload);
                MarkReceivedCharacterDataDirty();
                return true;
            case PairInboundUpdateType.VisualSingle:
                if (!TryApplyVisualSinglePayload(update))
                {
                    return false;
                }

                MarkReceivedCharacterDataDirty();
                return true;
            case PairInboundUpdateType.Mods:
                if (update.ModPayload is null)
                {
                    return false;
                }

                _receivedState.ApplyModBatch(update.ModPayload);
                if (update.HasManipulationUpdate)
                {
                    _receivedState.TryApplySingleVisual(
                        PairChangeTypeRules.ResolveTargetObjectKind(PairChangeType.Manipulation, ObjectKind.Player),
                        PairChangeType.Manipulation,
                        update.ManipulationData);
                }

                MarkReceivedCharacterDataDirty();
                return true;
            default:
                return false;
        }
    }

    private bool CanApplyDeltaBeforeBaselineUnsafe(PairReceivedUpdate update)
    {
        if (update.UpdateType == PairInboundUpdateType.Full)
        {
            return true;
        }

        if (_hasReceivedBaseline)
        {
            return true;
        }

        // allow small updates to apply without waiting for full data
        if (update.UpdateType == PairInboundUpdateType.VisualSingle && update.VisualPayload?.TryGetSingleEntry(out var entry) == true && entry is not null)
        {
            return entry.Type is PairChangeType.Honorific or PairChangeType.Moodles or PairChangeType.PetNames or PairChangeType.Heels;
        }

        if (update.UpdateType == PairInboundUpdateType.VisualBatch && update.VisualPayload?.Entries is { Count: > 0 } entries)
        {
            return entries.All(e => e.Type is PairChangeType.Honorific or PairChangeType.Moodles or PairChangeType.PetNames or PairChangeType.Heels);
        }

        return false;
    }

    private void ApplyCurrentState(
        PairInboundUpdateType updateType,
        string sourceUid,
        IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        if (!_runtime.TryInvokeCachedPlayer(handler =>
        {
            handler.ApplyCurrentReceivedState(updateType, deltaHints);
        }))
        {
            var scheduledReplay = _runtime.TryScheduleApplyLatestStateWhenRuntimeReady();
            _logger.LogTrace("Received {type} data for {uid} without active pair runtime", updateType, sourceUid);
            if (scheduledReplay)
            {
                _logger.LogTrace("Queued latest state replay after runtime init for {uid}", sourceUid);
            }
        }
    }

    private bool TryApplyVisualSinglePayload(PairReceivedUpdate update)
    {
        var visualPayload = update.VisualPayload;
        if (visualPayload is null)
        {
            _logger.LogDebug("Received visual single data for {uid} without payload, skipping", update.User.UID);
            return false;
        }

        if (visualPayload.TryGetSingleEntry(out var entry))
        {
            if (entry is null)
            {
                _logger.LogDebug("Received visual single data for {uid} without usable payload, skipping", update.User.UID);
                return false;
            }

            if (_receivedState.IsNoOpSingleVisual(entry.Type, entry.Data))
            {
                _logger.LogTrace("Received unchanged visual single {type} for {uid}, skipping apply", entry.Type, update.User.UID);
                return false;
            }

            if (!_receivedState.TryApplySingleVisual(entry.TargetObject, entry.Type, entry.Data))
            {
                _logger.LogDebug("Received visual single data for {uid} without usable payload, skipping", update.User.UID);
                return false;
            }

            return true;
        }

        if (visualPayload.Entries.Count == 0)
        {
            _logger.LogDebug("Received visual single data for {uid} without usable payload, skipping", update.User.UID);
            return false;
        }

        _receivedState.ApplyVisualBatch(visualPayload);
        return true;
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        PairInboundUpdateType updateType;
        PairInboundDeltaHint[] deltaHints;
        lock (_receivedStateLock)
        {
            updateType = _lastReceivedUpdateType;
            deltaHints = _lastReceivedDeltaHints;
        }

        _runtime.TryInvokeCachedPlayer(handler => handler.ApplyCurrentReceivedState(updateType, deltaHints, forced));
    }

    internal void ApplyLastReceivedDataAfterRuntimeTransition(Task transitionTask, bool forced = false)
    {
        if (transitionTask.IsCompletedSuccessfully)
        {
            ApplyLastReceivedData(forced);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await transitionTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to wait for pause transition before replaying received data for {uid}", UserData.UID);
            }

            if (!IsEffectivelyPaused)
            {
                ApplyLastReceivedData(forced);
            }
        });
    }

    internal bool IsEffectivelyPausedWithOwnPaused(bool ownPaused)
        => ownPaused || UserPair.OtherPermissions.IsPaused();

    public bool MatchesKnownIdent(string hashedCid)
        => !string.IsNullOrWhiteSpace(hashedCid)
            && (string.Equals(Ident, hashedCid, StringComparison.OrdinalIgnoreCase)
                || string.Equals(LastKnownIdent, hashedCid, StringComparison.OrdinalIgnoreCase));

    internal Task SetRuntimePaused(bool paused)
    {
        Task? transitionTask = null;
        if (!_runtime.TryInvokeCachedPlayer(handler => transitionTask = handler.SetPaused(paused)))
        {
            return Task.CompletedTask;
        }

        return transitionTask ?? Task.CompletedTask;
    }

    internal void ReplaceReceivedCharacterData(CharacterData data)
    {
        lock (_receivedStateLock)
        {
            ReplaceReceivedCharacterDataUnsafe(data);
        }
    }

    internal void ClearReceivedCharacterData()
    {
        lock (_receivedStateLock)
        {
            _receivedState.Clear();
            _lastReceivedCharacterData = null;
            _lastReceivedCharacterDataDirty = false;
            _lastReceivedUpdateType = PairInboundUpdateType.Full;
            _lastReceivedDeltaHints = Array.Empty<PairInboundDeltaHint>();
            _hasReceivedState = false;
            _hasReceivedBaseline = false;
            _pendingBeforeBaseline.Clear();
        }

        var clearedOverrides = !_forceOriginalTextureHashes.IsEmpty || !_forceOriginalModelHashes.IsEmpty;
        _forceOriginalTextureHashes.Clear();
        _forceOriginalModelHashes.Clear();
        if (clearedOverrides)
        {
            Interlocked.Increment(ref _originalAssetOverrideVersion);
        }
    }

    internal PairInboundDeltaState CreateReceivedDeltaSnapshot(IReadOnlyList<PairInboundDeltaHint> deltaHints)
    {
        lock (_receivedStateLock)
        {
            return _receivedState.CreateDeltaSnapshot(deltaHints);
        }
    }

    private static PairInboundDeltaHint[] NormalizeDeltaHints(IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        if (deltaHints is not { Count: > 0 })
        {
            return Array.Empty<PairInboundDeltaHint>();
        }

        if (deltaHints is PairInboundDeltaHint[] array)
        {
            return array;
        }

        var normalized = new List<PairInboundDeltaHint>(deltaHints.Count);
        var seen = new HashSet<PairInboundDeltaHint>();
        foreach (var hint in deltaHints)
        {
            if (seen.Add(hint))
            {
                normalized.Add(hint);
            }
        }

        return normalized.Count == 0 ? Array.Empty<PairInboundDeltaHint>() : [.. normalized];
    }

    private void MarkReceivedCharacterDataDirty()
    {
        _hasReceivedState = true;
        _lastReceivedCharacterDataDirty = true;
    }

    private CharacterData? GetOrCreateLastReceivedCharacterData()
    {
        lock (_receivedStateLock)
        {
            if (!_lastReceivedCharacterDataDirty)
            {
                return _lastReceivedCharacterData;
            }

            _lastReceivedCharacterData = _receivedState.CreateCharacterDataSnapshot();
            _lastReceivedCharacterDataDirty = false;
            return _lastReceivedCharacterData;
        }
    }

    public string SetOnlineState(OnlineUserIdentDto dto)
        => _runtime.SetOnlineState(dto);

    public void ReleaseCachedPlayer()
        => _runtime.ReleaseCachedPlayer();

    internal async Task ClearRuntimeDataAsync(string reason, CancellationToken cancellationToken)
    {
        ClearReceivedCharacterData();
        try
        {
            await _runtime.ClearCachedPlayerAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ClearReceivedCharacterData();
        }
    }

    public bool EnsureCachedPlayer()
        => _runtime.EnsureCachedPlayer();

    public string? GetNote()
    {
        return _serverConfigurationManager.GetNoteForUid(UserData.UID);
    }

    public string GetPlayerNameHash()
        => _runtime.GetCachedPlayerValue(static handler => handler.PlayerNameHash, string.Empty);

    public bool HasAnyConnection()
    {
        return HasPersistentConnection || HasTemporaryConnection;
    }

    internal PairDisplayRuntimeState GetDisplayRuntimeState(bool includePerformanceMetrics, bool includeSoundActivity)
    {
        if (!_runtime.TryLeaseCachedPlayer(out var lease))
        {
            return PairDisplayRuntimeState.Empty;
        }

        using (lease)
        {
            var handler = lease.Handler;
            var soundActivity = includeSoundActivity && handler is PairHandler pairHandler
                ? pairHandler.GetRecentSoundActivity()
                : null;

            return new PairDisplayRuntimeState(
                handler.IsVisible,
                handler.PlayerName ?? string.Empty,
                includePerformanceMetrics ? handler.LastAppliedDataBytes : -1L,
                includePerformanceMetrics ? handler.LastAppliedDataTris : -1L,
                includePerformanceMetrics ? handler.LastAppliedApproximateEffectiveTris : -1L,
                includePerformanceMetrics ? handler.LastAppliedApproximateVRAMBytes : -1L,
                includePerformanceMetrics ? handler.LastAppliedApproximateEffectiveVRAMBytes : -1L,
                soundActivity);
        }
    }

    internal void UpdatePersistentPair(UserFullPairDto userPair)
    {
        ArgumentNullException.ThrowIfNull(userPair);
        if (!string.Equals(userPair.User.UID, _pairUid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot replace pair {_pairUid} with user {userPair.User.UID}");
        }

        _relationships.SetPersistent(userPair.OwnPermissions, userPair.OtherPermissions);
        _userPair = userPair;
        RefreshEffectivePermissions();
    }

    internal void UpdateUserData(UserData user)
    {
        if (!string.Equals(user.UID, _pairUid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot replace pair {_pairUid} with user {user.UID}");
        }

        _userPair = _userPair with { User = user };
    }

    internal bool AddPersistentGroup(
        string groupId,
        UserPermissions ownPermissions,
        UserPermissions otherPermissions)
    {
        if (UserPair.Groups.Contains(groupId, StringComparer.Ordinal))
        {
            return false;
        }

        UserPair.Groups.Add(groupId);
        _relationships.SetPersistent(ownPermissions, otherPermissions);
        RefreshEffectivePermissions();
        return true;
    }

    internal bool RemovePersistentGroup(string groupId)
    {
        if (!UserPair.Groups.Remove(groupId))
        {
            return false;
        }

        RefreshEffectivePermissions();
        return true;
    }

    internal void SetPersistentPairState(
        IndividualPairStatus status,
        UserPermissions ownPermissions,
        UserPermissions otherPermissions)
    {
        UserPair.IndividualPairStatus = status;
        _relationships.SetPersistent(ownPermissions, otherPermissions);
        RefreshEffectivePermissions();
    }

    internal void SetPersistentIndividualStatus(IndividualPairStatus status)
    {
        UserPair.IndividualPairStatus = status;
        RefreshEffectivePermissions();
    }

    internal void SetPersistentOwnPermissions(UserPermissions permissions)
    {
        _relationships.SetPersistentOwn(permissions);
        RefreshEffectivePermissions();
    }

    internal void SetPersistentOtherPermissions(UserPermissions permissions)
    {
        _relationships.SetPersistentOther(permissions);
        RefreshEffectivePermissions();
    }

    internal bool SetTemporaryState(
        TemporarySyncSource sources,
        UserPermissions ownPermissions,
        UserPermissions otherPermissions)
    {
        if (!_relationships.SetTemporary(sources, ownPermissions, otherPermissions))
        {
            return false;
        }

        RefreshEffectivePermissions();
        return true;
    }

    internal void ClearPersistentConnection()
    {
        _userPair.IndividualPairStatus = IndividualPairStatus.None;
        _userPair.Groups.Clear();
        RefreshEffectivePermissions();
    }

    private void RefreshEffectivePermissions()
    {
        (UserPermissions own, UserPermissions other) = _relationships.GetEffectivePermissions(HasPersistentConnection);
        _userPair.OwnPermissions = own;
        _userPair.OtherPermissions = other;
    }

    public void MarkOffline()
        => _runtime.MarkOffline();

    public void SetNote(string note)
    {
        _serverConfigurationManager.SetNoteForUid(UserData.UID, note);
    }

    internal void RefreshRenderedSkeletonSnapshot()
    {
        _runtime.TryInvokeCachedPlayer(static handler => _ = handler.RefreshRenderedSkeletonSnapshotAsync());
    }

    internal void SetIsUploading()
    {
        _runtime.TryInvokeCachedPlayer(static handler => handler.SetUploading(uploading: true));
    }

    internal void LoadCachedCharacterData(CharacterData data)
    {
        _runtime.TryInvokeCachedPlayer(handler => handler.LoadCachedCharacterData(data));
    }

    internal void ClearRecentSoundActivity()
    {
        _runtime.TryInvokeCachedPlayer(handler =>
        {
            if (handler is PairHandler pairHandler)
            {
                pairHandler.ClearRecentSoundActivity();
            }
        });
    }

    public PairDebugInfo GetDebugInfo()
    {
        return _runtime.GetCachedPlayerValue(
            static handler => new PairDebugInfo(
                true,
                handler.Initialized,
                handler.IsVisible,
                handler.ScheduledForDeletion,
                handler.LastDataReceivedAt,
                handler.LastApplyAttemptAt,
                handler.LastSuccessfulApplyAt,
                handler.LastDownloadCancelReason,
                handler.LastDownloadCancelAt,
                handler.LastFailureReason,
                handler.LastBlockingConditions,
                handler.IsApplying,
                handler.IsDownloading,
                handler.PendingDownloadCount,
                handler.ForbiddenDownloadCount,
                handler.MissingCriticalMods,
                handler.MissingNonCriticalMods,
                handler.MissingForbiddenMods,
                handler.MissingInvalidMods,
                handler.GetApplyMetrics(),
                handler.GetVisibilityDebugInfo(),
                handler.PenumbraCollectionId,
                handler.LastKnownObjectIndex,
                handler.GetDownloadManagerDiagnostics()),
            PairDebugInfo.Empty);
    }

    private void ReplaceReceivedCharacterDataUnsafe(CharacterData data)
    {
        _receivedState.ReplaceWith(data);
        _lastReceivedCharacterData = data.DeepClone();
        _lastReceivedCharacterDataDirty = false;
        _hasReceivedState = true;
        _hasReceivedBaseline = true;
        _pendingBeforeBaseline.Clear();
    }

    private T GetCachedPlayerValue<T>(Func<IPairHandler, T> selector, T fallback)
        => _runtime.GetCachedPlayerValue(selector, fallback);

    internal bool TryLeaseCachedPlayer(out PairRuntimeLease lease)
        => _runtime.TryLeaseCachedPlayer(out lease);

}

internal readonly record struct PairDisplayRuntimeState(
    bool IsVisible,
    string PlayerName,
    long LastAppliedDataBytes,
    long LastAppliedDataTris,
    long LastAppliedApproximateEffectiveTris,
    long LastAppliedApproximateVramBytes,
    long LastAppliedApproximateEffectiveVramBytes,
    PairSoundActivityInfo? RecentSoundActivity)
{
    public static PairDisplayRuntimeState Empty { get; } = new(false, string.Empty, -1L, -1L, -1L, -1L, -1L, null);
}
