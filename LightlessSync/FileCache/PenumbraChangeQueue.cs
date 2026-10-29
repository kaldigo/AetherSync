namespace LightlessSync.FileCache
{
    internal enum PenumbraRetryStatus
    {
        Obsolete,
        Completed,
        Scheduled,
        Stopped,
    }

    internal readonly record struct PenumbraScopeWork(string Path, long Version, IReadOnlySet<string> RefreshPaths);
    internal readonly record struct PenumbraScopeMove(string PreviousPath, string CurrentPath);
    internal readonly record struct PenumbraChanges(
        PenumbraScopeWork[] Scopes,
        PenumbraScopeMove[] Moves,
        bool RequiresReconciliation)
    {
        public bool IsEmpty => Scopes.Length == 0 && Moves.Length == 0 && !RequiresReconciliation;
    }

    /// <summary> keeps fresh mod changes separate from delayed, bounded retries </summary>
    internal sealed class PenumbraChangeQueue
    {
        private const int DiagnosticScopeLimit = 100;
        private const int DiagnosticFailureLimit = 10;
        private const int InvalidNameHResult = unchecked((int)0x8007007B);
        private const int BadPathnameHResult = unchecked((int)0x800700A1);
        private const int NoUnicodeTranslationHResult = unchecked((int)0x80070459);
        private static readonly TimeSpan ChangeDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan[] ScopeRetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
        private static readonly TimeSpan[] RootRetryDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

        private readonly Lock _lock = new();
        private readonly Dictionary<string, ScopeState> _scopes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<PenumbraScopeMove> _moves = [];
        private ScopeState? _reconciliation;
        private DateTimeOffset? _movesDueAt;
        private long _version;

        public void AddScope(string path, string? refreshPath, DateTimeOffset now)
        {
            lock (_lock)
            {
                AddScopeCore(path, refreshPath, now);
            }
        }

        public void EnqueueMove(string previousPath, string currentPath, DateTimeOffset now)
        {
            lock (_lock)
            {
                _moves.Add(new(previousPath, currentPath));
                _movesDueAt ??= now + ChangeDelay;
                AddScopeCore(previousPath, null, now);
                AddScopeCore(currentPath, null, now);
            }
        }

        public PenumbraScopeWork BeginScope(string path)
        {
            lock (_lock)
            {
                return TakeScope(path, RestartScope(path));
            }
        }

        public bool IsCurrent(PenumbraScopeWork work)
        {
            lock (_lock)
            {
                return _scopes.TryGetValue(work.Path, out var state) && state.Version == work.Version;
            }
        }

        public PenumbraRetryStatus CompleteScope(
            PenumbraScopeWork work,
            IReadOnlyList<FileInventoryFailure> failures,
            DateTimeOffset now)
        {
            lock (_lock)
            {
                if (!_scopes.TryGetValue(work.Path, out var state) || state.Version != work.Version)
                {
                    return PenumbraRetryStatus.Obsolete;
                }

                if (failures.Count == 0)
                {
                    _scopes.Remove(work.Path);
                    return PenumbraRetryStatus.Completed;
                }

                state.LastFailure = CaptureFailures(failures, now);
                HashSet<string> failedPaths = new(StringComparer.OrdinalIgnoreCase);
                var canRetry = false;
                foreach (var failure in failures)
                {
                    failedPaths.Add(failure.Path);
                    canRetry |= CanRetry(failure.Error);
                }

                if (!failedPaths.Contains(work.Path))
                {
                    state.RefreshPaths.IntersectWith(failedPaths);
                }

                if (canRetry && ScheduleRetry(state, ScopeRetryDelays, now))
                {
                    return PenumbraRetryStatus.Scheduled;
                }

                state.DueAt = null;
                state.RetryStopped = true;
                return PenumbraRetryStatus.Stopped;
            }
        }

        public long BeginReconciliation(bool isRetry)
        {
            lock (_lock)
            {
                if (!isRetry || _reconciliation is null)
                {
                    _reconciliation = new() { Version = ++_version };
                }

                _reconciliation.DueAt = null;
                _reconciliation.RetryStopped = false;
                return _reconciliation.Version;
            }
        }

        public PenumbraRetryStatus CompleteReconciliation(long version, Exception? error, DateTimeOffset now)
        {
            lock (_lock)
            {
                if (_reconciliation is null || _reconciliation.Version != version)
                {
                    return PenumbraRetryStatus.Obsolete;
                }

                if (error is null)
                {
                    _reconciliation = null;
                    return PenumbraRetryStatus.Completed;
                }

                _reconciliation.LastFailure = CaptureFailures([new(string.Empty, error)], now);
                if (CanRetry(error) && ScheduleRetry(_reconciliation, RootRetryDelays, now))
                {
                    return PenumbraRetryStatus.Scheduled;
                }

                _reconciliation.DueAt = null;
                _reconciliation.RetryStopped = true;
                return PenumbraRetryStatus.Stopped;
            }
        }

        public Dictionary<string, object?> GetDiagnosticInfo(DateTimeOffset now, string? rootPath)
        {
            lock (_lock)
            {
                var scopes = _scopes.OrderByDescending(entry => entry.Value.LastFailure is not null)
                    .Take(DiagnosticScopeLimit)
                    .Select(entry => GetScopeDiagnosticInfo(entry.Key, entry.Value)).ToArray();
                return new()
                {
                    ["trackedScopeCount"] = _scopes.Count,
                    ["queuedScopeCount"] = _scopes.Values.Count(state => state.DueAt is not null),
                    ["processingScopeCount"] = _scopes.Values.Count(state => state.DueAt is null && !state.RetryStopped),
                    ["stoppedScopeCount"] = _scopes.Values.Count(state => state.RetryStopped),
                    ["pendingMoveCount"] = _moves.Count,
                    ["nextWorkInSeconds"] = GetDelay(now)?.TotalSeconds,
                    ["rootReconciliation"] = _reconciliation is null ? null : GetScopeDiagnosticInfo(rootPath, _reconciliation),
                    ["scopeSampleLimit"] = DiagnosticScopeLimit,
                    ["scopesTruncated"] = scopes.Length < _scopes.Count,
                    ["scopes"] = scopes,
                };
            }
        }

        public TimeSpan? GetDelay(DateTimeOffset now)
        {
            lock (_lock)
            {
                var dueAt = Earlier(_reconciliation?.DueAt, _movesDueAt);
                foreach (var state in _scopes.Values)
                {
                    dueAt = Earlier(dueAt, state.DueAt);
                }

                return dueAt is { } next ? (next > now ? next - now : TimeSpan.Zero) : null;
            }
        }

        public PenumbraChanges Drain(DateTimeOffset now)
        {
            lock (_lock)
            {
                if (_reconciliation?.DueAt is { } rootDue && rootDue <= now)
                {
                    _reconciliation.DueAt = null;
                    return new([], [], true);
                }

                List<PenumbraScopeWork> scopes = [];
                foreach (var entry in _scopes)
                {
                    if (entry.Value.DueAt is { } dueAt && dueAt <= now)
                    {
                        scopes.Add(TakeScope(entry.Key, entry.Value));
                    }
                }

                PenumbraScopeMove[] moves = [];
                if (_movesDueAt is { } moveDue && moveDue <= now)
                {
                    moves = [.. _moves];
                    _moves.Clear();
                    _movesDueAt = null;
                }

                return new([.. scopes], moves, false);
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _scopes.Clear();
                _moves.Clear();
                _movesDueAt = null;
                _reconciliation = null;
            }
        }

        private void AddScopeCore(string path, string? refreshPath, DateTimeOffset now)
        {
            var state = RestartScope(path);
            state.DueAt = Earlier(state.DueAt, now + ChangeDelay);
            if (refreshPath is not null)
            {
                state.RefreshPaths.Add(refreshPath);
            }
        }

        private ScopeState RestartScope(string path)
        {
            if (!_scopes.TryGetValue(path, out var state))
            {
                state = new();
                _scopes.Add(path, state);
            }

            state.Version = ++_version;
            state.RetryCount = 0;
            state.RetryStopped = false;
            return state;
        }

        private static FailureSnapshot CaptureFailures(IReadOnlyList<FileInventoryFailure> failures, DateTimeOffset now)
        {
            FailureDetail[] sample = new FailureDetail[Math.Min(failures.Count, DiagnosticFailureLimit)];
            for (var index = 0; index < sample.Length; index++)
            {
                var failure = failures[index];
                sample[index] = new(failure.Path, failure.Error?.GetType().Name, failure.Error?.Message, failure.Error?.HResult);
            }

            return new(now, failures.Count, sample);
        }

        private static Dictionary<string, object?> GetScopeDiagnosticInfo(string? path, ScopeState state)
        {
            return new()
            {
                ["path"] = path,
                ["state"] = state.RetryStopped ? "Stopped" : state.DueAt is null ? "Processing"
                    : state.RetryCount > 0 ? "RetryScheduled" : "Pending",
                ["scheduledRetryCount"] = state.RetryCount,
                ["nextAttemptAt"] = state.DueAt,
                ["pendingRefreshPathCount"] = state.RefreshPaths.Count,
                ["lastFailureAt"] = state.LastFailure?.At,
                ["lastFailureCount"] = state.LastFailure?.Count ?? 0,
                ["failureSampleLimit"] = DiagnosticFailureLimit,
                ["failuresTruncated"] = state.LastFailure is { } lastFailure && lastFailure.Count > lastFailure.Sample.Length,
                ["failures"] = state.LastFailure?.Sample.Select(failure => new Dictionary<string, object?>
                {
                    ["path"] = string.IsNullOrEmpty(failure.Path) ? path : failure.Path,
                    ["errorType"] = failure.ErrorType,
                    ["message"] = failure.Message,
                    ["hResult"] = failure.HResult,
                }).ToArray() ?? [],
            };
        }

        private static PenumbraScopeWork TakeScope(string path, ScopeState state)
        {
            state.DueAt = null;
            return new(path, state.Version, new HashSet<string>(state.RefreshPaths, StringComparer.OrdinalIgnoreCase));
        }

        private static DateTimeOffset? Earlier(DateTimeOffset? first, DateTimeOffset? second)
            => first is null || second < first ? second : first;

        private static bool CanRetry(Exception? error)
            => error is null || error is IOException and not PathTooLongException
                && error.HResult is not (InvalidNameHResult or BadPathnameHResult or NoUnicodeTranslationHResult);

        private static bool ScheduleRetry(ScopeState state, TimeSpan[] delays, DateTimeOffset now)
        {
            if (state.RetryCount == delays.Length)
            {
                return false;
            }

            state.DueAt = now + delays[state.RetryCount++];
            return true;
        }

        private sealed class ScopeState
        {
            public long Version;
            public int RetryCount;
            public DateTimeOffset? DueAt;
            public bool RetryStopped;
            public FailureSnapshot? LastFailure;
            public readonly HashSet<string> RefreshPaths = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed record FailureSnapshot(DateTimeOffset At, int Count, FailureDetail[] Sample);
        private readonly record struct FailureDetail(string Path, string? ErrorType, string? Message, int? HResult);
    }
}
