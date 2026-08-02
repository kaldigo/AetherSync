using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairOwnedObjectLaneState
{
    Unset,
    Present,
    Cleared,
}

internal readonly record struct PairOwnedObjectStringLaneSnapshot(
    PairOwnedObjectLaneState State,
    string Value);

internal readonly record struct PairOwnedObjectStateSnapshot(
    ObjectKind ObjectKind,
    PairOwnedObjectStringLaneSnapshot Glamourer,
    PairOwnedObjectStringLaneSnapshot CustomizePlus);

internal readonly record struct PairOwnedObjectApplyRequest(
    Guid ApplicationId,
    ObjectKind ObjectKind,
    PairOwnedObjectStateSnapshot StateSnapshot,
    PairApplyObjectChanges VisualChanges,
    bool NeedsGlamourerReapply,
    bool NeedsPenumbraRedraw);

internal readonly record struct PairOwnedObjectUnrenderRevertRequest(
    Guid ApplicationId,
    ObjectKind ObjectKind,
    Guid? CustomizeId,
    bool HasGlamourerData,
    string LastKnownName);

internal readonly record struct PairOwnedObjectCleanupSnapshot(
    ObjectKind ObjectKind,
    Guid? CustomizeId,
    bool HasGlamourerData,
    string LastKnownName)
{
    public bool HasWork
        => CustomizeId.HasValue
            || HasGlamourerData && !string.IsNullOrWhiteSpace(LastKnownName);
}

/// <summary> caches owned object visual state and reapplies it when that object is rendered </summary>
internal sealed class PairOwnedObjectHandler : DisposableMediatorSubscriberBase
{
    private readonly record struct PairOwnedObjectLaneMutation(
        bool ReplaceAll,
        bool HasGlamourerUpdate,
        PairOwnedObjectStringLaneSnapshot Glamourer,
        bool HasCustomizePlusUpdate,
        PairOwnedObjectStringLaneSnapshot CustomizePlus);

    private readonly ObjectKind _objectKind;
    private readonly Func<string> _getLogIdentifier;
    private readonly Func<bool> _isVisible;
    private readonly Func<bool> _isPaused;
    private readonly Func<nint> _getPlayerAddress;
    private readonly Func<nint, Task<nint>> _resolveOwnedObjectAddressAsync;
    private readonly ActorObjectService _actorObjectService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcManager _ipcManager;
    private readonly Func<bool> _canApplyNow;
    private readonly Func<bool> _hasActiveModState;

    private readonly Lock _stateLock = new();
    private readonly Lock _applyLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource _operationCts = new();

    private nint _renderedAddress;
    private ushort _renderedObjectIndex;
    private PairOwnedObjectLaneState _glamourerState;
    private string _glamourerData = string.Empty;
    private PairOwnedObjectLaneState _customizePlusState;
    private string _customizePlusData = string.Empty;
    private string _lastKnownName = string.Empty;
    private Guid? _customizeId;
    private Task? _applyRunnerTask;
    private Task? _bindRunnerTask;
    private Task? _bindingTransitionTask;
    private bool _applyRequested;
    private bool _bindRequested;
    private bool _resolveCurrentAddressRequested;
    private bool _glamourerReapplyRequested;
    private bool _penumbraRedrawRequested;

    private const int OwnedObjectDrawWaitTimeoutMs = 30000;
    private const int OwnedObjectFullyLoadedTimeoutMs = 30000;
    private static readonly TimeSpan OwnedObjectApplyPollInterval = TimeSpan.FromMilliseconds(100);

    public PairOwnedObjectHandler(
        ILogger logger,
        LightlessMediator mediator,
        ObjectKind objectKind,
        Func<string> getLogIdentifier,
        ActorObjectService actorObjectService,
        DalamudUtilService dalamudUtil,
        IpcManager ipcManager,
        Func<bool> isVisible,
        Func<bool> isPaused,
        Func<nint> getPlayerAddress,
        Func<nint, Task<nint>> resolveOwnedObjectAddressAsync,
        Func<bool> canApplyNow,
        Func<bool> hasActiveModState)
        : base(logger, mediator)
    {
        _objectKind = objectKind;
        _getLogIdentifier = getLogIdentifier;
        _actorObjectService = actorObjectService;
        _isVisible = isVisible;
        _isPaused = isPaused;
        _getPlayerAddress = getPlayerAddress;
        _resolveOwnedObjectAddressAsync = resolveOwnedObjectAddressAsync;
        _dalamudUtil = dalamudUtil;
        _ipcManager = ipcManager;
        _canApplyNow = canApplyNow;
        _hasActiveModState = hasActiveModState;
    }

