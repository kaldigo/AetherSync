using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Factories;

/// <summary>
/// Builds local character data for pair sync and CharaData exports.
/// <see cref="CacheCreationService"/> schedules and publishes pair captures.
/// </summary>
internal sealed class PlayerDataFactory
{
    private static readonly TimeSpan DefaultPerObjectTimeout = TimeSpan.FromSeconds(30);

    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly Func<ObjectKind, ImmutableArray<CharacterFieldIntegration>> _captureIntegrationsFor;
    private readonly IReadOnlyList<CharacterFieldIntegration> _captureSources;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly DrawObjectTrackingService _drawObjectTracking;
    private readonly IpcManager _ipcManager;
    private readonly ILogger<PlayerDataFactory> _logger;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly CharacterSyncAlgebra _syncAlgebra;

    public PlayerDataFactory(ILogger<PlayerDataFactory> logger, DalamudUtilService dalamudUtil, IpcManager ipcManager,
        DrawObjectTrackingService drawObjectTracking, ActorDrawReadinessService actorDrawReadiness,
        PerformanceCollectorService performanceCollector, IntegrationRegistry integrationRegistry,
        CharacterSyncAlgebra syncAlgebra)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _ipcManager = ipcManager;
        _drawObjectTracking = drawObjectTracking;
        _actorDrawReadiness = actorDrawReadiness;
        _performanceCollector = performanceCollector;
        _captureSources = integrationRegistry.CaptureIntegrations;
        _captureIntegrationsFor = integrationRegistry.CaptureIntegrationsFor;
        _syncAlgebra = syncAlgebra;
    }

    internal PlayerDataFactory(ILogger<PlayerDataFactory> logger,
        IReadOnlyList<CharacterFieldIntegration> captureIntegrations, CharacterSyncAlgebra syncAlgebra)
    {
        _logger = logger;
        _dalamudUtil = null!;
        _ipcManager = null!;
        _drawObjectTracking = null!;
        _actorDrawReadiness = null!;
        _performanceCollector = null!;
        _syncAlgebra = syncAlgebra;
        _captureSources = captureIntegrations.ToArray();
        _captureIntegrationsFor = objectKind =>
        [
            .. _captureSources.Where(source => source.Fields.Any(field => field.ObjectKinds.Contains(objectKind)))
        ];
    }

    /// <summary>
    /// Capture method used by the CharaData system (MCDO/MCDF/gpose lobby). See CaptureFullAsync
    /// and CaptureIncrementalAsync below for the methods used by the pair system.
    /// </summary>
    public async Task<LocalFullCaptureResult> CapturePlayerAsync(GameObjectHandler playerRelatedObject,
        CancellationToken token)
    {
        EnsureCriticalCaptureIntegrationsAvailable();

        if (playerRelatedObject.ObjectKind != ObjectKind.Player)
        {
            throw new InvalidOperationException("Registry-backed CharaData export supports only the player target.");
        }

        var environment = new SinglePlayerFullCaptureEnvironment(this, playerRelatedObject);
        var capture = await _performanceCollector.LogPerformance(this, $"CreateCharacterData>{playerRelatedObject.ObjectKind}",
                async () => await CaptureFullDetachedAsync(CharacterSyncAlgebra.Empty,
                        ImmutableDictionary<ObjectKind, LocalModCaptureSidecar>.Empty,
                        ObjectKindSet.From(ObjectKind.Player),
                        environment, token)
                    .ConfigureAwait(false))
            .ConfigureAwait(false);
        await environment.EnsureCurrentAsync(token).ConfigureAwait(false);
        return capture;
    }

    public Task<LocalFullCaptureResult> CaptureFullAsync(CharacterSyncSnapshot baseline,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars, ObjectKindSet requestedObjectKinds,
        ILocalFullCaptureEnvironment environment, CancellationToken cancellationToken, TimeSpan? perObjectTimeout = null)
    {
        EnsureCriticalCaptureIntegrationsAvailable();
        return CaptureFullDetachedAsync(baseline, currentModSidecars, requestedObjectKinds, environment, cancellationToken,
            perObjectTimeout);
    }

    internal async Task<LocalFullCaptureResult> CaptureFullDetachedAsync(CharacterSyncSnapshot baseline,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars, ObjectKindSet requestedObjectKinds,
        ILocalFullCaptureEnvironment environment, CancellationToken cancellationToken, TimeSpan? perObjectTimeout = null)
    {
        var captureTimeout = perObjectTimeout ?? DefaultPerObjectTimeout;
        var snapshot = baseline;
        var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>(currentModSidecars);
        var coveredSources = new HashSet<CharacterFieldIntegration>(ReferenceEqualityComparer.Instance);
        var unavailableSources = new HashSet<CharacterFieldIntegration>(ReferenceEqualityComparer.Instance);

        foreach (var objectKind in requestedObjectKinds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var objectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            objectCts.CancelAfter(captureTimeout);
            var isCapturable = await environment.EnsureReadyAsync(objectKind, objectCts.Token)
                .AsTask()
                .WaitAsync(objectCts.Token)
                .ConfigureAwait(false);
            if (!isCapturable)
            {
                if (objectKind == ObjectKind.Player)
                {
                    throw new InvalidOperationException("The local player became unreadable during full capture.");
                }

                var absentFields = _syncAlgebra.Bindings.Where(field => field.ObjectKinds.Contains(objectKind))
                    .Select(field => new CharacterFieldKey(field.Type, objectKind))
                    .ToArray();
                snapshot = new LocalCaptureResult(_syncAlgebra.CreatePatch(CharacterSyncSnapshot.Empty, absentFields))
                    .ApplyTo(snapshot, sidecars, _syncAlgebra);
                foreach (var source in _captureIntegrationsFor(objectKind))
                {
                    coveredSources.Add(source);
                }

                continue;
            }

            var singletonKind = ObjectKindSet.From(objectKind);
            foreach (var source in _captureIntegrationsFor(objectKind))
            {
                var context = environment.CreateContext(snapshot, sidecars);
                var required = context.Purpose == LocalCapturePurpose.CharacterData
                    ? source.IsRequiredForCharacterDataCapture
                    : source.IsRequiredForFullCapture;
                LocalCaptureResult result;
                try
                {
                    result = await source.CaptureSlot
                        .CaptureFullAsync(singletonKind, context, objectCts.Token)
                        .AsTask()
                        .WaitAsync(objectCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (objectCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (OptionalPluginUnavailableForCaptureException exception) when (!source.IsRequiredForFullCapture
                    && (!required || CharacterIntegrationIpcState.IsMissingOrDisabled(exception.State)))
                {
                    unavailableSources.Add(source);
                    continue;
                }
                catch (Exception exception) when (!required)
                {
                    unavailableSources.Add(source);
                    _logger.LogWarning(exception,
                        "Full capture failed for optional integration {integration}; preserving its last authoritative value",
                        source.DisplayName);
                    continue;
                }

                objectCts.Token.ThrowIfCancellationRequested();
                snapshot = result.ApplyTo(snapshot, sidecars, _syncAlgebra);
                coveredSources.Add(source);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new LocalFullCaptureResult(snapshot, sidecars,
            coveredSources.Where(source => !unavailableSources.Contains(source)));
    }

    public async Task<LocalIncrementalCaptureResult> CaptureIncrementalAsync(CharacterSyncSnapshot baseline,
        IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars, ILocalCaptureEnvironment environment,
        CancellationToken cancellationToken)
    {
        var snapshot = baseline;
        var sidecars = new Dictionary<ObjectKind, LocalModCaptureSidecar>(currentModSidecars);
        var fullCaptureRequiredKinds = ObjectKindSet.Empty;
        var patchedModKinds = ObjectKindSet.Empty;
        var retrySources = new List<CharacterFieldIntegration>();

        foreach (var source in _captureSources)
        {
            var slot = source.CaptureSlot;
            if (!slot.IsActive)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var capture = slot.CaptureActiveAsync(environment.CreateContext(snapshot, sidecars), cancellationToken);
                var result = await capture.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                snapshot = result.ApplyTo(snapshot, sidecars, _syncAlgebra);
                fullCaptureRequiredKinds = fullCaptureRequiredKinds.Union(result.FullCaptureRequiredKinds);
                foreach (var field in result.Patch.Fields)
                {
                    if (field.Type == PairChangeType.ModdedPaths)
                    {
                        patchedModKinds = patchedModKinds.Add(field.ObjectKind);
                    }
                }
            }
            catch (OptionalPluginUnavailableForCaptureException exception)
            {
                _logger.LogDebug(exception, "Preserving local {integration} state while its optional plugin is unavailable",
                    source.DisplayName);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception,
                    "Local capture failed for {integration}; retaining its last value and retrying", source.DisplayName);
                retrySources.Add(source);
            }
        }

        return new LocalIncrementalCaptureResult(snapshot, sidecars, fullCaptureRequiredKinds, patchedModKinds,
            retrySources);
    }

    private void EnsureCriticalCaptureIntegrationsAvailable()
    {
        if (!_ipcManager.Initialized)
        {
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");
        }
    }

    public async Task<bool> EnsureCaptureReadyAsync(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        if (!_ipcManager.Initialized)
        {
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");
        }

        if (!await IsCaptureTargetAvailableAsync(playerRelatedObject).ConfigureAwait(false))
        {
            return false;
        }

        await EnsureCaptureTargetStabilizedAsync(playerRelatedObject, token).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> IsCaptureTargetAvailableAsync(GameObjectHandler playerRelatedObject)
    {
        var pointerIsZero = playerRelatedObject.Address == IntPtr.Zero ||
                            await CheckForNullDrawObject(playerRelatedObject.Address).ConfigureAwait(false);

        if (pointerIsZero)
        {
            _logger.LogTrace("Pointer was zero for {objectKind}; couldn't build character", playerRelatedObject.ObjectKind);
            return false;
        }

        return true;
    }

    private async Task EnsureCaptureTargetStabilizedAsync(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        _logger.LogDebug("Preparing character data capture for {obj}", playerRelatedObject);
        await EnsureObjectPresentAsync(playerRelatedObject, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        await _actorDrawReadiness.WaitUntilNotDrawingAsync(_logger, playerRelatedObject, Guid.NewGuid(),
                ActorDrawReadinessService.ActorDrawWaitOptions.WithGlobalBlockRetry(30000), token)
            .ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (await CheckForNullDrawObject(playerRelatedObject.Address).ConfigureAwait(false))
        {
            throw new InvalidOperationException("DrawObject became null during build (actor despawned)");
        }
    }

    private static class CaptureTargetLayout
    {
        public static int DrawObjectOffset { get; } = (int)Marshal.OffsetOf<GameObject>(nameof(GameObject.DrawObject));
    }

    private async Task<bool> CheckForNullDrawObject(IntPtr playerPointer)
    {
        var basePtr = playerPointer;
        if (basePtr == nint.Zero)
        {
            return true;
        }

        if (_drawObjectTracking.HooksActive &&
            _drawObjectTracking.TryGetDrawObject(basePtr, out var drawObject) &&
            drawObject != nint.Zero)
        {
            return false;
        }

        return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                if (!PtrGuard.LooksLikePtr(basePtr, _dalamudUtil.IsWine))
                {
                    return true;
                }

                var drawObjAddr = basePtr + CaptureTargetLayout.DrawObjectOffset;

                if (!PtrGuard.IsReadable(drawObjAddr, (nuint)IntPtr.Size))
                {
                    return true;
                }

                if (!PtrGuard.TryReadIntPtr(drawObjAddr, _dalamudUtil.IsWine, out var drawObj))
                {
                    return true;
                }

                if (drawObj != 0 && !PtrGuard.LooksLikePtr(drawObj, _dalamudUtil.IsWine))
                {
                    return true;
                }

                return drawObj == 0;
            })
            .ConfigureAwait(false);
    }

    private async Task EnsureObjectPresentAsync(GameObjectHandler handler, CancellationToken ct)
    {
        var remaining = 10000;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();

            var obj = await _dalamudUtil.CreateGameObjectAsync(handler.Address).ConfigureAwait(false);
            if (await _dalamudUtil.IsObjectPresentAsync(obj).ConfigureAwait(false))
            {
                return;
            }

            _logger.LogTrace("Character is null but it shouldn't be, waiting");
            await Task.Delay(50, ct).ConfigureAwait(false);
            remaining -= 50;
        }
    }

    internal sealed class SinglePlayerFullCaptureEnvironment(PlayerDataFactory owner, GameObjectHandler player)
        : ILocalFullCaptureEnvironment
    {
        private readonly IReadOnlyDictionary<ObjectKind, GameObjectHandler> _trackedObjects =
            new Dictionary<ObjectKind, GameObjectHandler> { [ObjectKind.Player] = player };
        private GameObjectHandler.ObjectIdentity _identity;

        public async ValueTask<bool> EnsureReadyAsync(ObjectKind objectKind, CancellationToken cancellationToken)
        {
            if (objectKind != ObjectKind.Player)
            {
                throw new ArgumentOutOfRangeException(nameof(objectKind), objectKind,
                    "The single-player capture environment supports only the player target.");
            }

            if (!await owner.EnsureCaptureReadyAsync(player, cancellationToken).ConfigureAwait(false))
                return false;

            _identity = await owner._dalamudUtil.RunOnFrameworkThread(player.CaptureSnapshotIdentity, cancellationToken)
                .ConfigureAwait(false);
            return _identity.IsPresent;
        }

        public Task EnsureCurrentAsync(CancellationToken cancellationToken)
        {
            return owner._dalamudUtil.RunOnFrameworkThread(() => player.EnsureSnapshotCurrent(_identity), cancellationToken);
        }

        public LocalCaptureContext CreateContext(CharacterSyncSnapshot snapshot,
            IReadOnlyDictionary<ObjectKind, LocalModCaptureSidecar> currentModSidecars)
        {
            return new LocalCaptureContext(snapshot, _trackedObjects, currentModSidecars: currentModSidecars,
                purpose: LocalCapturePurpose.CharacterData);
        }
    }
}
