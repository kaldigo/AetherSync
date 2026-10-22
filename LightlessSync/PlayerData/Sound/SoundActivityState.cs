using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Sound
{
    /// <summary>
    /// Tracks sounds loaded for one pair. A load starts a short confirmation window;
    /// process-wide playback polling can confirm it or mark a confirmed sound as stopped,
    /// but cannot attribute new playback without another load event. Callers synchronize access.
    /// </summary>
    internal sealed class SoundActivityState<TKey>(TimeSpan recentWindow, TimeSpan playbackConfirmationWindow)
        where TKey : notnull
    {
        private readonly Dictionary<TKey, Dictionary<string, PathState>> _tracked = [];

        public IEnumerable<TKey> RegisteredKeys => _tracked.Keys;
        public bool HasRegistrations => _tracked.Count != 0;

        public void Register(TKey key)
        {
            _tracked.TryAdd(key, new Dictionary<string, PathState>(StringComparer.Ordinal));
        }

        public bool Unregister(TKey key)
        {
            return _tracked.Remove(key);
        }

        public bool Clear(TKey key)
        {
            if (!_tracked.TryGetValue(key, out var paths))
            {
                return false;
            }

            var changed = paths.Count > 0;
            paths.Clear();
            return changed;
        }

        public bool ObserveLoad(TKey key, ObjectKind sourceObjectKind, string gamePath, string filePath,
            DateTime observedAtUtc, out int observedLoadCount)
        {
            observedLoadCount = 0;
            if (!_tracked.TryGetValue(key, out var paths))
            {
                return false;
            }

            if (!paths.TryGetValue(filePath, out var state))
            {
                state = new PathState { FirstObservedAtUtc = observedAtUtc };
                paths[filePath] = state;
            }

            state.LastObservedAtUtc = observedAtUtc;
            state.ObservedLoadCount++;
            state.Phase = PlaybackPhase.Pending;
            state.ConfirmUntilUtc = observedAtUtc + playbackConfirmationWindow;
            state.RecentUntilUtc = DateTime.MinValue;
            state.LastSourceObjectKind = sourceObjectKind;
            state.LastGamePath = gamePath;
            observedLoadCount = state.ObservedLoadCount;
            return true;
        }

        public PairSoundActivityInfo? GetActivityFor(TKey key, DateTime nowUtc)
        {
            if (!_tracked.TryGetValue(key, out var paths) || paths.Count == 0)
            {
                return null;
            }

            string? bestPath = null;
            PathState? bestState = null;
            foreach (var (path, state) in paths)
            {
                if (state.ObservedLoadCount == 0 ||
                    (state.Phase == PlaybackPhase.Recent && nowUtc > state.RecentUntilUtc))
                {
                    continue;
                }

                if (bestState is null ||
                    GetDisplayPriority(state.Phase) > GetDisplayPriority(bestState.Phase) ||
                    (GetDisplayPriority(state.Phase) == GetDisplayPriority(bestState.Phase) &&
                     state.LastObservedAtUtc > bestState.LastObservedAtUtc))
                {
                    bestPath = path;
                    bestState = state;
                }
            }

            if (bestState is null || bestPath is null)
            {
                return null;
            }

            return new PairSoundActivityInfo(bestState.LastSourceObjectKind, bestState.LastGamePath, bestPath,
                bestState.FirstObservedAtUtc, bestState.LastObservedAtUtc, bestState.ObservedLoadCount,
                bestState.Phase == PlaybackPhase.Playing);
        }

        public bool ApplyPlaybackSnapshot(IReadOnlySet<string> currentlyPlaying, DateTime observedAtUtc,
            Action<TKey, string>? onStopped = null)
        {
            var anyChanged = false;
            foreach (var (key, paths) in _tracked)
            {
                List<string>? expiredPaths = null;
                foreach (var (path, state) in paths)
                {
                    if (state.Phase == PlaybackPhase.Recent && observedAtUtc > state.RecentUntilUtc)
                    {
                        (expiredPaths ??= []).Add(path);
                        continue;
                    }

                    if (state.Phase == PlaybackPhase.Pending)
                    {
                        if (currentlyPlaying.Contains(path))
                        {
                            state.Phase = PlaybackPhase.Playing;
                            anyChanged = true;
                        }
                        else if (observedAtUtc >= state.ConfirmUntilUtc)
                        {
                            state.Phase = PlaybackPhase.Recent;
                            state.RecentUntilUtc = observedAtUtc + recentWindow;
                            anyChanged = true;
                        }

                        continue;
                    }

                    if (state.Phase != PlaybackPhase.Playing || currentlyPlaying.Contains(path))
                    {
                        continue;
                    }

                    state.Phase = PlaybackPhase.Recent;
                    state.RecentUntilUtc = observedAtUtc + recentWindow;
                    onStopped?.Invoke(key, path);
                    anyChanged = true;
                }

                if (expiredPaths is null)
                    continue;

                foreach (var path in expiredPaths)
                {
                    paths.Remove(path);
                }

                anyChanged = true;
            }

            return anyChanged;
        }

        private static int GetDisplayPriority(PlaybackPhase phase)
        {
            return phase switch
            {
                PlaybackPhase.Playing => 2,
                PlaybackPhase.Pending => 1,
                _                     => 0
            };
        }

        private enum PlaybackPhase
        {
            Pending,
            Playing,
            Recent
        }

        private sealed class PathState
        {
            public DateTime FirstObservedAtUtc;
            public DateTime LastObservedAtUtc;
            public int ObservedLoadCount;
            public PlaybackPhase Phase;
            public DateTime ConfirmUntilUtc;
            public DateTime RecentUntilUtc;
            public ObjectKind LastSourceObjectKind;
            public string LastGamePath = string.Empty;
        }
    }

    internal static class SoundPlaybackPathSet
    {
        public static bool AddIfPlaying(HashSet<string> paths, string? filePath, bool isPlaying)
        {
            if (!isPlaying ||
                string.IsNullOrWhiteSpace(filePath) ||
                !AssetPathClassifier.IsSoundPath(filePath))
            {
                return false;
            }

            return paths.Add(Normalize(filePath));
        }

        public static string Normalize(string path)
        {
            return path.Replace("\\", "/", StringComparison.Ordinal).ToLowerInvariant();
        }
    }
}
