using System.Collections.Concurrent;

namespace LightlessSync.WebAPI.Files;

public sealed record ShardHealthSnapshot(
    string Host,
    double SmoothedBytesPerSecond,
    int FailureCount,
    DateTime LastFailureUtc,
    string? LastFailureReason,
    bool IsBlacklisted,
    double Score);

public sealed class ShardHealthTracker
{
    public static readonly TimeSpan HostBlacklistDuration = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan MinimumBandwidthSampleDuration = TimeSpan.FromMilliseconds(50);
    private const long MinimumBandwidthSampleBytes = 128 * 1024;
    private const double BandwidthSampleWeight = 0.5;

    private sealed class HostHealth
    {
        public double SmoothedBytesPerSecond;
        public DateTime LastFailureUtc;
        public int FailureCount;
        public string? LastFailureReason;
        public object SyncRoot { get; } = new();
    }

    private readonly ConcurrentDictionary<string, HostHealth> _hostHealth = new(StringComparer.OrdinalIgnoreCase);

    public double GetHostScore(string url)
    {
        var hostKey = GetHostKey(url);
        if (string.IsNullOrEmpty(hostKey))
            return 0;

        var health = _hostHealth.GetOrAdd(hostKey, _ => new HostHealth());
        lock (health.SyncRoot)
        {
            if (health.LastFailureUtc != default && DateTime.UtcNow - health.LastFailureUtc < HostBlacklistDuration)
                return 0;

            var rate = health.SmoothedBytesPerSecond;
            if (rate <= 0)
                rate = 1;

            var penalty = 1.0 / (1 + Math.Max(0, health.FailureCount));
            return rate * penalty;
        }
    }

    public void RecordSuccess(string url, long bytes, TimeSpan duration)
    {
        if (bytes <= 0 || duration <= TimeSpan.Zero)
            return;

        var hostKey = GetHostKey(url);
        if (string.IsNullOrEmpty(hostKey))
            return;

        var health = _hostHealth.GetOrAdd(hostKey, _ => new HostHealth());
        lock (health.SyncRoot)
        {
            if (bytes >= MinimumBandwidthSampleBytes && duration >= MinimumBandwidthSampleDuration)
            {
                var rate = bytes / duration.TotalSeconds;
                health.SmoothedBytesPerSecond = health.SmoothedBytesPerSecond <= 0
                    ? rate
                    : (health.SmoothedBytesPerSecond * (1 - BandwidthSampleWeight)) + (rate * BandwidthSampleWeight);
            }

            health.FailureCount = 0;
            health.LastFailureUtc = default;
            health.LastFailureReason = null;
        }
    }

    public void RecordFailure(string url, Exception? ex = null)
    {
        var hostKey = GetHostKey(url);
        if (string.IsNullOrEmpty(hostKey))
            return;

        var health = _hostHealth.GetOrAdd(hostKey, _ => new HostHealth());
        lock (health.SyncRoot)
        {
            health.LastFailureUtc = DateTime.UtcNow;
            health.FailureCount++;
            health.LastFailureReason = FormatFailureReason(ex);
        }
    }

    public IReadOnlyList<ShardHealthSnapshot> GetSnapshot()
    {
        var now = DateTime.UtcNow;
        var results = new List<ShardHealthSnapshot>();

        foreach (var kvp in _hostHealth)
        {
            var host = kvp.Key;
            var health = kvp.Value;
            lock (health.SyncRoot)
            {
                var isBlacklisted = health.LastFailureUtc != default
                    && now - health.LastFailureUtc < HostBlacklistDuration;
                var score = isBlacklisted ? 0 : GetScoreFromHealth(health);
                results.Add(new ShardHealthSnapshot(
                    host,
                    health.SmoothedBytesPerSecond,
                    health.FailureCount,
                    health.LastFailureUtc,
                    health.LastFailureReason,
                    isBlacklisted,
                    score));
            }
        }

        return results;
    }

    private static string? GetHostKey(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        return uri.Authority;
    }

    private static double GetScoreFromHealth(HostHealth health)
    {
        var rate = health.SmoothedBytesPerSecond;
        if (rate <= 0)
            rate = 1;

        var penalty = 1.0 / (1 + Math.Max(0, health.FailureCount));
        return rate * penalty;
    }

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var snapshot = GetSnapshot();
        return new Dictionary<string, object?>
        {
            ["shards"] = snapshot.Select(s => new Dictionary<string, object?>
            {
                ["host"] = s.Host,
                ["smoothedBytesPerSecond"] = s.SmoothedBytesPerSecond,
                ["failureCount"] = s.FailureCount,
                ["lastFailureUtc"] = s.LastFailureUtc == default ? null : s.LastFailureUtc.ToString("O"),
                ["lastFailureReason"] = s.LastFailureReason,
                ["isBlacklisted"] = s.IsBlacklisted,
                ["score"] = s.Score,
            }).ToList(),
        };
    }

    private static string? FormatFailureReason(Exception? ex)
    {
        if (ex == null)
            return null;

        return ex switch
        {
            TimeoutException => "Timeout",
            TaskCanceledException => "TaskCanceled",
            InvalidDataException => "InvalidData",
            HttpRequestException hre when hre.StatusCode.HasValue
                => $"HttpRequestException ({(int)hre.StatusCode.Value})",
            HttpRequestException => "HttpRequestException",
            _ => ex.GetType().Name
        };
    }
}