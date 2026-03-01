using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.FileCache;

#pragma warning disable MA0048
public enum BtrfsCompressionAlgorithm
{
    None = 0,
    Zstd = 1,
    Lzo = 2,
}

public sealed class BtrfsCompressionManager
{
    private readonly ILogger<BtrfsCompressionManager> _logger;
    private readonly Dictionary<string, string> _pathCache = new(StringComparer.OrdinalIgnoreCase);

    private const BtrfsCompressionAlgorithm _defaultAlgorithm = BtrfsCompressionAlgorithm.Lzo;

    /// <summary>
    /// The storage directory this manager operates on, set by Initialize().
    /// </summary>
    private string? _storageDirectory;

    public BtrfsCompressionManager(ILogger<BtrfsCompressionManager> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Current compression algorithm on the storage directory.
    /// Null if not initialized or if reading the property failed.
    /// May briefly reflect an optimistic value during ApplyCompression
    /// before being reconciled with the filesystem.
    /// </summary>
    public BtrfsCompressionAlgorithm? CurrentAlgorithm { get; private set; }

    /// <summary>
    /// Whether the manager has been initialized with a btrfs storage directory.
    /// </summary>
    public bool IsAvailable => _storageDirectory != null;

    /// <summary>
    /// Whether compression is currently enabled (any algorithm other than None).
    /// </summary>
    public bool IsCompressionEnabled => CurrentAlgorithm is not null and not BtrfsCompressionAlgorithm.None;

    /// <summary>
    /// The Linux-native path to the storage directory (e.g. /data/lightless).
    /// Null if not initialized.
    /// </summary>
    public string? LinuxPath { get; private set; }

    /// <summary>
    /// Called by CacheMonitor when btrfs storage is detected. Reads the current
    /// compression state from the filesystem.
    /// </summary>
    public void Initialize(string storageDirectory)
    {
        _storageDirectory = storageDirectory;
        LinuxPath = LinuxProcessHelper.ResolvePaths(storageDirectory).linuxPath;
        Refresh();
    }

    /// <summary>
    /// Enable or disable compression using the default algorithm.
    /// </summary>
    public Task SetEnabled(bool enabled, Action<string>? onError = null)
        => ApplyCompression(enabled ? _defaultAlgorithm : BtrfsCompressionAlgorithm.None, onError);

    /// <summary>
    /// Apply a compression algorithm change. Sets the state optimistically,
    /// applies the change in the background, then reconciles with the filesystem.
    /// </summary>
    public Task ApplyCompression(BtrfsCompressionAlgorithm algorithm, Action<string>? onError = null)
    {
        if (_storageDirectory == null) return Task.CompletedTask;

        // Optimistic update so any settings UIs don't flicker
        CurrentAlgorithm = algorithm;

        return Task.Run(() =>
        {
            try
            {
                SetDirectoryCompression(_storageDirectory, algorithm);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply btrfs compression to {path}", _storageDirectory);
                onError?.Invoke($"Failed to set compression: {ex.Message}");
            }
            finally
            {
                Refresh();
            }
        });
    }

    /// <summary>
    /// Re-read the compression state from the filesystem.
    /// </summary>
    public void Refresh()
    {
        if (_storageDirectory == null) return;

        try
        {
            CurrentAlgorithm = GetDirectoryCompression(_storageDirectory);
            if (CurrentAlgorithm == null)
                _logger.LogInformation("Btrfs compression on storage directory uses an unrecognized algorithm — will show as disabled in UI");
            else
                _logger.LogDebug("Btrfs compression state: {algo}", CurrentAlgorithm);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read btrfs compression state");
            CurrentAlgorithm = null;
        }
    }

    /// <summary>
    /// Compress and defragment all existing files in the storage directory.
    /// </summary>
    public void CompressExistingFiles(CancellationToken token)
    {
        if (_storageDirectory == null)
            throw new InvalidOperationException("BtrfsCompressionManager not initialized");

        var quotedPath = QuotedLinuxPath(_storageDirectory);
        var algorithm = CurrentAlgorithm ?? _defaultAlgorithm;
        var algoValue = AlgorithmToPropertyValue(algorithm);
        var (ok, _, stderr, exitCode) = LinuxProcessHelper.RunShell(
            $"btrfs filesystem defragment -r -c{algoValue} {quotedPath}",
            token: token, timeout: Timeout.InfiniteTimeSpan);

        if (!ok)
        {
            throw new InvalidOperationException(
                $"Failed to btrfs defragment {quotedPath}: exit code {exitCode}, stderr {stderr}");
        }
    }

    private static string AlgorithmToPropertyValue(BtrfsCompressionAlgorithm algorithm) => algorithm switch
    {
        BtrfsCompressionAlgorithm.None => "none",
        // default is zstd:3. note: setting level is unsupported in `btrfs property set ...` CLI
        BtrfsCompressionAlgorithm.Zstd => "zstd",
        BtrfsCompressionAlgorithm.Lzo => "lzo",
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown compression algorithm"),
    };

    /// <summary>
    /// Resolve a path to a Linux-native path if running under Wine, shell-quoted.
    /// Cached because this is expensive (it forks and calls a binary...)
    /// </summary>
    private string QuotedLinuxPath(string path)
    {
        if (_pathCache.TryGetValue(path, out var cached))
            return cached;

        var quoted = LinuxProcessHelper.QuoteSingle(LinuxProcessHelper.ResolvePaths(path).linuxPath);
        _pathCache[path] = quoted;
        return quoted;
    }

    private BtrfsCompressionAlgorithm? GetDirectoryCompression(string path)
    {
        var quotedPath = QuotedLinuxPath(path);
        var (ok, stdout, stderr, exitCode) = LinuxProcessHelper.RunShell(
            $"btrfs property get {quotedPath} compression",
            timeout: TimeSpan.FromSeconds(5));

        _logger.LogDebug("btrfs property get {path}: ok={ok}, exit={exitCode}, stdout='{stdout}', stderr='{stderr}'",
            quotedPath, ok, exitCode, stdout.Trim(), stderr.Trim());

        // Output format: "compression=zstd\n", or empty when unset.
        // Parse stdout regardless of exit code. Wine can report -1 even on success.
        var value = stdout.Trim();
        const string prefix = "compression=";
        if (value.StartsWith(prefix, StringComparison.Ordinal))
            value = value[prefix.Length..];
        else if (!string.IsNullOrEmpty(value))
        {
            _logger.LogWarning("btrfs property get returned unexpected output for {path}: '{output}'",
                quotedPath, value);
            return null;
        }

        if (!string.IsNullOrEmpty(value))
        {
            return value switch
            {
                "none" => BtrfsCompressionAlgorithm.None,
                "zstd" => BtrfsCompressionAlgorithm.Zstd,
                "lzo" => BtrfsCompressionAlgorithm.Lzo,
                _ => null, // zlib or anything else we don't support configuring
            };
        }

        // Empty stdout: either compression is unset (success) or the command failed
        if (!ok && !string.IsNullOrWhiteSpace(stderr))
        {
            _logger.LogWarning("btrfs property get failed for {path}: exit {exitCode}, stderr '{stderr}'",
                quotedPath, exitCode, stderr);
            return null;
        }

        return BtrfsCompressionAlgorithm.None;
    }

    private void SetDirectoryCompression(string path, BtrfsCompressionAlgorithm algorithm)
    {
        var quotedPath = QuotedLinuxPath(path);
        var algoValue = AlgorithmToPropertyValue(algorithm);
        var (ok, _, stderr, exitCode) = LinuxProcessHelper.RunShell(
            $"btrfs property set {quotedPath} compression {algoValue}");

        if (!ok)
        {
            throw new InvalidOperationException(
                $"Failed to set btrfs compression on {quotedPath}: exit code {exitCode}, stderr {stderr}");
        }
    }
}
