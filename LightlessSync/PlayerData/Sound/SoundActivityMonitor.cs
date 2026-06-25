using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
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
    private static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(30);

    private readonly IFramework _framework;
    private readonly Lock _trackingLock = new();

    // Per-pair dictionary of known paths and their observation state.
    // Outer keys are registered PairHandlers (added by Register, removed by Unregister).
    // Inner dict is path-keyed PathState, populated lazily on first load event.
    private readonly Dictionary<PairHandler, Dictionary<string, PathState>> _trackedPairs = [];
    private DateTime _lastPollUtc = DateTime.MinValue;

    public SoundActivityMonitor(
        ILogger<SoundActivityMonitor> logger,
        LightlessMediator mediator,
        IFramework framework)
        : base(logger, mediator)
    {
        _framework = framework;
        Mediator.Subscribe<PenumbraResourceLoadMessage>(this, OnPenumbraResourceLoad);
        _framework.Update += OnFrameworkUpdate;
    }

    // Called by PairHandler's constructor
    public void Register(PairHandler handler)
    {
        lock (_trackingLock)
        {
            _trackedPairs.TryAdd(handler, new Dictionary<string, PathState>(StringComparer.Ordinal));
        }
    }

    // Called by PairHandler's Dispose
    public void Unregister(PairHandler handler)
    {
        bool removed;
        lock (_trackingLock)
        {
            removed = _trackedPairs.Remove(handler);
        }
        if (removed) Mediator.Publish(new SoundActivityChangedMessage());
    }

    public void ClearFor(PairHandler handler)
    {
        bool changed;
        lock (_trackingLock)
        {
            if (!_trackedPairs.TryGetValue(handler, out var paths))
            {
                return;
            }
            changed = paths.Count > 0;
            paths.Clear();
        }
        if (changed) Mediator.Publish(new SoundActivityChangedMessage());
    }

    public PairSoundActivityInfo? GetActivityFor(PairHandler handler)
    {
        lock (_trackingLock)
        {
            if (!_trackedPairs.TryGetValue(handler, out var paths)) return null;
            if (paths.Count == 0) return null;

            var now = DateTime.UtcNow;
            string? bestPath = null;
            PathState? bestState = null;

            foreach (var (path, state) in paths)
            {
                if (state.ObservedLoadCount == 0
                    || (!state.CurrentlyPlaying && now - state.LastObservedAtUtc > RecentWindow))
                {
                    continue;
                }

                if (bestState is null
                    || state.CurrentlyPlaying && !bestState.CurrentlyPlaying
                    || state.CurrentlyPlaying == bestState.CurrentlyPlaying && state.LastObservedAtUtc > bestState.LastObservedAtUtc)
                {
                    bestPath = path;
                    bestState = state;
                }
            }

            if (bestState is null || bestPath is null) return null;

            return new PairSoundActivityInfo(
                SourceObjectKind: bestState.LastSourceObjectKind,
                GamePath: bestState.LastGamePath,
                FilePath: bestPath,
                FirstObservedAtUtc: bestState.FirstObservedAtUtc,
                LastObservedAtUtc: bestState.LastObservedAtUtc,
                ObservedLoadCount: bestState.ObservedLoadCount,
                IsCurrentlyPlaying: bestState.CurrentlyPlaying);
        }
    }

    // Watch for .scd resource loading, and map it back to the pair
    private void OnPenumbraResourceLoad(PenumbraResourceLoadMessage message)
    {
        var gamePath = NormalizeSoundPath(message.GamePath);
        if (!gamePath.EndsWith(".scd", StringComparison.Ordinal)) return;
        var filePath = NormalizeSoundPath(message.FilePath);

        bool publishRefresh;
        lock (_trackingLock)
        {
            var (targetHandler, kind) = ResolveHandlerForGameObject(message.GameObject);
            if (targetHandler is null) return;
            if (!_trackedPairs.TryGetValue(targetHandler, out var paths)) return;

            if (!paths.TryGetValue(filePath, out var state))
            {
                state = new PathState { FirstObservedAtUtc = DateTime.UtcNow };
                paths[filePath] = state;
            }
            state.LastObservedAtUtc = DateTime.UtcNow;
            state.ObservedLoadCount++;
            state.LastSourceObjectKind = kind;
            state.LastGamePath = gamePath;
            Logger.LogTrace(
                "SoundActivityMonitor: attributed .scd load {path} kind={kind} count={count}",
                filePath, kind, state.ObservedLoadCount);
            publishRefresh = true;
        }

        if (publishRefresh) Mediator.Publish(new SoundActivityChangedMessage());
    }

    // Every PollInterval, build a set of all playing sound filenames
    private void OnFrameworkUpdate(IFramework _)
    {
        var now = DateTime.UtcNow;
        if (now - _lastPollUtc < PollInterval) return;
        _lastPollUtc = now;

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
                    if (!string.IsNullOrEmpty(name)
                        && name.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
                    {
                        set.Add(NormalizeSoundPath(name));
                    }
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
        var anyChanged = false;
        var now = DateTime.UtcNow;
        lock (_trackingLock)
        {
            foreach (var pairPaths in _trackedPairs.Values)
            {
                foreach (var (path, state) in pairPaths)
                {
                    // Only paths we've seen a load event for are eligible to be marked
                    // as playing, even if the file is in the active list because some
                    // *other* pair's play put it there.
                    if (state.ObservedLoadCount == 0) continue;

                    var nowPlaying = currentlyPlaying.Contains(path);
                    var wasPlaying = state.CurrentlyPlaying;

                    if (nowPlaying)
                    {
                        state.LastObservedAtUtc = now;
                    }

                    if (nowPlaying != wasPlaying)
                    {
                        state.CurrentlyPlaying = nowPlaying;
                        if (!nowPlaying)
                        {
                            state.LastObservedAtUtc = now;
                        }
                        Logger.LogTrace(
                            "SoundActivityMonitor: {path} transition {before} -> {after}",
                            path, wasPlaying, nowPlaying);
                        anyChanged = true;
                    }
                }
            }
        }
        if (anyChanged) Mediator.Publish(new SoundActivityChangedMessage());
    }

    private (PairHandler? handler, ObjectKind kind) ResolveHandlerForGameObject(IntPtr address)
    {
        Debug.Assert(_trackingLock.IsHeldByCurrentThread,
            "ResolveHandlerForGameObject requires _trackingLock to be held");
        
        foreach (var handler in _trackedPairs.Keys)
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

        return path.Replace("\\", "/", StringComparison.Ordinal).ToLowerInvariant();
    }

    private sealed class PathState
    {
        public DateTime FirstObservedAtUtc;
        public DateTime LastObservedAtUtc;
        public int ObservedLoadCount;
        public bool CurrentlyPlaying;
        public ObjectKind LastSourceObjectKind;
        public string LastGamePath = string.Empty;
    }
}
