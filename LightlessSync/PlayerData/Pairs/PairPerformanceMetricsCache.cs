using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Buffers;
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
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
            var removedAny = false;
            foreach (var hash in _textureCache.Keys)
            {
                if (_fileCacheManager.ContainsFileHash(hash))
                {
                    continue;
                }

                _textureCache.TryRemove(hash, out _);
                removedAny = true;
            }

            foreach (var hash in _modelCache.Keys)
            {
                if (_fileCacheManager.ContainsFileHash(hash))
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
                var tempPath = _metricsCsvPath + ".tmp";

                using (var writer = new StreamWriter(tempPath, append: false, Utf8NoBom, 64 * 1024))
                {
                    writer.Write(MetricsVersionHeaderPrefix);
                    writer.WriteLine(MetricsVersion);

                    foreach (var entry in textureEntries.OrderBy(static kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        WriteMetricLine(
                            writer,
                            "tex",
                            entry.Key,
                            entry.Value.OriginalBytes,
                            entry.Value.EffectiveBytes,
                            entry.Value.EffectiveStamp,
                            entry.Value.UpdatedUtcTicks);
                    }

                    foreach (var entry in modelEntries.OrderBy(static kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        WriteMetricLine(
                            writer,
                            "mdl",
                            entry.Key,
                            entry.Value.OriginalTriangles,
                            entry.Value.EffectiveTriangles,
                            entry.Value.EffectiveStamp,
                            entry.Value.UpdatedUtcTicks);
                    }
                }

                File.Move(tempPath, _metricsCsvPath, overwrite: true);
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
            using var stream = new FileStream(
                _metricsCsvPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 64 * 1024);

            var line = reader.ReadLine();
            if (line is null)
            {
                return;
            }

            if (line.StartsWith(MetricsVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(
                    line.AsSpan(MetricsVersionHeaderPrefix.Length),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedVersion)
                    || parsedVersion != MetricsVersion)
                {
                    _logger.LogWarning("Unsupported pair performance metrics cache version in {Path}; ignoring file", _metricsCsvPath);
                    return;
                }
            }
            else
            {
                LoadMetricLine(line);
            }

            while ((line = reader.ReadLine()) is not null)
            {
                LoadMetricLine(line);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load pair performance metrics cache from {Path}", _metricsCsvPath);
        }
    }

    private void LoadMetricLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        var remaining = line.AsSpan();
        if (!TryTakeField(ref remaining, out var kind)
            || !TryTakeField(ref remaining, out var hashSpan)
            || !TryTakeField(ref remaining, out var originalSpan)
            || !TryTakeField(ref remaining, out var effectiveSpan)
            || !TryTakeField(ref remaining, out var stampSpan)
            || hashSpan.IsWhiteSpace())
        {
            return;
        }

        var hash = hashSpan.ToString();
        var stamp = DecodeStamp(stampSpan);
        _ = long.TryParse(remaining, NumberStyles.Integer, CultureInfo.InvariantCulture, out var updatedTicks);

        if (!long.TryParse(originalSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var original)
            || !long.TryParse(effectiveSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var effective))
        {
            return;
        }

        if (kind.Equals("tex", StringComparison.OrdinalIgnoreCase))
            _textureCache.TryAdd(hash, new TextureCacheEntry(stamp, original, effective, updatedTicks));
        else if (kind.Equals("mdl", StringComparison.OrdinalIgnoreCase))
            _modelCache.TryAdd(hash, new ModelCacheEntry(stamp, original, effective, updatedTicks));
    }

    private static bool TryTakeField(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> field)
    {
        var separator = remaining.IndexOf(CsvSplit[0]);
        if (separator < 0)
        {
            field = default;
            return false;
        }

        field = remaining[..separator];
        remaining = remaining[(separator + 1)..];
        return true;
    }

    private static void WriteMetricLine(
        TextWriter writer,
        string kind,
        string hash,
        long original,
        long effective,
        string stamp,
        long updatedTicks)
    {
        writer.Write(kind);
        writer.Write(CsvSplit);
        writer.Write(hash);
        writer.Write(CsvSplit);
        writer.Write(original.ToString(CultureInfo.InvariantCulture));
        writer.Write(CsvSplit);
        writer.Write(effective.ToString(CultureInfo.InvariantCulture));
        writer.Write(CsvSplit);
        writer.Write(EncodeStamp(stamp));
        writer.Write(CsvSplit);
        writer.WriteLine(updatedTicks.ToString(CultureInfo.InvariantCulture));
    }

    private static string EncodeStamp(string stamp)
    {
        if (string.IsNullOrEmpty(stamp))
        {
            return string.Empty;
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(stamp));
    }

    private static string DecodeStamp(ReadOnlySpan<char> encoded)
    {
        if (encoded.IsEmpty)
        {
            return string.Empty;
        }

        var maximumLength = (encoded.Length / 4 * 3) + 2;
        if (maximumLength <= 512)
        {
            Span<byte> bytes = stackalloc byte[maximumLength];
            return DecodeStamp(encoded, bytes);
        }

        var rented = ArrayPool<byte>.Shared.Rent(maximumLength);
        try
        {
            return DecodeStamp(encoded, rented);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string DecodeStamp(ReadOnlySpan<char> encoded, Span<byte> bytes)
        => Convert.TryFromBase64Chars(encoded, bytes, out var written)
            ? Encoding.UTF8.GetString(bytes[..written])
            : string.Empty;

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
