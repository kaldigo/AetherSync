using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace LightlessSync.PlayerData.Pairs;

public readonly record struct PairPerformanceMetrics(
    long TriangleCount,
    long ApproximateVramBytes,
    long ApproximateEffectiveVramBytes,
    long ApproximateEffectiveTris);

/// <summary> caches runtime pair totals and persisted per hash metrics </summary>
public sealed class PairPerformanceMetricsCache : IDisposable, IMediatorSubscriber
{
    private sealed record PairCacheEntry(string DataHash, string PolicyKey, long Generation, PairPerformanceMetrics Metrics);
    private sealed record TextureCacheEntry(string EffectiveStamp, long OriginalBytes, long EffectiveBytes, long UpdatedUtcTicks);
    private sealed record ModelCacheEntry(string EffectiveStamp, long OriginalTriangles, long EffectiveTriangles, long UpdatedUtcTicks);

    private const string CsvSplit = "|";
    private const string MetricsVersionHeaderPrefix = "#lightless-performance-metrics-version:";
    private const int MetricsVersion = 1;
    private const int FlushIntervalMs = 2000;

    private readonly ConcurrentDictionary<string, PairCacheEntry> _pairCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TextureCacheEntry> _textureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ModelCacheEntry> _modelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<PairPerformanceMetricsCache> _logger;
    private readonly string _metricsCsvPath;
    private readonly Lock _fileWriteLock = new();
    private readonly Lock _reconcileTaskLock = new();
    private readonly Timer _flushTimer;
    private readonly FileCacheManager _fileCacheManager;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _loadTask;
    public LightlessMediator Mediator { get; }

    private int _dirty;
    private int _reconcileRequested;
    private int _reconcileWorkerRunning;
    private long _generation;
    private Task? _reconcileTask;
    private int _disposeState;

    public PairPerformanceMetricsCache(
        ILogger<PairPerformanceMetricsCache> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        LightlessMediator mediator)
    {
        _logger = logger;
        _fileCacheManager = fileCacheManager;
        Mediator = mediator;
        _metricsCsvPath = Path.Combine(configService.ConfigurationDirectory, "PairPerformanceMetrics.csv");
        _flushTimer = new Timer(FlushTimerCallback, null, Timeout.Infinite, Timeout.Infinite);

        _fileCacheManager.HashRemoved += OnFileCacheHashRemoved;
        Mediator.Subscribe<FileCacheInitializedMessage>(this, _ => QueueReconcileWithFileCache());
        _flushTimer.Change(FlushIntervalMs, FlushIntervalMs);
        _loadTask = Task.Run(LoadFromDiskAndReconcileAsync);
    }

    public bool TryGetMetrics(string ident, string dataHash, out PairPerformanceMetrics metrics)
        => TryGetMetrics(ident, dataHash, string.Empty, out metrics);

