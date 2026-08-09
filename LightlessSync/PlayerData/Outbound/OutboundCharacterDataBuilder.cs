using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Outbound;

internal sealed class OutboundCharacterDataBuilder
{
    private static readonly int DrawObjectOffset = (int)Marshal.OffsetOf<GameObject>(nameof(GameObject.DrawObject));
    private static readonly TimeSpan ObjectPresenceTimeout = TimeSpan.FromSeconds(10);

    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly IPairAnimationPolicy _animationPolicy;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly DrawObjectTrackingService _drawObjectTracking;
    private readonly OutboundFileReplacementBuilder _fileReplacementBuilder;
    private readonly IpcManager _ipcManager;
    private readonly ILogger<OutboundCharacterDataBuilder> _logger;
    private readonly PapAnimationService _papAnimationService;

    internal OutboundCharacterDataBuilder(
        ILogger<OutboundCharacterDataBuilder> logger,
        DalamudUtilService dalamudUtil,
        IpcManager ipcManager,
        OutboundFileReplacementBuilder fileReplacementBuilder,
        TransientResourceManager transientResourceManager,
        DrawObjectTrackingService drawObjectTracking,
        ActorDrawReadinessService actorDrawReadiness,
        FileCacheManager fileCacheManager,
        AnimationRuntimeCacheManager animationRuntimeCacheManager,
        PapAnimationService papAnimationService,
        LightlessMediator mediator,
        LightlessConfigService configService)
    {
        _logger                   = logger;
        _dalamudUtil              = dalamudUtil;
        _ipcManager               = ipcManager;
        _fileReplacementBuilder   = fileReplacementBuilder;
        _drawObjectTracking       = drawObjectTracking;
        _actorDrawReadiness       = actorDrawReadiness;
        _papAnimationService      = papAnimationService;
        _animationPolicy          = new PairAnimationPolicy(
            logger,
            fileCacheManager,
            configService,
            animationRuntimeCacheManager,
            papAnimationService,
            mediator,
            transientResourceManager);
    }

    internal async Task<IReadOnlyDictionary<ObjectKind, CharacterDataFragment?>> BuildFragmentsAsync(
        IReadOnlyDictionary<ObjectKind, GameObjectHandler> handlers,
        IReadOnlyCollection<ObjectKind> objectKinds,
        CancellationToken cancellationToken)
    {
        if (!_ipcManager.Initialized)
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");

        ObjectKind[] requestedKinds = NormalizeKinds(handlers, objectKinds);
        Dictionary<ObjectKind, CharacterDataFragment?> fragments = requestedKinds.ToDictionary(static kind => kind, static _ => (CharacterDataFragment?)null);
        IReadOnlyList<ObjectCapture> captures = await PrepareCapturesAsync(
            handlers,
            requestedKinds,
            ActorDrawReadinessService.ActorDrawWaitOptions.WithGlobalBlockRetry(30000),
            cancellationToken).ConfigureAwait(false);
        if (captures.Count == 0)
            return fragments;

        var timer = OperationTimingProfile.StartStopwatch();
        Task<Dictionary<ObjectKind, HashSet<FileReplacement>?>> replacementsTask = _fileReplacementBuilder
            .BuildAsync(CreateResourceTargets(captures), cancellationToken);
        Task<CharacterDataFragment?>[] visualTasks = new Task<CharacterDataFragment?>[captures.Count];
        for (int i = 0; i < captures.Count; i++)
            visualTasks[i] = CaptureVisualStateAsync(captures[i], cancellationToken);

        Task visualBatch = Task.WhenAll(visualTasks);
        await Task.WhenAll(replacementsTask, visualBatch).ConfigureAwait(false);
        Dictionary<ObjectKind, HashSet<FileReplacement>?> replacements = await replacementsTask.ConfigureAwait(false);
        for (int i = 0; i < captures.Count; i++)
        {
            ObjectCapture capture = captures[i];
            CharacterDataFragment? fragment = await visualTasks[i].ConfigureAwait(false);
            HashSet<FileReplacement>? captureReplacements = replacements[capture.Kind];
            if (fragment is not null && captureReplacements is not null)
            {
                fragment.FileReplacements = captureReplacements;
                fragments[capture.Kind] = fragment;
            }
        }

        await VerifyPlayerAnimationsAsync(captures, fragments, cancellationToken).ConfigureAwait(false);
        bool[] validCaptures = await GetCaptureValidityAsync(captures, cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < captures.Count; i++)
        {
            if (!validCaptures[i])
            {
                _logger.LogWarning("Discarding outbound data because {objectKind} changed during capture", captures[i].Kind);
                fragments[captures[i].Kind] = null;
            }
        }

        _logger.LogInformation(
            "Built outbound character data for {count} objects in {elapsedMs}ms",
            captures.Count,
            timer.Elapsed.TotalMilliseconds);
        return fragments;
    }

