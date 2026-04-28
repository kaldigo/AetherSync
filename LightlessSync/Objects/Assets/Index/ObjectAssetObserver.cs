using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace LightlessSync.Objects.Assets;

internal enum ObjectAssetObservationKind
{
    ResourceLoad,
    StaticVfxCreate,
    ActorVfxCreate,
    TriggerUse,
}

internal readonly record struct ObjectAssetObservation(ObjectAssetObservationKind Kind, string Path);

internal sealed class ObjectAssetObserver : IDisposable
{
    private delegate nint GetResourceSyncDelegate(nint a1, nint a2, nint a3, nint a4, nint pathPointer, nint a6, nint file, uint line);
    private delegate nint GetResourceAsyncDelegate(nint a1, nint a2, nint a3, nint a4, nint pathPointer, nint a6, byte a7, nint file, uint line);
    private delegate nint StaticVfxCreateDelegate(string path, string pool);
    private delegate nint StaticVfxRemoveDelegate(nint vfx);
    private delegate nint ActorVfxCreateDelegate(string path, nint a2, nint a3, float a4, char a5, ushort a6, char a7);
    private delegate nint ActorVfxRemoveDelegate(nint vfx, char a2);
    private delegate nint VfxUseTriggerDelegate(nint vfx, uint triggerId);

    private readonly ILogger<ObjectAssetObserver> _logger;
    private readonly ConcurrentQueue<ObjectAssetObservation> _queue = [];
    private readonly Action<IReadOnlyList<ObjectAssetObservation>> _observeBatch;
    private readonly Lock _activeVfxLock = new();
    private readonly Dictionary<nint, string> _activeVfxPaths = [];

    private readonly Hook<GetResourceSyncDelegate>? _getResourceSyncHook;
    private readonly Hook<GetResourceAsyncDelegate>? _getResourceAsyncHook;
    private readonly Hook<StaticVfxCreateDelegate>? _staticVfxCreateHook;
    private readonly Hook<StaticVfxRemoveDelegate>? _staticVfxRemoveHook;
    private readonly Hook<ActorVfxCreateDelegate>? _actorVfxCreateHook;
    private readonly Hook<ActorVfxRemoveDelegate>? _actorVfxRemoveHook;
    private readonly Hook<VfxUseTriggerDelegate>? _vfxUseTriggerHook;

    private int _disposeRequested;
    private int _drainScheduled;