    public void RequestReapply()
    {
        var (hasAlterations, needsGlamourerReapply) = GetReapplyState();

        if (!hasAlterations)
        {
            return;
        }

        QueueApply(
            resolveCurrentAddress: true,
            requestGlamourerReapply: needsGlamourerReapply,
            requestPenumbraRedraw: false);
    }

    public void RequestBootstrap()
    {
        var (hasAlterations, needsGlamourerReapply) = GetReapplyState();
        var needsPenumbraRedraw = _hasActiveModState();
        QueueApply(
            resolveCurrentAddress: true,
            requestGlamourerReapply: hasAlterations && needsGlamourerReapply,
            requestPenumbraRedraw: needsPenumbraRedraw);
    }

    public void RequestBindCurrentAddress()
        => QueueBindCurrentAddress();

    public void RequestApplyIfRendered(bool requestGlamourerReapply)
        => QueueApply(
            resolveCurrentAddress: false,
            requestGlamourerReapply: requestGlamourerReapply,
            requestPenumbraRedraw: false);

    public async Task RedrawIfRenderedAsync(Guid applicationId, CancellationToken token)
    {
        if (!CanApply() || GetRenderedAddressOrZero() == nint.Zero)
        {
            return;
        }

        var ready = await WaitUntilValidDrawObjectAsync(applicationId, token).ConfigureAwait(false);
        if (!ready)
        {
            return;
        }

        var (hasObjectIndex, objectIndex) = await TryGetRenderedObjectIndexAsync().ConfigureAwait(false);
        if (hasObjectIndex)
        {
            await RequestOwnedPenumbraRedrawAsync(applicationId, objectIndex, token).ConfigureAwait(false);
        }
    }

    public void Reset()
    {
        RestartOperations();
        SetRenderedBinding(nint.Zero, 0);
    }

    public async Task StopOperationsAsync(CancellationToken token)
    {
        var pending = RestartOperations();
        if (pending.Count > 0)
        {
            await Task.WhenAll(pending).WaitAsync(token).ConfigureAwait(false);
        }
    }

    public void ClearRetainedState()
    {
        Reset();
        _disposeCts.Cancel();
        _operationCts.Cancel();
        lock (_stateLock)
        {
            _glamourerState = PairOwnedObjectLaneState.Unset;
            _glamourerData = string.Empty;
            _customizePlusState = PairOwnedObjectLaneState.Unset;
            _customizePlusData = string.Empty;
            _lastKnownName = string.Empty;
            _customizeId = null;
        }
    }

    public void AppendCleanupKinds(HashSet<ObjectKind> kinds)
    {
        lock (_stateLock)
        {
            if (HasAlterationsUnsafe() || _customizeId.HasValue)
            {
                kinds.Add(_objectKind);
            }
        }
    }

    public bool TryAppendCustomizeId(List<Guid> customizeIds)
    {
        lock (_stateLock)
        {
            if (!_customizeId.HasValue)
            {
                return false;
            }

            customizeIds.Add(_customizeId.Value);
            return true;
        }
    }

    public PairOwnedObjectCleanupSnapshot CaptureCleanupSnapshot()
    {
        lock (_stateLock)
        {
            return new PairOwnedObjectCleanupSnapshot(
                _objectKind,
                _customizeId,
                _glamourerState == PairOwnedObjectLaneState.Present,
                _lastKnownName);
        }
    }

    internal async Task<(bool Success, ushort ObjectIndex)> TryGetRenderedObjectIndexAsync()
    {
        lock (_stateLock)
        {
            if (_renderedAddress != nint.Zero && _renderedObjectIndex != 0)
            {
                return (true, _renderedObjectIndex);
            }
        }

        return await TryRefreshRenderedObjectIndexAsync().ConfigureAwait(false);
    }

    public bool MatchesRenderedAddress(nint address)
        => address != nint.Zero && GetRenderedAddressOrZero() == address;