    internal async Task<IReadOnlyDictionary<ObjectKind, HashSet<FileReplacement>>> BuildFileReplacementsAsync(
        IReadOnlyDictionary<ObjectKind, GameObjectHandler> handlers,
        IReadOnlyCollection<ObjectKind> objectKinds,
        CancellationToken cancellationToken)
    {
        if (!_ipcManager.Penumbra.APIAvailable)
            throw new InvalidOperationException("Penumbra is not connected");

        ObjectKind[] requestedKinds = NormalizeKinds(handlers, objectKinds);
        Dictionary<ObjectKind, HashSet<FileReplacement>> result = requestedKinds.ToDictionary(
            static kind => kind,
            static _ => new HashSet<FileReplacement>(FileReplacementComparer.Instance));
        IReadOnlyList<ObjectCapture> captures = await PrepareCapturesAsync(
            handlers,
            requestedKinds,
            ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(30000),
            cancellationToken).ConfigureAwait(false);
        if (captures.Count == 0)
            return result;

        Dictionary<ObjectKind, HashSet<FileReplacement>?> replacements = await _fileReplacementBuilder
            .BuildAsync(CreateResourceTargets(captures), cancellationToken)
            .ConfigureAwait(false);
        bool[] validCaptures = await GetCaptureValidityAsync(captures, cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < captures.Count; i++)
        {
            ObjectCapture capture = captures[i];
            if (!validCaptures[i] || replacements[capture.Kind] is not { } captureReplacements)
                throw new InvalidOperationException($"Could not capture current file replacements for {capture.Kind}");

            result[capture.Kind] = captureReplacements;
        }

        return result;
    }

    internal async Task<CharacterDataFragment?> BuildFragmentAsync(GameObjectHandler handler, CancellationToken cancellationToken)
    {
        Dictionary<ObjectKind, GameObjectHandler> handlers = new(1)
        {
            [handler.ObjectKind] = handler,
        };
        IReadOnlyDictionary<ObjectKind, CharacterDataFragment?> fragments = await BuildFragmentsAsync(
            handlers,
            [handler.ObjectKind],
            cancellationToken).ConfigureAwait(false);
        return fragments[handler.ObjectKind];
    }

    private static ObjectKind[] NormalizeKinds(
        IReadOnlyDictionary<ObjectKind, GameObjectHandler> handlers,
        IReadOnlyCollection<ObjectKind> objectKinds)
        => objectKinds
            .Where(handlers.ContainsKey)
            .Distinct()
            .OrderBy(static kind => kind)
            .ToArray();

    private static OutboundResourceTarget[] CreateResourceTargets(IReadOnlyList<ObjectCapture> captures)
    {
        OutboundResourceTarget[] targets = new OutboundResourceTarget[captures.Count];
        for (int i = 0; i < captures.Count; i++)
            targets[i] = new OutboundResourceTarget(captures[i].Kind, captures[i].Identity.ObjectIndex);

        return targets;
    }

    private async Task<IReadOnlyList<ObjectCapture>> PrepareCapturesAsync(
        IReadOnlyDictionary<ObjectKind, GameObjectHandler> handlers,
        IReadOnlyList<ObjectKind> objectKinds,
        ActorDrawReadinessService.ActorDrawWaitOptions waitOptions,
        CancellationToken cancellationToken)
    {
        List<ObjectCapture> captures = new(objectKinds.Count);
        foreach (ObjectKind kind in objectKinds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GameObjectHandler handler = handlers[kind];
            GameObjectHandler.ObjectIdentity? initialIdentity = await WaitForPresentObjectAsync(handler, cancellationToken).ConfigureAwait(false);
            if (initialIdentity is null || await CheckForNullDrawObjectAsync(initialIdentity.Value.Address).ConfigureAwait(false))
                continue;

            bool ready = await _actorDrawReadiness.WaitUntilNotDrawingAsync(
                _logger,
                handler,
                Guid.NewGuid(),
                waitOptions,
                cancellationToken).ConfigureAwait(false);
            if (!ready)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException($"Object did not become ready for capture: {handler}");
            }

            GameObjectHandler.ObjectIdentity identity = await _dalamudUtil
                .RunOnFrameworkThread(handler.CaptureIdentity, cancellationToken)
                .ConfigureAwait(false);
            if (!identity.IsPresent || await CheckForNullDrawObjectAsync(identity.Address).ConfigureAwait(false))
                throw new InvalidOperationException($"Object changed before capture: {handler}");

            captures.Add(new ObjectCapture(kind, handler, identity));
        }

