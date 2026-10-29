using LightlessSync.Platform;
using Microsoft.Extensions.Logging;

namespace LightlessSync.FileCache;

#pragma warning disable MA0048
public enum BtrfsCompressionAlgorithm
{
    None = 0,
    Zstd = 1,
    Lzo = 2,
}

public enum BtrfsCliStatus
{
    Unknown = 0,
    Available = 1,
    NotFound = 2,
    NotPermitted = 3,
    Failed = 4,
}

public sealed class BtrfsCompressionManager
{
    private readonly ILogger<BtrfsCompressionManager> _logger;
    private readonly IPlatformPaths _paths;
    private readonly IUnixCommandRunner _commands;

    private const BtrfsCompressionAlgorithm _defaultAlgorithm = BtrfsCompressionAlgorithm.Lzo;

    /// <summary>
    /// The storage directory this manager operates on, set by Initialize().
    /// </summary>
    private string? _storageDirectory;

    public BtrfsCompressionManager(ILogger<BtrfsCompressionManager> logger, IPlatformPaths paths, IUnixCommandRunner commands)
    {
        _logger = logger;
        _paths = paths;
        _commands = commands;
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
    /// Whether the btrfs CLI binary is available and working.
    /// </summary>
    public BtrfsCliStatus CliStatus { get; private set; } = BtrfsCliStatus.Unknown;

    /// <summary>
    /// Diagnostic detail when CliStatus is Failed. Null otherwise.
    /// </summary>
    public string? FailureDetail { get; private set; }

    /// <summary>
    /// Whether we can actually run btrfs CLI commands (filesystem is btrfs AND CLI works).
    /// </summary>
    public bool IsCliAvailable => CliStatus == BtrfsCliStatus.Available;

    /// <summary>
    /// Called by CacheMonitor when btrfs storage is detected. Probes for the btrfs CLI
    /// and reads the current compression state if available.
    /// </summary>
    public void Initialize(string storageDirectory)
    {
        _storageDirectory = storageDirectory;
        LinuxPath = null;
        CurrentAlgorithm = null;
        FailureDetail = null;
        CliStatus = BtrfsCliStatus.Unknown;

        try
        {
            LinuxPath = _paths.ToUnixPath(storageDirectory);

            // Probe for btrfs CLI availability
            UnixCommandResult result = _commands.Run("btrfs", ["--version"], timeout: TimeSpan.FromSeconds(5));
            var (exitCode, stdout, stderr) = result;

            if (result.Success && stdout.Contains("btrfs-progs", StringComparison.OrdinalIgnoreCase))
            {
                CliStatus = BtrfsCliStatus.Available;
                _logger.LogInformation("btrfs CLI available: {version}", stdout.Trim());
            }
            else if (exitCode == 127)
            {
                CliStatus = BtrfsCliStatus.NotFound;
                _logger.LogWarning("btrfs CLI not found (exit {exitCode}): {stderr}", exitCode, stderr.Trim());
            }
            else if (exitCode == 126)
            {
                CliStatus = BtrfsCliStatus.NotPermitted;
                _logger.LogWarning("btrfs CLI not permitted (exit {exitCode}): {stderr}", exitCode, stderr.Trim());
            }
            else
            {
                CliStatus = BtrfsCliStatus.Failed;
                FailureDetail = $"exit {exitCode}: {stderr.Trim()}";
                _logger.LogWarning("btrfs CLI probe failed (exit {exitCode}): stdout='{stdout}', stderr='{stderr}'",
                    exitCode, stdout.Trim(), stderr.Trim());
            }
        }
        catch (Exception ex)
        {
            CliStatus = BtrfsCliStatus.Failed;
            FailureDetail = ex.Message;
            _logger.LogWarning(ex, "btrfs CLI probe failed");
        }

        if (CliStatus == BtrfsCliStatus.Available)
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
        if (_storageDirectory == null || CliStatus != BtrfsCliStatus.Available) return Task.CompletedTask;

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
        if (CliStatus != BtrfsCliStatus.Available) return;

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
        if (CliStatus != BtrfsCliStatus.Available)
            throw new InvalidOperationException("btrfs CLI is not available");

        var path = _paths.ToUnixPath(_storageDirectory);
        var algorithm = CurrentAlgorithm ?? _defaultAlgorithm;
        var compressionOption = algorithm == BtrfsCompressionAlgorithm.None
            ? "--nocomp" : "-c" + AlgorithmToPropertyValue(algorithm);
        UnixCommandResult result = _commands.Run("btrfs",
            ["filesystem", "defragment", "-r", compressionOption, "--", path],
            token: token, timeout: Timeout.InfiniteTimeSpan);
        result.EnsureSuccess();
    }

    private static string AlgorithmToPropertyValue(BtrfsCompressionAlgorithm algorithm) => algorithm switch
    {
        BtrfsCompressionAlgorithm.None => "none",
        // default is zstd:3. note: setting level is unsupported in `btrfs property set ...` CLI
        BtrfsCompressionAlgorithm.Zstd => "zstd",
        BtrfsCompressionAlgorithm.Lzo => "lzo",
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown compression algorithm"),
    };

    private BtrfsCompressionAlgorithm? GetDirectoryCompression(string path)
    {
        var unixPath = _paths.ToUnixPath(path);
        UnixCommandResult result = _commands.Run("btrfs", ["property", "get", "--", unixPath, "compression"],
            timeout: TimeSpan.FromSeconds(5));
        var (exitCode, stdout, stderr) = result;

        _logger.LogDebug("btrfs property get {path}: ok={ok}, exit={exitCode}, stdout='{stdout}', stderr='{stderr}'",
            unixPath, result.Success, exitCode, stdout.Trim(), stderr.Trim());
        result.EnsureSuccess();

        // Output format: "compression=zstd\n", or empty when unset.
        var value = stdout.Trim();
        const string prefix = "compression=";
        if (value.StartsWith(prefix, StringComparison.Ordinal))
            value = value[prefix.Length..];
        else if (!string.IsNullOrEmpty(value))
        {
            _logger.LogWarning("btrfs property get returned unexpected output for {path}: '{output}'",
                unixPath, value);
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

        // Empty stdout after a successful command means compression is unset.
        return BtrfsCompressionAlgorithm.None;
    }

    private void SetDirectoryCompression(string path, BtrfsCompressionAlgorithm algorithm)
    {
        var unixPath = _paths.ToUnixPath(path);
        var algoValue = AlgorithmToPropertyValue(algorithm);
        UnixCommandResult result = _commands.Run("btrfs", ["property", "set", "--", unixPath, "compression", algoValue]);
        result.EnsureSuccess();

        // Verify the property was actually set.
        var actual = GetDirectoryCompression(path);
        if (actual != algorithm)
        {
            throw new InvalidOperationException(
                $"Failed to set btrfs compression on {unixPath}: expected {algorithm}, got {actual}. " +
                $"exit code {result.ExitCode}, stderr {result.StandardError.Trim()}");
        }
    }
}