    public async Task RevertCustomizationAsync(Guid applicationId, CancellationToken token)
    {
        Guid? customizeId;
        var hasGlamourerState = false;
        var lastKnownName = string.Empty;
        lock (_stateLock)
        {
            customizeId = _customizeId;
            hasGlamourerState = _glamourerState == PairOwnedObjectLaneState.Present;
            lastKnownName = _lastKnownName;
        }

        if (customizeId.HasValue)
        {
            await PairVisualApplyHelper
                .ApplyCustomizeOrRevertAsync(_ipcManager, nint.Zero, null, customizeId, token)
                .ConfigureAwait(false);

            lock (_stateLock)
            {
                if (_customizeId == customizeId)
                {
                    _customizeId = null;
                }
            }
        }

        var renderedAddress = await ResolveCurrentOwnedAddressForRevertAsync().ConfigureAwait(false);
        var (hasObjectIndex, objectIndex) = await TryGetRenderedObjectIndexAsync().ConfigureAwait(false);
        if (renderedAddress == nint.Zero || !hasObjectIndex)
        {
            if (hasGlamourerState && !string.IsNullOrWhiteSpace(lastKnownName))
            {
                token.ThrowIfCancellationRequested();
                await _ipcManager.Glamourer.RevertByNameAsync(Logger, lastKnownName, applicationId, token).ConfigureAwait(false);
            }

            return;
        }

        if (hasGlamourerState)
        {
            token.ThrowIfCancellationRequested();
            await PairVisualApplyHelper
                .ApplyOwnedGlamourerOrRevertAsync(Logger, _ipcManager, objectIndex, null, applicationId, token)
                .ConfigureAwait(false);
        }

    }

    public PairApplyObjectChanges LoadFull(CharacterData data)
    {
        lock (_stateLock)
        {
            return ApplyMutationUnsafe(CreateFullMutation(data));
        }
    }

    public PairApplyObjectChanges ApplyDelta(PairInboundDeltaState deltaState)
    {
        lock (_stateLock)
        {
            var mutation = CreateDeltaMutation(deltaState);
            if (!mutation.HasGlamourerUpdate
                && !mutation.HasCustomizePlusUpdate)
            {
                return PairApplyObjectChanges.None;
            }

            return ApplyMutationUnsafe(mutation);
        }
    }

    public PairApplyObjectChanges ApplyInboundUpdate(PairInboundUpdate inboundUpdate)
    {
        if (inboundUpdate.CharacterData is not null)
        {
            return LoadFull(inboundUpdate.CharacterData);
        }

        if (inboundUpdate.DeltaState is { IsEmpty: false } deltaState)
        {
            return ApplyDelta(deltaState);
        }

        return PairApplyObjectChanges.None;
    }

    public void HandleSlotChanged(
        nint previousAddress,
        ushort previousObjectIndex,
        nint currentAddress,
        ushort currentObjectIndex)
    {
        PairOwnedObjectUnrenderRevertRequest? revertRequest = null;
        if (previousAddress != nint.Zero
            && TryCreateUnrenderRevertRequest(previousAddress, previousObjectIndex, out var request))
        {
            revertRequest = request;
        }

        var pending = RestartOperations();
        SetRenderedBinding(currentAddress, currentObjectIndex);
        var transition = RunBindingTransitionAsync(
            pending,
            revertRequest,
            currentAddress,
            _disposeCts.Token);
        lock (_applyLock)
        {
            _bindingTransitionTask = transition;
        }

        _ = transition;
    }

    private void QueueApply(bool resolveCurrentAddress, bool requestGlamourerReapply, bool requestPenumbraRedraw)
    {
        Task? runnerTask = null;
        lock (_applyLock)
        {
            _applyRequested = true;
            _resolveCurrentAddressRequested |= resolveCurrentAddress;
            _glamourerReapplyRequested |= requestGlamourerReapply;
            _penumbraRedrawRequested |= requestPenumbraRedraw;
            if (_applyRunnerTask is null || _applyRunnerTask.IsCompleted)
            {
                runnerTask = RunApplyLoopAsync();
                _applyRunnerTask = runnerTask;
            }
        }

        if (runnerTask is not null)
        {
            _ = runnerTask;
        }
    }

    private void QueueBindCurrentAddress()
    {
        Task? runnerTask = null;
        lock (_applyLock)
        {
            _bindRequested = true;
            if (_bindRunnerTask is null || _bindRunnerTask.IsCompleted)
            {
                runnerTask = RunBindLoopAsync();
                _bindRunnerTask = runnerTask;
            }
        }

        if (runnerTask is not null)
        {
            _ = runnerTask;
        }
    }