        return captures;
    }

    private async Task<GameObjectHandler.ObjectIdentity?> WaitForPresentObjectAsync(
        GameObjectHandler handler,
        CancellationToken cancellationToken)
    {
        GameObjectHandler.ObjectIdentity initial = await _dalamudUtil
            .RunOnFrameworkThread(handler.CaptureIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (!initial.IsPresent)
            return null;

        long deadline = Environment.TickCount64 + (long)ObjectPresenceTimeout.TotalMilliseconds;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            GameObjectHandler.ObjectIdentity? identity = await _dalamudUtil.RunOnFrameworkThread<GameObjectHandler.ObjectIdentity?>(() =>
            {
                if (handler.GetGameObject() is null)
                    return null;

                GameObjectHandler.ObjectIdentity current = handler.CaptureIdentity();
                return current.IsPresent ? current : null;
            }, cancellationToken).ConfigureAwait(false);
            if (identity is not null)
                return identity;

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        } while (Environment.TickCount64 < deadline);

        return null;
    }

    private async Task<CharacterDataFragment?> CaptureVisualStateAsync(
        ObjectCapture capture,
        CancellationToken cancellationToken)
    {
        try
        {
            CharacterDataFragment fragment = capture.Kind == ObjectKind.Player
                ? new CharacterDataFragmentPlayer()
                : new CharacterDataFragment();
            Task<string> glamourerTask = _ipcManager.Glamourer.GetCharacterCustomizationAsync(capture.Identity.Address);
            Task<string?> customizeTask = _ipcManager.CustomizePlus.GetScaleAsync(capture.Identity.Address);
            Task<string>? heelsTask = null;
            Task<string>? honorificTask = null;
            Task<string?>? moodlesTask = null;
            if (fragment is CharacterDataFragmentPlayer)
            {
                heelsTask = _ipcManager.Heels.GetOffsetAsync();
                honorificTask = _ipcManager.Honorific.GetTitle();
                moodlesTask = _ipcManager.Moodles.GetStatusAsync(capture.Identity.Address);
            }

            fragment.GlamourerString = await glamourerTask.ConfigureAwait(false);
            fragment.CustomizePlusScale = await customizeTask.ConfigureAwait(false) ?? string.Empty;
            if (fragment is CharacterDataFragmentPlayer playerFragment)
            {
                playerFragment.ManipulationString = _ipcManager.Penumbra.GetMetaManipulations();
                playerFragment.PetNamesData = _ipcManager.PetNames.GetLocalNames();
                playerFragment.HeelsData = await heelsTask!.ConfigureAwait(false);
                playerFragment.HonorificData = await honorificTask!.ConfigureAwait(false);
                playerFragment.MoodlesData = await moodlesTask!.ConfigureAwait(false) ?? string.Empty;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return fragment;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not capture visual state for {objectKind}", capture.Kind);
            return null;
        }
    }

    private async Task VerifyPlayerAnimationsAsync(
        IReadOnlyList<ObjectCapture> captures,
        IReadOnlyDictionary<ObjectKind, CharacterDataFragment?> fragments,
        CancellationToken cancellationToken)
    {
        ObjectCapture? playerCapture = null;
        foreach (ObjectCapture capture in captures)
        {
            if (capture.Kind == ObjectKind.Player)
            {
                playerCapture = capture;
                break;
            }
        }

        if (playerCapture is null || fragments[ObjectKind.Player] is not CharacterDataFragmentPlayer playerFragment)
            return;

        bool hasPapFiles = playerFragment.FileReplacements.Any(static replacement =>
            !replacement.IsFileSwap
            && replacement.GamePaths.Any(static path => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));
        if (!hasPapFiles)
            return;

        IReadOnlyList<SkeletonDefinition>? activeSkeletons = await _dalamudUtil
            .RunOnFrameworkThread(() => _papAnimationService.GetActiveSkeletonDefinitions(playerCapture.Value.Handler), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await _animationPolicy
                .VerifyOutgoingPlayerAnimationBonesAsync(activeSkeletons, playerFragment, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to verify player animations, continuing without further verification");
        }
    }

    private Task<bool[]> GetCaptureValidityAsync(IReadOnlyList<ObjectCapture> captures, CancellationToken cancellationToken)
        => _dalamudUtil.RunOnFrameworkThread(() =>
        {
            bool[] validity = new bool[captures.Count];
            for (int i = 0; i < captures.Count; i++)
                validity[i] = captures[i].Handler.MatchesIdentity(captures[i].Identity);

            return validity;
        }, cancellationToken);

    private async Task<bool> CheckForNullDrawObjectAsync(nint objectAddress)
    {
        if (objectAddress == nint.Zero)
            return true;

        if (_drawObjectTracking.HooksActive
            && _drawObjectTracking.TryGetDrawObject(objectAddress, out nint drawObject)
            && drawObject != nint.Zero)
        {
            return false;
        }

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!PtrGuard.LooksLikePtr(objectAddress, _dalamudUtil.IsWine))
                return true;

            nint drawObjectAddress = objectAddress + DrawObjectOffset;
            return !PtrGuard.IsReadable(drawObjectAddress, (nuint)IntPtr.Size)
                || !PtrGuard.TryReadIntPtr(drawObjectAddress, _dalamudUtil.IsWine, out nint currentDrawObject)
                || currentDrawObject == nint.Zero
                || !PtrGuard.LooksLikePtr(currentDrawObject, _dalamudUtil.IsWine);
        }).ConfigureAwait(false);
    }

    private readonly record struct ObjectCapture(
        ObjectKind Kind,
        GameObjectHandler Handler,
        GameObjectHandler.ObjectIdentity Identity);

}