    public ObjectAssetObserver(
        ILogger<ObjectAssetObserver> logger,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        Action<IReadOnlyList<ObjectAssetObservation>> observeBatch)
    {
        _logger = logger;
        _observeBatch = observeBatch;

        _getResourceSyncHook = ObjectInteropHookUtility.CreateHook<GetResourceSyncDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.AssetResourceSync.Signature,
            GetResourceSyncDetour,
            ObjectSignatures.AssetResourceSync.Label);
        _getResourceAsyncHook = ObjectInteropHookUtility.CreateHook<GetResourceAsyncDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.AssetResourceAsync.Signature,
            GetResourceAsyncDetour,
            ObjectSignatures.AssetResourceAsync.Label);
        _staticVfxCreateHook = ObjectInteropHookUtility.CreateHookFromAddress<StaticVfxCreateDelegate>(
            _logger,
            gameInteropProvider,
            ObjectNativeUtility.TryResolveRipRelativeTarget(_logger, sigScanner, ObjectSignatures.AssetStaticVfxCreate),
            StaticVfxCreateDetour,
            ObjectSignatures.AssetStaticVfxCreate.Label);
        _staticVfxRemoveHook = ObjectInteropHookUtility.CreateHook<StaticVfxRemoveDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.AssetStaticVfxRemove.Signature,
            StaticVfxRemoveDetour,
            ObjectSignatures.AssetStaticVfxRemove.Label);
        _actorVfxCreateHook = ObjectInteropHookUtility.CreateHook<ActorVfxCreateDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.AssetActorVfxCreate.Signature,
            ActorVfxCreateDetour,
            ObjectSignatures.AssetActorVfxCreate.Label);
        _actorVfxRemoveHook = ObjectInteropHookUtility.CreateHookFromAddress<ActorVfxRemoveDelegate>(
            _logger,
            gameInteropProvider,
            ObjectNativeUtility.TryResolveRipRelativePointerTarget(_logger, sigScanner, ObjectSignatures.AssetActorVfxRemove),
            ActorVfxRemoveDetour,
            ObjectSignatures.AssetActorVfxRemove.Label);
        _vfxUseTriggerHook = ObjectInteropHookUtility.CreateHookFromAddress<VfxUseTriggerDelegate>(
            _logger,
            gameInteropProvider,
            ObjectNativeUtility.TryResolveRipRelativeTarget(_logger, sigScanner, ObjectSignatures.AssetVfxTrigger),
            VfxUseTriggerDetour,
            ObjectSignatures.AssetVfxTrigger.Label);

        _getResourceSyncHook?.Enable();
        _getResourceAsyncHook?.Enable();
        _staticVfxCreateHook?.Enable();
        _staticVfxRemoveHook?.Enable();
        _actorVfxCreateHook?.Enable();
        _actorVfxRemoveHook?.Enable();
        _vfxUseTriggerHook?.Enable();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeRequested, 1) != 0)
        {
            return;
        }

        _getResourceSyncHook?.Dispose();
        _getResourceAsyncHook?.Dispose();
        _staticVfxCreateHook?.Dispose();
        _staticVfxRemoveHook?.Dispose();
        _actorVfxCreateHook?.Dispose();
        _actorVfxRemoveHook?.Dispose();
        _vfxUseTriggerHook?.Dispose();

        lock (_activeVfxLock)
        {
            _activeVfxPaths.Clear();
        }
    }

    private nint GetResourceSyncDetour(nint a1, nint a2, nint a3, nint a4, nint pathPointer, nint a6, nint file, uint line)
    {
        var path = ReadAnsiPath(pathPointer);
        var result = _getResourceSyncHook!.Original(a1, a2, a3, a4, pathPointer, a6, file, line);
        Enqueue(ObjectAssetObservationKind.ResourceLoad, path);
        return result;
    }

    private nint GetResourceAsyncDetour(nint a1, nint a2, nint a3, nint a4, nint pathPointer, nint a6, byte a7, nint file, uint line)
    {
        var path = ReadAnsiPath(pathPointer);
        var result = _getResourceAsyncHook!.Original(a1, a2, a3, a4, pathPointer, a6, a7, file, line);
        Enqueue(ObjectAssetObservationKind.ResourceLoad, path);
        return result;
    }

    private nint StaticVfxCreateDetour(string path, string pool)
    {
        var result = _staticVfxCreateHook!.Original(path, pool);
        TrackActiveVfx(result, path);
        Enqueue(ObjectAssetObservationKind.StaticVfxCreate, path);
        return result;
    }

    private nint StaticVfxRemoveDetour(nint vfx)
    {
        RemoveTrackedVfx(vfx);
        return _staticVfxRemoveHook!.Original(vfx);
    }

    private nint ActorVfxCreateDetour(string path, nint a2, nint a3, float a4, char a5, ushort a6, char a7)
    {
        var result = _actorVfxCreateHook!.Original(path, a2, a3, a4, a5, a6, a7);
        TrackActiveVfx(result, path);
        Enqueue(ObjectAssetObservationKind.ActorVfxCreate, path);
        return result;
    }

    private nint ActorVfxRemoveDetour(nint vfx, char a2)
    {
        RemoveTrackedVfx(vfx);
        return _actorVfxRemoveHook!.Original(vfx, a2);
    }

    private nint VfxUseTriggerDetour(nint vfx, uint triggerId)
    {
        var result = _vfxUseTriggerHook!.Original(vfx, triggerId);
        if (TryGetTrackedVfxPath(vfx, out var path))
        {
            Enqueue(ObjectAssetObservationKind.TriggerUse, path);
        }

        return result;
    }

    private void TrackActiveVfx(nint vfx, string path)
    {
        var normalizedPath = ObjectPathRules.NormalizeGamePath(path);
        if (vfx == nint.Zero || string.IsNullOrWhiteSpace(normalizedPath))
        {
            return;
        }

        lock (_activeVfxLock)
        {
            _activeVfxPaths[vfx] = normalizedPath;
        }
    }

    private void RemoveTrackedVfx(nint vfx)
    {
        if (vfx == nint.Zero)
        {
            return;
        }

        lock (_activeVfxLock)
        {
            _activeVfxPaths.Remove(vfx);
        }
    }

    private bool TryGetTrackedVfxPath(nint vfx, out string path)
    {
        lock (_activeVfxLock)
        {
            return _activeVfxPaths.TryGetValue(vfx, out path!);
        }
    }

    private void Enqueue(ObjectAssetObservationKind kind, string rawPath)
    {
        if (Volatile.Read(ref _disposeRequested) != 0)
        {
            return;
        }

        var path = ObjectPathRules.NormalizeGamePath(rawPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _queue.Enqueue(new ObjectAssetObservation(kind, path));
        ScheduleDrain();
    }

    private void ScheduleDrain()
    {
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(DrainQueue);
    }

    private void DrainQueue()
    {
        try
        {
            while (Volatile.Read(ref _disposeRequested) == 0)
            {
                var batch = new List<ObjectAssetObservation>();
                var seenObservations = new HashSet<ObjectAssetObservation>();
                while (_queue.TryDequeue(out var observation))
                {
                    if (seenObservations.Add(observation))
                    {
                        batch.Add(observation);
                    }
                }

                if (batch.Count == 0)
                {
                    break;
                }

                _observeBatch(batch);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "object catalog asset observer failed while processing observations");
        }
        finally
        {
            Interlocked.Exchange(ref _drainScheduled, 0);
            if (!_queue.IsEmpty && Volatile.Read(ref _disposeRequested) == 0)
            {
                ScheduleDrain();
            }
        }
    }

    private static string ReadAnsiPath(nint pathPointer)
    {
        if (pathPointer == nint.Zero)
        {
            return string.Empty;
        }

        var path = Marshal.PtrToStringAnsi(pathPointer);
        if (string.IsNullOrWhiteSpace(path) || !IsAscii(path))
        {
            return string.Empty;
        }

        return path;
    }

    private static bool IsAscii(string value)
        => value.All(static c => c <= 0x7F);
}