    private async Task RunApplyLoopAsync()
    {
        while (true)
        {
            bool resolveCurrentAddress;
            bool requestGlamourerReapply;
            bool requestPenumbraRedraw;
            CancellationToken token;
            lock (_applyLock)
            {
                if (!_applyRequested)
                {
                    _applyRunnerTask = null;
                    return;
                }

                resolveCurrentAddress = _resolveCurrentAddressRequested;
                requestGlamourerReapply = _glamourerReapplyRequested;
                requestPenumbraRedraw = _penumbraRedrawRequested;
                token = _operationCts.Token;
                _applyRequested = false;
                _resolveCurrentAddressRequested = false;
                _glamourerReapplyRequested = false;
                _penumbraRedrawRequested = false;
            }

            await ApplyCurrentStateAsync(resolveCurrentAddress, requestGlamourerReapply, requestPenumbraRedraw, token).ConfigureAwait(false);
        }
    }

    private async Task RunBindLoopAsync()
    {
        while (true)
        {
            CancellationToken token;
            lock (_applyLock)
            {
                if (!_bindRequested)
                {
                    _bindRunnerTask = null;
                    return;
                }

                _bindRequested = false;
                token = _operationCts.Token;
            }

            await BindCurrentAddressAsync(token).ConfigureAwait(false);
        }
    }

