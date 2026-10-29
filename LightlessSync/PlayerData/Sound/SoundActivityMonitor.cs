using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace LightlessSync.PlayerData.Sound;

/// <summary>
/// Central sound-activity tracking service. Tracks per-pair sound play events,
/// subscribes to Penumbra load events for per-play attribution, and polls
/// ClientStructs SoundManager.ActiveSoundDataListHead on a framework tick to
/// refine the "currently playing" state for long-duration sounds.
/// </summary>
internal sealed class SoundActivityMonitor : DisposableMediatorSubscriberBase
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500); // 2 Hz
    private static readonly TimeSpan PlaybackConfirmationWindow = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(30);

    private readonly IFramework _framework;
    private readonly Lock _trackingLock = new();
    private readonly SoundActivityState<PairHandler> _activity = new(RecentWindow, PlaybackConfirmationWindow);
    private readonly Action<PairHandler, string> _logStoppedSound;
    private DateTime _lastPollUtc = DateTime.MinValue;

    public SoundActivityMonitor(
        ILogger<SoundActivityMonitor> logger,
        LightlessMediator mediator,
        IFramework framework)
        : base(logger, mediator)
    {
        _framework = framework;
        _logStoppedSound = LogStoppedSound;
        Mediator.Subscribe<PenumbraResourceLoadMessage>(this, OnPenumbraResourceLoad);
        _framework.Update += OnFrameworkUpdate;
    }

    // Called by PairHandler.Initialize
    public void Register(PairHandler handler)
    {
        lock (_trackingLock)
        {
            _activity.Register(handler);
        }
    }

    // Called by PairHandler's Dispose
    public void Unregister(PairHandler handler)
    {
        bool removed;
        lock (_trackingLock)
        {
            removed = _activity.Unregister(handler);
        }
        if (removed) Mediator.Publish(new SoundActivityChangedMessage());
    }

    public void ClearFor(PairHandler handler)
    {
        bool changed;
        lock (_trackingLock)
        {
            changed = _activity.Clear(handler);
        }
        if (changed) Mediator.Publish(new SoundActivityChangedMessage());
    }

    public PairSoundActivityInfo? GetActivityFor(PairHandler handler)
    {
        lock (_trackingLock)
        {
            return _activity.GetActivityFor(handler, DateTime.UtcNow);
        }
    }

    // Watch for .scd resource loading, and map it back to the pair
    private void OnPenumbraResourceLoad(PenumbraResourceLoadMessage message)
    {
        var gamePath = NormalizeSoundPath(message.GamePath);
        if (!AssetPathClassifier.IsSoundPath(gamePath)) return;
        var filePath = NormalizeSoundPath(message.FilePath);

        var observedAtUtc = DateTime.UtcNow;
        int observedLoadCount;
        lock (_trackingLock)
        {
            var (targetHandler, kind) = ResolveHandlerForGameObject(message.GameObject);
            if (targetHandler is null) return;
            if (!_activity.ObserveLoad(targetHandler, kind, gamePath, filePath, observedAtUtc, out observedLoadCount))
            {
                return;
            }

            Logger.LogTrace("SoundActivityMonitor: attributed .scd load {path} kind={kind} count={count}", filePath, kind,
                observedLoadCount);
        }

        Mediator.Publish(new SoundActivityChangedMessage());
    }

    // Every PollInterval, build a set of sound filenames with an audibly playing native instance.
    private void OnFrameworkUpdate(IFramework _)
    {
        var now = DateTime.UtcNow;
        if (now - _lastPollUtc < PollInterval) return;
        _lastPollUtc = now;

        lock (_trackingLock)
        {
            if (!_activity.HasRegistrations)
                return;
        }

        HashSet<string> currentlyPlaying;
        try
        {
            currentlyPlaying = BuildPlayingSnapshot();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "SoundActivityMonitor: failed to walk active sound list");
            return;
        }

        ApplySnapshot(currentlyPlaying);
    }

    private unsafe HashSet<string> BuildPlayingSnapshot()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var mgr = FFXIVClientStructs.FFXIV.Client.Sound.SoundManager.Instance();
        if (mgr == null) return set;

        // Walk the active sound list to build a set of all currently-playing sounds
        var node = mgr->ActiveSoundDataListHead;
        
        // Sound table only has 256 slots, but since we're following linked list ptrs,
        // we'll be defensive and break if we seem to be stuck in a loop
        var guard = 0;
        
        var skippedCount = 0;
        while (node != null && guard++ < 512)
        {
            try
            {
                var handle = node->SoundResourceHandle;
                if (handle != null)
                {
                    var name = handle->ResourceHandle.FileName.ToString();
                    SoundPlaybackPathSet.AddIfPlaying(set, name, node->IsPlaying());
                }
            }
            catch (Exception ex)
            {
                skippedCount++;
                Logger.LogTrace(ex,
                    "SoundActivityMonitor: skipped SoundData entry at 0x{addr:X16} while walking active list",
                    (ulong)node);
            }

            try
            {
                node = (FFXIVClientStructs.FFXIV.Client.Sound.SoundData*)node->Next;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex,
                    "SoundActivityMonitor: failed to advance active sound list; stopping walk at 0x{addr:X16}",
                    (ulong)node);
                break;
            }
        }

        if (skippedCount > 0)
        {
            Logger.LogTrace(
                "SoundActivityMonitor: walker skipped {count} active sound entries due to exceptions",
                skippedCount);
        }
        return set;
    }

    private void ApplySnapshot(HashSet<string> currentlyPlaying)
    {
        bool anyChanged;
        lock (_trackingLock)
        {
            anyChanged = _activity.ApplyPlaybackSnapshot(currentlyPlaying, DateTime.UtcNow, _logStoppedSound);
        }
        if (anyChanged) Mediator.Publish(new SoundActivityChangedMessage());
    }

    private void LogStoppedSound(PairHandler handler, string path)
    {
        Logger.LogTrace("SoundActivityMonitor: {path} for {handler} transition True -> False", path, handler);
    }

    private (PairHandler? handler, ObjectKind kind) ResolveHandlerForGameObject(IntPtr address)
    {
        Debug.Assert(_trackingLock.IsHeldByCurrentThread,
            "ResolveHandlerForGameObject requires _trackingLock to be held");

        foreach (var handler in _activity.RegisteredKeys)
        {
            if (handler.TryResolveSoundSource(address, out var kind))
                return (handler, kind);
        }
        return (null, ObjectKind.Player);
    }

    protected override void Dispose(bool disposing)
    {
        _framework.Update -= OnFrameworkUpdate;
        base.Dispose(disposing);
    }
    
    private static string NormalizeSoundPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return SoundPlaybackPathSet.Normalize(path);
    }
}
