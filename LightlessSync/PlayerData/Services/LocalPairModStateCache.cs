using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Services;

/// <summary> stores observed local mod state from live resource events and exposes object snapshots </summary>
public sealed class LocalPairModStateCache : DisposableMediatorSubscriberBase
{
    private sealed class CachedReplacement
    {
        public CachedReplacement(string resolvedPath, bool isFileSwap, string hash)
        {
            ResolvedPath = resolvedPath;
            IsFileSwap = isFileSwap;
            Hash = hash;
        }

        public HashSet<string> GamePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TransientManagedGamePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Hash { get; set; }
        public bool IsFileSwap { get; }
        public string ResolvedPath { get; }
    }

    public readonly record struct ObjectSnapshot(
        HashSet<FileReplacement> LocalReplacements,
        List<FileReplacementData> ApiReplacements);

    private readonly FileCacheManager _fileCacheManager;
    private readonly Dictionary<ObjectKind, Dictionary<string, CachedReplacement>> _cachedReplacements = [];
    private readonly Lock _stateLock = new();

    public LocalPairModStateCache(
        ILogger<LocalPairModStateCache> logger,
        LightlessMediator mediator,
        FileCacheManager fileCacheManager) : base(logger, mediator)
    {
        _fileCacheManager = fileCacheManager;

        Mediator.Subscribe<TrackedModResourceObservedMessage>(this, HandleTrackedModResourceObserved);
        Mediator.Subscribe<CreateCacheForObjectMessage>(this, msg => InvalidateObjectState(msg.ObjectToCreateFor.ObjectKind));
        Mediator.Subscribe<ClearCacheForObjectMessage>(this, msg => InvalidateObjectState(msg.ObjectToCreateFor.ObjectKind));
        Mediator.Subscribe<ClassJobChangedMessage>(this, msg =>
        {
            if (msg.GameObjectHandler.ObjectKind == ObjectKind.Player)
            {
                InvalidateObjectState(ObjectKind.Player);
                InvalidateObjectState(ObjectKind.Pet);
            }
            else
            {
                InvalidateObjectState(msg.GameObjectHandler.ObjectKind);
            }
        });
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => ClearAllState());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ClearAllState());
    }

    public void ClearObjectState(ObjectKind objectKind)
    {
        lock (_stateLock)
        {
            _cachedReplacements[objectKind] = new(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void InvalidateObjectState(ObjectKind objectKind)
    {
        lock (_stateLock)
        {
            _cachedReplacements.Remove(objectKind);
        }
    }

    public void ReplaceObjectState(
        ObjectKind objectKind,
        IReadOnlyCollection<FileReplacement> replacements,
        IReadOnlySet<string> activeTransientGamePaths)
    {
        lock (_stateLock)
        {
            ReplaceObjectStateUnsafe(objectKind, replacements, activeTransientGamePaths);
        }
    }

    public bool TryCaptureObjectSnapshot(ObjectKind objectKind, out ObjectSnapshot snapshot)
    {
        lock (_stateLock)
        {
            if (!_cachedReplacements.TryGetValue(objectKind, out var state))
            {
                snapshot = default;
                return false;
            }

            var localReplacements = BuildLocalReplacements(state);
            snapshot = new ObjectSnapshot(
                localReplacements,
                BuildApiReplacements(localReplacements));
            return true;
        }
    }

    private void ClearAllState()
    {
        lock (_stateLock)
        {
            _cachedReplacements.Clear();
        }
    }

    public void ReconcileObservedTransientPaths(ObjectKind objectKind, IReadOnlySet<string> activeTransientGamePaths)
    {
        lock (_stateLock)
        {
            if (!_cachedReplacements.TryGetValue(objectKind, out var state)
                || state.Count == 0)
            {
                return;
            }

            foreach (var (key, entry) in state.ToArray())
            {
                foreach (var staleGamePath in entry.TransientManagedGamePaths
                    .Where(gamePath => !activeTransientGamePaths.Contains(gamePath))
                    .ToArray())
                {
                    entry.TransientManagedGamePaths.Remove(staleGamePath);
                    entry.GamePaths.Remove(staleGamePath);
                }

                if (entry.GamePaths.Count == 0)
                {
                    state.Remove(key);
                }
            }
        }
    }

    private void HandleTrackedModResourceObserved(TrackedModResourceObservedMessage message)
    {
        if (string.IsNullOrEmpty(message.GamePath) || string.IsNullOrEmpty(message.FilePath))
        {
            return;
        }

        bool hasBaseline;
        lock (_stateLock)
        {
            hasBaseline = _cachedReplacements.ContainsKey(message.ObjectKind);
        }

        if (!hasBaseline)
        {
            if (message.IsTransientManaged)
            {
                Mediator.Publish(new TrackedModStateChangedMessage(message.ObjectKind));
            }

            return;
        }

        var replacement = new FileReplacement([message.GamePath], message.FilePath);
        if (!replacement.HasFileReplacement)
        {
            return;
        }

        if (!replacement.IsFileSwap)
        {
            var hashesByPath = _fileCacheManager.GetFileHashesByPaths([replacement.ResolvedPath]);
            if (!hashesByPath.TryGetValue(replacement.ResolvedPath, out var hash)
                || string.IsNullOrEmpty(hash))
            {
                if (message.IsTransientManaged)
                {
                    Mediator.Publish(new TrackedModStateChangedMessage(message.ObjectKind));
                }

                return;
            }

            replacement.Hash = hash;
        }

        bool refreshTrackedState;
        lock (_stateLock)
        {
            if (!_cachedReplacements.TryGetValue(message.ObjectKind, out var state))
            {
                refreshTrackedState = message.IsTransientManaged;
            }
            else
            {
                string gamePath = FileReplacement.NormalizeGamePath(message.GamePath);
                if (GetMatchingObservedReplacement(state, replacement, gamePath) is { } entry)
                {
                    SetTransientManaged(entry, gamePath, message.IsTransientManaged);
                    return;
                }

                RemoveGamePaths(state, replacement.GamePaths);
                AddReplacement(state, replacement, replacement.GamePaths, message.IsTransientManaged ? replacement.GamePaths : null);
                refreshTrackedState = message.IsTransientManaged;
            }
        }

        if (refreshTrackedState)
        {
            Mediator.Publish(new TrackedModStateChangedMessage(message.ObjectKind));
        }
    }

    private static CachedReplacement? GetMatchingObservedReplacement(
        Dictionary<string, CachedReplacement> state,
        FileReplacement replacement,
        string gamePath)
    {
        string key = BuildReplacementKey(replacement.IsFileSwap, replacement.ResolvedPath);
        return state.TryGetValue(key, out CachedReplacement? entry)
            && entry.GamePaths.Contains(gamePath)
            && (entry.IsFileSwap || string.Equals(entry.Hash, replacement.Hash, StringComparison.OrdinalIgnoreCase))
            ? entry
            : null;
    }

    private static void SetTransientManaged(CachedReplacement entry, string gamePath, bool isTransientManaged)
    {
        if (isTransientManaged)
        {
            entry.TransientManagedGamePaths.Add(gamePath);
        }
        else
        {
            entry.TransientManagedGamePaths.Remove(gamePath);
        }
    }

    private void ReplaceObjectStateUnsafe(
        ObjectKind objectKind,
        IReadOnlyCollection<FileReplacement> replacements,
        IReadOnlySet<string> activeTransientGamePaths)
    {
        var state = new Dictionary<string, CachedReplacement>(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in replacements)
        {
            AddSeededReplacement(state, replacement, activeTransientGamePaths);
        }

        _cachedReplacements[objectKind] = state;
    }

    private static void AddSeededReplacement(
        Dictionary<string, CachedReplacement> state,
        FileReplacement replacement,
        IReadOnlySet<string> activeTransientGamePaths)
    {
        List<string>? transientManagedPaths = null;
        foreach (var gamePath in replacement.GamePaths)
        {
            if (activeTransientGamePaths.Contains(gamePath))
            {
                transientManagedPaths ??= [];
                transientManagedPaths.Add(gamePath);
            }
        }

        AddReplacement(state, replacement, replacement.GamePaths, transientManagedPaths);
    }

    private static void AddReplacement(
        Dictionary<string, CachedReplacement> state,
        FileReplacement replacement,
        IEnumerable<string> gamePaths,
        IEnumerable<string>? transientManagedPaths)
    {
        var key = BuildReplacementKey(replacement.IsFileSwap, replacement.ResolvedPath);
        if (!state.TryGetValue(key, out var entry))
        {
            entry = new CachedReplacement(replacement.ResolvedPath, replacement.IsFileSwap, replacement.Hash);
            state[key] = entry;
        }

        if (!entry.IsFileSwap)
        {
            entry.Hash = replacement.Hash;
        }

        foreach (var gamePath in gamePaths)
        {
            entry.GamePaths.Add(gamePath);
        }

        if (transientManagedPaths == null)
        {
            return;
        }

        foreach (var gamePath in transientManagedPaths)
        {
            entry.TransientManagedGamePaths.Add(gamePath);
        }
    }

    private static void RemoveGamePaths(
        Dictionary<string, CachedReplacement>? state,
        IEnumerable<string> gamePaths)
    {
        if (state is null || state.Count == 0)
        {
            return;
        }

        var paths = gamePaths as string[] ?? gamePaths.ToArray();
        if (paths.Length == 0)
        {
            return;
        }

        foreach (var (key, entry) in state.ToArray())
        {
            foreach (var gamePath in paths)
            {
                entry.TransientManagedGamePaths.Remove(gamePath);
                entry.GamePaths.Remove(gamePath);
            }

            if (entry.GamePaths.Count == 0)
            {
                state.Remove(key);
            }
        }
    }

    private static List<FileReplacementData> BuildApiReplacements(IEnumerable<FileReplacement> localReplacements)
    {
        var fileReplacements = localReplacements
            .Where(f => f.HasFileReplacement && !f.IsFileSwap)
            .GroupBy(f => f.Hash, StringComparer.OrdinalIgnoreCase)
            .Select(g => new FileReplacementData
            {
                GamePaths = g.SelectMany(f => f.GamePaths)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                Hash = g.First().Hash,
            })
            .OrderBy(static replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase)
            .ToList();

        fileReplacements.AddRange(localReplacements
            .Where(f => f.IsFileSwap)
            .Select(f => f.ToFileReplacementDto())
            .OrderBy(static replacement => replacement.FileSwapPath, StringComparer.OrdinalIgnoreCase));

        return fileReplacements;
    }

    private static string BuildReplacementKey(bool isFileSwap, string resolvedPath)
        => $"{(isFileSwap ? "swap" : "file")}:{resolvedPath}";

    private static HashSet<FileReplacement> BuildLocalReplacements(Dictionary<string, CachedReplacement>? state)
    {
        if (state is null || state.Count == 0)
        {
            return new HashSet<FileReplacement>(FileReplacementComparer.Instance);
        }

        var localReplacements = new HashSet<FileReplacement>(FileReplacementComparer.Instance);
        foreach (var entry in state.Values.OrderBy(static entry => entry.ResolvedPath, StringComparer.Ordinal))
        {
            var replacement = new FileReplacement([.. entry.GamePaths], entry.ResolvedPath)
            {
                Hash = entry.Hash,
            };
            localReplacements.Add(replacement);
        }

        return localReplacements;
    }
}