    private async Task BindCurrentAddressAsync(CancellationToken token)
    {
        if (!_isVisible() || _isPaused())
        {
            return;
        }

        var playerAddress = _getPlayerAddress();
        if (playerAddress == nint.Zero)
        {
            return;
        }

        try
        {
            var resolvedAddress = await ResolveCurrentOwnedAddressAsync(playerAddress, resolveCurrentAddress: true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (resolvedAddress != nint.Zero)
            {
                QueueRefreshForCurrentBinding();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex,
                "Owned object bind failed for {objectKind} on {handler}",
                _objectKind,
                _getLogIdentifier());
        }
    }

    private async Task ApplyCurrentStateAsync(
        bool resolveCurrentAddress,
        bool requestGlamourerReapply,
        bool requestPenumbraRedraw,
        CancellationToken token)
    {
        var playerAddress = _getPlayerAddress();
        if (!CanApply() || playerAddress == nint.Zero)
        {
            return;
        }

        try
        {
            var renderedAddress = await ResolveCurrentOwnedAddressAsync(playerAddress, resolveCurrentAddress).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (renderedAddress == nint.Zero)
            {
                return;
            }

            if (!TryCreateApplyRequest(requestGlamourerReapply, requestPenumbraRedraw, out var request))
            {
                return;
            }

            await ExecuteApplyRequestAsync(request, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex,
                "Owned object apply failed for {objectKind} on {handler}",
                _objectKind,
                _getLogIdentifier());
        }
    }

    private async Task<nint> ResolveCurrentOwnedAddressAsync(nint playerAddress, bool resolveCurrentAddress)
    {
        if (!resolveCurrentAddress)
        {
            return GetRenderedAddressOrZero();
        }

        var resolvedAddress = await _resolveOwnedObjectAddressAsync(playerAddress).ConfigureAwait(false);
        var objectIndex = await ResolveRenderedObjectIndexAsync(resolvedAddress).ConfigureAwait(false);
        SetRenderedBinding(resolvedAddress, objectIndex);
        return resolvedAddress;
    }

    private void QueueRefreshForCurrentBinding()
    {
        var (hasAlterations, needsGlamourerReapply) = GetReapplyState();
        var needsPenumbraRedraw = _hasActiveModState();
        if (!hasAlterations && !needsPenumbraRedraw)
        {
            return;
        }

        QueueApply(
            resolveCurrentAddress: false,
            requestGlamourerReapply: needsGlamourerReapply,
            requestPenumbraRedraw: needsPenumbraRedraw);
    }

    private async Task<nint> ResolveCurrentOwnedAddressForRevertAsync()
    {
        var renderedAddress = GetRenderedAddressOrZero();
        if (renderedAddress != nint.Zero)
        {
            return renderedAddress;
        }

        var playerAddress = _getPlayerAddress();
        if (playerAddress == nint.Zero)
        {
            return nint.Zero;
        }

        var resolvedAddress = await _resolveOwnedObjectAddressAsync(playerAddress).ConfigureAwait(false);
        var objectIndex = await ResolveRenderedObjectIndexAsync(resolvedAddress).ConfigureAwait(false);
        SetRenderedBinding(resolvedAddress, objectIndex);
        return resolvedAddress;
    }

    private async Task<ushort> ResolveRenderedObjectIndexAsync(nint address)
    {
        var (success, runtimeState) = await _actorObjectService.TryGetObjectRuntimeStateAsync(address).ConfigureAwait(false);
        return success ? runtimeState.ObjectIndex : (ushort)0;
    }

    private bool TryCreateApplyRequest(bool requestGlamourerReapply, bool requestPenumbraRedraw, out PairOwnedObjectApplyRequest request)
    {
        lock (_stateLock)
        {
            if (_renderedAddress == nint.Zero)
            {
                request = default;
                return false;
            }

            if (!requestGlamourerReapply && !requestPenumbraRedraw && !HasAlterationsUnsafe())
            {
                request = default;
                return false;
            }

            var stateSnapshot = CreateStateSnapshotUnsafe();
            var visualChanges = BuildVisualChanges(stateSnapshot);
            if (visualChanges == PairApplyObjectChanges.None && !requestGlamourerReapply && !requestPenumbraRedraw)
            {
                request = default;
                return false;
            }

            request = new PairOwnedObjectApplyRequest(
                Guid.NewGuid(),
                _objectKind,
                stateSnapshot,
                visualChanges,
                requestGlamourerReapply,
                requestPenumbraRedraw);
            return true;
        }
    }

    private async Task<(bool Success, ushort ObjectIndex)> TryRefreshRenderedObjectIndexAsync()
    {
        var renderedAddress = GetRenderedAddressOrZero();
        var (success, runtimeState) = await _actorObjectService.TryGetObjectRuntimeStateAsync(renderedAddress).ConfigureAwait(false);
        if (success
            && runtimeState.ObjectIndex != 0)
        {
            SetRenderedBinding(runtimeState.Address, runtimeState.ObjectIndex);
            return (true, runtimeState.ObjectIndex);
        }

        return (false, 0);
    }

    private async Task RunBindingTransitionAsync(
        IReadOnlyCollection<Task> pending,
        PairOwnedObjectUnrenderRevertRequest? revertRequest,
        nint currentAddress,
        CancellationToken token)
    {
        try
        {
            if (pending.Count > 0)
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (revertRequest is { } request)
            {
                await RunUnrenderRevertAsync(request, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }

            if (MatchesRenderedAddress(currentAddress) && CanApply())
            {
                QueueRefreshForCurrentBinding();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private void SetRenderedBinding(nint address, ushort objectIndex)
        => SetRenderedBinding(address, objectIndex, refreshKnownBindingName: true);

    private void RefreshRenderedBinding(nint address, ushort objectIndex)
        => SetRenderedBinding(address, objectIndex, refreshKnownBindingName: false);

    private void SetRenderedBinding(nint address, ushort objectIndex, bool refreshKnownBindingName)
    {
        lock (_stateLock)
        {
            var normalizedObjectIndex = address != nint.Zero ? objectIndex : (ushort)0;
            var bindingChanged = _renderedAddress != address || _renderedObjectIndex != normalizedObjectIndex;
            if (!bindingChanged
                && (address == nint.Zero || (!refreshKnownBindingName && !string.IsNullOrWhiteSpace(_lastKnownName))))
            {
                return;
            }

            _renderedAddress = address;
            _renderedObjectIndex = normalizedObjectIndex;
            if (address != nint.Zero
                && _actorObjectService.TryGetTrackedDescriptor(address, out var descriptor)
                && !string.IsNullOrWhiteSpace(descriptor.Name))
            {
                _lastKnownName = descriptor.Name;
            }
        }
    }

    private async Task ExecuteApplyRequestAsync(PairOwnedObjectApplyRequest request, CancellationToken token)
    {
        if (!CanApply() || _getPlayerAddress() == nint.Zero)
        {
            return;
        }

        if (GetRenderedAddressOrZero() == nint.Zero)
        {
            Logger.LogTrace(
                "[{applicationId}] Skipping owned apply for {objectKind} on {handler}: no rendered binding",
                request.ApplicationId,
                _objectKind,
                _getLogIdentifier());
            return;
        }

        var ready = await WaitUntilValidDrawObjectAsync(request.ApplicationId, token).ConfigureAwait(false);
        if (!ready)
        {
            return;
        }

        try
        {
            if (request.VisualChanges != PairApplyObjectChanges.None)
            {
                await ApplyVisualStateAsync(request.ApplicationId, request.StateSnapshot, request.VisualChanges, token).ConfigureAwait(false);
            }

            if (request.NeedsGlamourerReapply)
            {
                var (hasObjectIndex, objectIndex) = await TryGetRenderedObjectIndexAsync().ConfigureAwait(false);
                if (hasObjectIndex)
                {
                    await RequestOwnedGlamourerReapplyAsync(request.ApplicationId, objectIndex, token).ConfigureAwait(false);
                }
            }

            if (request.NeedsPenumbraRedraw)
            {
                var (hasObjectIndex, redrawObjectIndex) = await TryGetRenderedObjectIndexAsync().ConfigureAwait(false);
                if (hasObjectIndex)
                {
                    await RequestOwnedPenumbraRedrawAsync(request.ApplicationId, redrawObjectIndex, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex,
                "[{applicationId}] Owned apply failed for {objectKind} on {handler}",
                request.ApplicationId,
                _objectKind,
                _getLogIdentifier());
        }
    }

    private async Task RunUnrenderRevertAsync(PairOwnedObjectUnrenderRevertRequest request, CancellationToken token)
    {
        try
        {
            if (request.CustomizeId.HasValue)
            {
                await PairVisualApplyHelper
                    .ApplyCustomizeOrRevertAsync(_ipcManager, nint.Zero, null, request.CustomizeId, token)
                    .ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                lock (_stateLock)
                {
                    if (_customizeId == request.CustomizeId)
                    {
                        _customizeId = null;
                    }
                }
            }

            if (request.HasGlamourerData && !string.IsNullOrWhiteSpace(request.LastKnownName))
            {
                await _ipcManager.Glamourer
                    .RevertByNameAsync(Logger, request.LastKnownName, request.ApplicationId, token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex,
                "[{applicationId}] Owned unrender revert failed for {objectKind} on {handler}",
                request.ApplicationId,
                request.ObjectKind,
                _getLogIdentifier());
        }
    }

    private async Task<bool> WaitUntilValidDrawObjectAsync(Guid applicationId, CancellationToken token)
    {
        var timeoutAt = Environment.TickCount64 + OwnedObjectDrawWaitTimeoutMs + OwnedObjectFullyLoadedTimeoutMs;
        var lastDrawCondition = NativeObjectDrawCondition.ObjectZero;
        while (!token.IsCancellationRequested)
        {
            if (_dalamudUtil.ShouldBlockPairApplyDuringLoadScreen)
            {
                timeoutAt = Environment.TickCount64 + OwnedObjectDrawWaitTimeoutMs + OwnedObjectFullyLoadedTimeoutMs;
                await Task.Delay(OwnedObjectApplyPollInterval, token).ConfigureAwait(false);
                continue;
            }

            if (!CanApply() || _getPlayerAddress() == nint.Zero)
            {
                return false;
            }

            var currentAddress = GetRenderedAddressOrZero();
            if (currentAddress == nint.Zero)
            {
                return false;
            }

            var (success, runtimeState) = await _actorObjectService.TryGetObjectRuntimeStateAsync(currentAddress).ConfigureAwait(false);
            if (success)
            {
                RefreshRenderedBinding(runtimeState.Address, runtimeState.ObjectIndex);
                lastDrawCondition = runtimeState.DrawCondition;

                if (runtimeState.IsReady)
                {
                    return true;
                }
            }

            if (Environment.TickCount64 >= timeoutAt)
            {
                Logger.LogDebug(
                    "[{applicationId}] Owned object apply timed out waiting for ready state on {handler} drawCondition={drawCondition}",
                    applicationId,
                    _getLogIdentifier(),
                    lastDrawCondition);
                return false;
            }

            await Task.Delay(OwnedObjectApplyPollInterval, token).ConfigureAwait(false);
        }

        return false;
    }

    private async Task ApplyVisualStateAsync(
        Guid applicationId,
        PairOwnedObjectStateSnapshot state,
        PairApplyObjectChanges visualChanges,
        CancellationToken token)
    {
        var renderedAddress = GetRenderedAddressOrZero();
        if (visualChanges.Has(PlayerChanges.Glamourer))
        {
            token.ThrowIfCancellationRequested();
            var (hasObjectIndex, objectIndex) = await TryGetRenderedObjectIndexAsync().ConfigureAwait(false);
            if (!hasObjectIndex)
            {
                Logger.LogDebug(
                    "[{applicationId}] Owned object glamourer apply skipped for {objectKind} on {handler}: object index unavailable",
                    applicationId,
                    _objectKind,
                    _getLogIdentifier());
                return;
            }

            var glamourerData = state.Glamourer.State == PairOwnedObjectLaneState.Present
                ? state.Glamourer.Value
                : null;
            await PairVisualApplyHelper
                .ApplyOwnedGlamourerOrRevertAsync(Logger, _ipcManager, objectIndex, glamourerData, applicationId, token)
                .ConfigureAwait(false);
        }

        if (visualChanges.Has(PlayerChanges.Customize))
        {
            token.ThrowIfCancellationRequested();
            var customizeData = state.CustomizePlus.State == PairOwnedObjectLaneState.Present
                ? state.CustomizePlus.Value
                : null;
            await ApplyCustomizeOrRevertAsync(renderedAddress, customizeData, token).ConfigureAwait(false);
        }
    }

    private Task RequestOwnedGlamourerReapplyAsync(Guid applicationId, ushort objectIndex, CancellationToken token)
        => _ipcManager.Glamourer.ReapplyByObjectIndexAsync(Logger, objectIndex, applicationId, token);

    private Task RequestOwnedPenumbraRedrawAsync(Guid applicationId, ushort objectIndex, CancellationToken token)
        => _dalamudUtil.RunOnFrameworkThread(() =>
        {
            Logger.LogDebug(
                "[{applicationId}] Calling on IPC: PenumbraRedrawDirectOwnedBind {objectKind} for {handler}",
                applicationId,
                _objectKind,
                _getLogIdentifier());
            _ipcManager.Penumbra.RequestImmediateRedraw(objectIndex, RedrawType.Redraw);
        }, token);

    private async Task ApplyCustomizeOrRevertAsync(nint address, string? customizeData, CancellationToken token)
    {
        Guid? customizeId;
        lock (_stateLock)
        {
            customizeId = _customizeId;
        }

        var nextCustomizeId = await PairVisualApplyHelper
            .ApplyCustomizeOrRevertAsync(_ipcManager, address, customizeData, customizeId, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        lock (_stateLock)
        {
            _customizeId = nextCustomizeId;
        }
    }

    private nint GetRenderedAddressOrZero()
    {
        lock (_stateLock)
        {
            return _renderedAddress;
        }
    }

    private bool CanApply()
        => _isVisible() && !_isPaused() && _canApplyNow();

    private List<Task> RestartOperations()
    {
        CancellationTokenSource previous;
        List<Task> pending = [];
        lock (_applyLock)
        {
            previous = _operationCts;
            _operationCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _applyRequested = false;
            _bindRequested = false;
            _resolveCurrentAddressRequested = false;
            _glamourerReapplyRequested = false;
            _penumbraRedrawRequested = false;
            if (_applyRunnerTask is { IsCompleted: false })
            {
                pending.Add(_applyRunnerTask);
            }

            if (_bindRunnerTask is { IsCompleted: false })
            {
                pending.Add(_bindRunnerTask);
            }

            if (_bindingTransitionTask is { IsCompleted: false })
            {
                pending.Add(_bindingTransitionTask);
            }
        }

        previous.CancelDispose();
        return pending;
    }

    private PairOwnedObjectLaneMutation CreateFullMutation(CharacterData data)
    {
        return new PairOwnedObjectLaneMutation(
            ReplaceAll: true,
            HasGlamourerUpdate: true,
            Glamourer: CreateStringLaneFromFull(data.GlamourerData.TryGetValue(_objectKind, out var glamourerData), glamourerData),
            HasCustomizePlusUpdate: true,
            CustomizePlus: CreateStringLaneFromFull(data.CustomizePlusData.TryGetValue(_objectKind, out var customizePlusData), customizePlusData));
    }

    private PairOwnedObjectLaneMutation CreateDeltaMutation(PairInboundDeltaState deltaState)
    {
        var hasGlamourerUpdate = deltaState.TryGetObjectValue(PairChangeType.Glamourer, _objectKind, out var glamourerData);
        var hasCustomizePlusUpdate = deltaState.TryGetObjectValue(PairChangeType.CustomizePlus, _objectKind, out var customizePlusData);

        return new PairOwnedObjectLaneMutation(
            ReplaceAll: false,
            HasGlamourerUpdate: hasGlamourerUpdate,
            Glamourer: CreateStringLaneSnapshot(glamourerData),
            HasCustomizePlusUpdate: hasCustomizePlusUpdate,
            CustomizePlus: CreateStringLaneSnapshot(customizePlusData));
    }

    private PairApplyObjectChanges ApplyMutationUnsafe(PairOwnedObjectLaneMutation mutation)
    {
        var changedVisuals = PairApplyObjectChanges.None;
        if (mutation.ReplaceAll || mutation.HasGlamourerUpdate)
        {
            if (ApplyStringLaneUnsafe(
                mutation.Glamourer,
                ref _glamourerState,
                ref _glamourerData))
            {
                changedVisuals |= PairApplyObjectChanges.Glamourer;
            }
        }

        if (mutation.ReplaceAll || mutation.HasCustomizePlusUpdate)
        {
            if (ApplyStringLaneUnsafe(
                mutation.CustomizePlus,
                ref _customizePlusState,
                ref _customizePlusData))
            {
                changedVisuals |= PairApplyObjectChanges.Customize;
            }
        }

        return changedVisuals;
    }

    private bool HasAlterationsUnsafe()
        => HasVisualStateUnsafe();

    private bool HasVisualStateUnsafe()
        => _glamourerState != PairOwnedObjectLaneState.Unset
            || _customizePlusState != PairOwnedObjectLaneState.Unset;

    private bool HasGlamourerDataUnsafe()
        => _glamourerState == PairOwnedObjectLaneState.Present;

    private (bool HasAlterations, bool NeedsGlamourerReapply) GetReapplyState()
    {
        lock (_stateLock)
        {
            return (HasAlterationsUnsafe(), HasGlamourerDataUnsafe());
        }
    }

    private bool TryCreateUnrenderRevertRequest(nint address, ushort objectIndex, out PairOwnedObjectUnrenderRevertRequest request)
    {
        lock (_stateLock)
        {
            if (_renderedAddress != address || (objectIndex != 0 && _renderedObjectIndex != objectIndex))
            {
                request = default;
                return false;
            }

            request = new PairOwnedObjectUnrenderRevertRequest(
                Guid.NewGuid(),
                _objectKind,
                _customizeId,
                HasGlamourerDataUnsafe(),
                _lastKnownName);
            _renderedAddress = nint.Zero;
            _renderedObjectIndex = 0;
            return true;
        }
    }

    private PairOwnedObjectStateSnapshot CreateStateSnapshotUnsafe()
    {
        return new PairOwnedObjectStateSnapshot(
            _objectKind,
            new PairOwnedObjectStringLaneSnapshot(_glamourerState, _glamourerData),
            new PairOwnedObjectStringLaneSnapshot(_customizePlusState, _customizePlusData));
    }

    private static PairApplyObjectChanges BuildVisualChanges(PairOwnedObjectStateSnapshot state)
    {
        var visualChanges = PairApplyObjectChanges.None;
        if (state.Glamourer.State != PairOwnedObjectLaneState.Unset)
        {
            visualChanges |= PairApplyObjectChanges.Glamourer;
        }

        if (state.CustomizePlus.State != PairOwnedObjectLaneState.Unset)
        {
            visualChanges |= PairApplyObjectChanges.Customize;
        }

        return visualChanges;
    }

    private static PairOwnedObjectStringLaneSnapshot CreateStringLaneFromFull(bool hasValue, string? value)
    {
        return hasValue
            ? CreateStringLaneSnapshot(value)
            : new PairOwnedObjectStringLaneSnapshot(PairOwnedObjectLaneState.Cleared, string.Empty);
    }

    private static PairOwnedObjectStringLaneSnapshot CreateStringLaneSnapshot(string? value)
    {
        return string.IsNullOrEmpty(value)
            ? new PairOwnedObjectStringLaneSnapshot(PairOwnedObjectLaneState.Cleared, string.Empty)
            : new PairOwnedObjectStringLaneSnapshot(PairOwnedObjectLaneState.Present, value);
    }

    private static bool ApplyStringLaneUnsafe(
        PairOwnedObjectStringLaneSnapshot update,
        ref PairOwnedObjectLaneState currentState,
        ref string currentValue)
    {
        var nextValue = update.State == PairOwnedObjectLaneState.Present
            ? update.Value
            : string.Empty;
        var changed = currentState != update.State || !string.Equals(currentValue, nextValue, StringComparison.Ordinal);
        currentState = update.State;
        currentValue = nextValue;
        return changed;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposeCts.Cancel();
            _operationCts.CancelDispose();
            _disposeCts.Dispose();
        }

        base.Dispose(disposing);
    }
}