    public bool TryGetMetrics(string ident, string dataHash, string policyKey, out PairPerformanceMetrics metrics)
    {
        metrics = default;
        if (string.IsNullOrEmpty(ident) || string.IsNullOrEmpty(dataHash))
        {
            return false;
        }

        if (!_pairCache.TryGetValue(ident, out var entry))
        {
            return false;
        }

        if (!string.Equals(entry.DataHash, dataHash, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(entry.PolicyKey, policyKey ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        if (entry.Generation != Volatile.Read(ref _generation))
        {
            return false;
        }

        metrics = entry.Metrics;
        return true;
    }

    public void StoreMetrics(string ident, string dataHash, PairPerformanceMetrics metrics)
        => StoreMetrics(ident, dataHash, string.Empty, metrics);

    public void StoreMetrics(string ident, string dataHash, string policyKey, PairPerformanceMetrics metrics)
    {
        if (string.IsNullOrEmpty(ident) || string.IsNullOrEmpty(dataHash))
        {
            return;
        }

        _pairCache[ident] = new PairCacheEntry(
            dataHash,
            policyKey ?? string.Empty,
            Volatile.Read(ref _generation),
            metrics);
    }

    public bool TryGetTextureMetrics(string hash, string effectiveStamp, out long originalBytes, out long effectiveBytes)
    {
        originalBytes = 0;
        effectiveBytes = 0;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_textureCache.TryGetValue(hash, out var entry))
        {
            return false;
        }

        if (!string.Equals(entry.EffectiveStamp, effectiveStamp ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        originalBytes = entry.OriginalBytes;
        effectiveBytes = entry.EffectiveBytes;
        return originalBytes > 0;
    }

    public bool TryGetModelMetrics(string hash, string effectiveStamp, out long originalTriangles, out long effectiveTriangles)
    {
        originalTriangles = 0;
        effectiveTriangles = 0;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_modelCache.TryGetValue(hash, out var entry))
        {
            return false;
        }

        if (!string.Equals(entry.EffectiveStamp, effectiveStamp ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        originalTriangles = entry.OriginalTriangles;
        effectiveTriangles = entry.EffectiveTriangles;
        return originalTriangles >= 0;
    }

    public void StoreTextureMetrics(string hash, string effectiveStamp, long originalBytes, long effectiveBytes)
    {
        if (string.IsNullOrWhiteSpace(hash) || originalBytes <= 0)
        {
            return;
        }

        if (effectiveBytes <= 0)
        {
            effectiveBytes = originalBytes;
        }

        var normalizedStamp = effectiveStamp ?? string.Empty;
        if (_textureCache.TryGetValue(hash, out var existing)
            && string.Equals(existing.EffectiveStamp, normalizedStamp, StringComparison.Ordinal)
            && existing.OriginalBytes == originalBytes
            && existing.EffectiveBytes == effectiveBytes)
        {
            return;
        }

        var newEntry = new TextureCacheEntry(
            normalizedStamp,
            originalBytes,
            effectiveBytes,
            DateTime.UtcNow.Ticks);

        _textureCache[hash] = newEntry;
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _dirty, 1);
    }

    public void StoreModelMetrics(string hash, string effectiveStamp, long originalTriangles, long effectiveTriangles)
    {
        if (string.IsNullOrWhiteSpace(hash) || originalTriangles < 0)
        {
            return;
        }

        if (effectiveTriangles < 0)
        {
            effectiveTriangles = originalTriangles;
        }

        var normalizedStamp = effectiveStamp ?? string.Empty;
        if (_modelCache.TryGetValue(hash, out var existing)
            && string.Equals(existing.EffectiveStamp, normalizedStamp, StringComparison.Ordinal)
            && existing.OriginalTriangles == originalTriangles
            && existing.EffectiveTriangles == effectiveTriangles)
        {
            return;
        }

        var newEntry = new ModelCacheEntry(
            normalizedStamp,
            originalTriangles,
            effectiveTriangles,
            DateTime.UtcNow.Ticks);

        _modelCache[hash] = newEntry;
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _dirty, 1);
    }

    public void InvalidateTextureMetrics(IEnumerable<string> hashes)
    {
        InvalidateHashes(hashes, invalidateTexture: true, invalidateModel: false);
    }

    public void InvalidateModelMetrics(IEnumerable<string> hashes)
    {
        InvalidateHashes(hashes, invalidateTexture: false, invalidateModel: true);
    }

    public void Clear(string ident)
    {
        if (string.IsNullOrEmpty(ident))
        {
            return;
        }

        _pairCache.TryRemove(ident, out _);
    }

    public void ClearAll()
    {
        _pairCache.Clear();
    }

    private void InvalidateHashes(IEnumerable<string> hashes, bool invalidateTexture, bool invalidateModel)
    {
        var changed = false;
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            if (invalidateTexture && _textureCache.TryRemove(hash, out _))
            {
                changed = true;
            }

            if (invalidateModel && _modelCache.TryRemove(hash, out _))
            {
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _dirty, 1);
    }

    private void OnFileCacheHashRemoved(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        var changed = _textureCache.TryRemove(hash, out _);
        changed |= _modelCache.TryRemove(hash, out _);
        if (!changed)
        {
            return;
        }

        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _dirty, 1);
    }

    private void ReconcileWithFileCache()
    {
        try
        {
            var validHashes = _fileCacheManager.GetKnownFileHashesSnapshot();

            var removedAny = false;
            foreach (var hash in _textureCache.Keys)
            {
                if (validHashes.Contains(hash))
                {
                    continue;
                }

                _textureCache.TryRemove(hash, out _);
                removedAny = true;
            }

            foreach (var hash in _modelCache.Keys)
            {
                if (validHashes.Contains(hash))
                {
                    continue;
                }

                _modelCache.TryRemove(hash, out _);
                removedAny = true;
            }

            if (removedAny)
            {
                Interlocked.Increment(ref _generation);
                Volatile.Write(ref _dirty, 1);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to reconcile pair performance metrics with file cache");
        }
    }

    private async Task LoadFromDiskAndReconcileAsync()
    {
        try
        {
            await Task.Run(LoadFromDisk, _disposeCts.Token).ConfigureAwait(false);
            if (!_disposeCts.IsCancellationRequested && _fileCacheManager.IsInitialized)
            {
                QueueReconcileWithFileCache();
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private void QueueReconcileWithFileCache()
    {
        lock (_reconcileTaskLock)
        {
            if (_disposeState != 0 || _disposeCts.IsCancellationRequested)
            {
                return;
            }

            Volatile.Write(ref _reconcileRequested, 1);
            if (Interlocked.Exchange(ref _reconcileWorkerRunning, 1) != 0)
            {
                return;
            }

            _reconcileTask = Task.Run(RunQueuedReconcileAsync);
        }
    }

    private async Task RunQueuedReconcileAsync()
    {
        try
        {
            while (Interlocked.Exchange(ref _reconcileRequested, 0) != 0)
            {
                _disposeCts.Token.ThrowIfCancellationRequested();
                await _fileCacheManager.WaitForInitializationAsync(_disposeCts.Token).ConfigureAwait(false);
                ReconcileWithFileCache();
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to run queued pair performance metrics reconcile");
        }
        finally
        {
            Volatile.Write(ref _reconcileWorkerRunning, 0);
            if (!_disposeCts.IsCancellationRequested && Volatile.Read(ref _reconcileRequested) != 0)
            {
                QueueReconcileWithFileCache();
            }
        }
    }

    private void FlushTimerCallback(object? state)
    {
        _ = state;
        FlushPendingChanges();
    }

    private void FlushPendingChanges()
        => FlushPendingChanges(force: false);

    private void FlushPendingChanges(bool force)
    {
        if ((!force && Volatile.Read(ref _disposeState) != 0) || Volatile.Read(ref _dirty) == 0)
        {
            return;
        }

        try
        {
            lock (_fileWriteLock)
            {
                if ((!force && Volatile.Read(ref _disposeState) != 0) || Volatile.Read(ref _dirty) == 0)
                {
                    return;
                }

                var generation = Volatile.Read(ref _generation);
                var textureEntries = _textureCache.Snapshot();
                var modelEntries = _modelCache.Snapshot();
                Directory.CreateDirectory(Path.GetDirectoryName(_metricsCsvPath)!);

                var sb = new StringBuilder();
                sb.AppendLine($"{MetricsVersionHeaderPrefix}{MetricsVersion}");

                foreach (var entry in textureEntries.OrderBy(static kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append("tex").Append(CsvSplit)
                        .Append(entry.Key).Append(CsvSplit)
                        .Append(entry.Value.OriginalBytes.ToString(CultureInfo.InvariantCulture)).Append(CsvSplit)
                        .Append(entry.Value.EffectiveBytes.ToString(CultureInfo.InvariantCulture)).Append(CsvSplit)
                        .Append(EncodeStamp(entry.Value.EffectiveStamp)).Append(CsvSplit)
                        .Append(entry.Value.UpdatedUtcTicks.ToString(CultureInfo.InvariantCulture))
                        .AppendLine();
                }

                foreach (var entry in modelEntries.OrderBy(static kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append("mdl").Append(CsvSplit)
                        .Append(entry.Key).Append(CsvSplit)
                        .Append(entry.Value.OriginalTriangles.ToString(CultureInfo.InvariantCulture)).Append(CsvSplit)
                        .Append(entry.Value.EffectiveTriangles.ToString(CultureInfo.InvariantCulture)).Append(CsvSplit)
                        .Append(EncodeStamp(entry.Value.EffectiveStamp)).Append(CsvSplit)
                        .Append(entry.Value.UpdatedUtcTicks.ToString(CultureInfo.InvariantCulture))
                        .AppendLine();
                }

                File.WriteAllText(_metricsCsvPath, sb.ToString());
                if (generation == Volatile.Read(ref _generation))
                {
                    Volatile.Write(ref _dirty, 0);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush pair performance metrics cache");
        }
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_metricsCsvPath))
        {
            return;
        }

        try
        {
            var lines = File.ReadAllLines(_metricsCsvPath);
            if (lines.Length == 0)
            {
                return;
            }

            var startIndex = 0;
            if (lines[0].StartsWith(MetricsVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(
                    lines[0].AsSpan(MetricsVersionHeaderPrefix.Length),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedVersion)
                    || parsedVersion != MetricsVersion)
                {
                    _logger.LogWarning("Unsupported pair performance metrics cache version in {Path}; ignoring file", _metricsCsvPath);
                    return;
                }

                startIndex = 1;
            }

            for (var index = startIndex; index < lines.Length; index++)
            {
                var line = lines[index];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var split = line.Split(CsvSplit, StringSplitOptions.None);
                if (split.Length < 6)
                {
                    continue;
                }

                var kind = split[0];
                var hash = split[1];
                if (string.IsNullOrWhiteSpace(hash))
                {
                    continue;
                }

                var stamp = DecodeStamp(split[4]);
                _ = long.TryParse(split[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var updatedTicks);

                if (string.Equals(kind, "tex", StringComparison.OrdinalIgnoreCase))
                {
                    if (!long.TryParse(split[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var originalBytes))
                    {
                        continue;
                    }

                    if (!long.TryParse(split[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var effectiveBytes))
                    {
                        continue;
                    }

                    _textureCache.TryAdd(hash, new TextureCacheEntry(stamp, originalBytes, effectiveBytes, updatedTicks));
                    continue;
                }

                if (string.Equals(kind, "mdl", StringComparison.OrdinalIgnoreCase))
                {
                    if (!long.TryParse(split[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var originalTriangles))
                    {
                        continue;
                    }

                    if (!long.TryParse(split[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var effectiveTriangles))
                    {
                        continue;
                    }

                    _modelCache.TryAdd(hash, new ModelCacheEntry(stamp, originalTriangles, effectiveTriangles, updatedTicks));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load pair performance metrics cache from {Path}", _metricsCsvPath);
        }
    }

    private static string EncodeStamp(string stamp)
    {
        if (string.IsNullOrEmpty(stamp))
        {
            return string.Empty;
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(stamp));
    }

    private static string DecodeStamp(string encoded)
    {
        if (string.IsNullOrEmpty(encoded))
        {
            return string.Empty;
        }

        try
        {
            var bytes = Convert.FromBase64String(encoded);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _fileCacheManager.HashRemoved -= OnFileCacheHashRemoved;
        Mediator.Unsubscribe<FileCacheInitializedMessage>(this);
        _flushTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _disposeCts.Cancel();

        Task? reconcileTask;
        lock (_reconcileTaskLock)
        {
            reconcileTask = _reconcileTask;
        }

        try
        {
            if (reconcileTask is null)
            {
                _loadTask.GetAwaiter().GetResult();
            }
            else
            {
                Task.WhenAll(_loadTask, reconcileTask).GetAwaiter().GetResult();
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }

        FlushPendingChanges(force: true);
        _flushTimer.Dispose();
        _disposeCts.Dispose();
    }
}
