using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LightlessSync.Interop.Ipc.Penumbra;

internal enum PenumbraRuntimeFileState
{
    Pending,
    Valid,
    Invalid,
}

internal sealed class PenumbraRuntimeFiles
{
    private const string BlockedDirectoryPrefix = ".lightless-pcp-blocked-";
    private const string CharacterFileName = "character.json";
    private const string DefaultModFileName = "default_mod.json";
    private const string FilesDirectoryName = "files";
    private const string MetaFileName = "meta.json";

    private static readonly TimeSpan PathBlockDuration = TimeSpan.FromSeconds(2);

    private readonly ILogger<PenumbraRuntimeFiles>      _logger;
    private readonly ConcurrentDictionary<string, byte> _activeBlockedDirectories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _activeStaleCleanupRoots = new(StringComparer.OrdinalIgnoreCase);

    internal PenumbraRuntimeFiles(ILogger<PenumbraRuntimeFiles> logger)
    {
        _logger = logger;
    }

    internal PenumbraRuntimeFileState Probe(string stagingDirectory, string exportRoot)
    {
        try
        {
            return TryValidateLayout(stagingDirectory, exportRoot, requireComplete: false, out _, out var pending, out _)
                ? PenumbraRuntimeFileState.Valid
                : pending
                    ? PenumbraRuntimeFileState.Pending
                    : PenumbraRuntimeFileState.Invalid;
        }
        catch (IOException)
        {
            return PenumbraRuntimeFileState.Pending;
        }
        catch (JsonException)
        {
            return PenumbraRuntimeFileState.Pending;
        }
        catch (UnauthorizedAccessException)
        {
            return PenumbraRuntimeFileState.Invalid;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return PenumbraRuntimeFileState.Invalid;
        }
    }

    internal bool TryBlock(JObject data, string stagingDirectory, string exportRoot, out string reason)
    {
        var stagingName = Path.GetFileName(Path.TrimEndingDirectorySeparator(stagingDirectory));
        if (data.Value<int?>("Version") != 1
            || !string.Equals(data.Value<string>("Mod"), stagingName, StringComparison.Ordinal))
        {
            reason = "PCP event data does not match the staging directory";
            return false;
        }

        return TryMove(stagingDirectory, exportRoot, requireComplete: true, blockOriginalPath: false, out reason);
    }

    internal bool TryBlockDetected(string stagingDirectory, string exportRoot)
    {
        var blocked = TryMove(stagingDirectory, exportRoot, requireComplete: false, blockOriginalPath: true, out var reason);
        if (blocked && !string.IsNullOrEmpty(reason))
        {
            _logger.LogWarning("Interrupted PCP export but could not hold its staging path: {reason}", reason);
        }

        return blocked;
    }

    private bool TryMove(
        string stagingDirectory,
        string exportRoot,
        bool requireComplete,
        bool blockOriginalPath,
        out string reason)
    {
        var blockedDirectory = string.Empty;
        var moved = false;
        FileStream? pathBlocker = null;
        try
        {
            if (!TryValidateLayout(stagingDirectory, exportRoot, requireComplete, out var stagingPath, out _, out reason))
            {
                return false;
            }

            exportRoot = NormalizePath(exportRoot);
            blockedDirectory = Path.Combine(exportRoot, $"{BlockedDirectoryPrefix}{Guid.NewGuid():N}");
            _activeBlockedDirectories.TryAdd(blockedDirectory, 0);
            Directory.Move(stagingPath, blockedDirectory);
            moved = true;
            if (blockOriginalPath)
            {
                pathBlocker = new FileStream(
                    stagingPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.DeleteOnClose);
            }

            QueueCleanup(blockedDirectory, pathBlocker);
            QueueStaleCleanup(exportRoot);
            reason = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            pathBlocker?.Dispose();
            if (moved)
            {
                QueueCleanup(blockedDirectory, null);
            }
            else if (blockedDirectory.Length > 0)
            {
                _activeBlockedDirectories.TryRemove(blockedDirectory, out _);
            }

            reason = ex.Message;
            return moved;
        }
    }

    private void QueueCleanup(string blockedDirectory, FileStream? pathBlocker)
        => _ = Task.Run(async () =>
        {
            try
            {
                Cleanup(blockedDirectory);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove blocked PCP staging directory {directory}", blockedDirectory);
            }
            finally
            {
                try
                {
                    if (pathBlocker is not null)
                    {
                        await Task.Delay(PathBlockDuration).ConfigureAwait(false);
                        pathBlocker.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not release PCP staging path block for {directory}", blockedDirectory);
                }

                _activeBlockedDirectories.TryRemove(blockedDirectory, out _);
            }
        });

    private void QueueStaleCleanup(string exportRoot)
    {
        if (!_activeStaleCleanupRoots.TryAdd(exportRoot, 0))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                CleanupStaleDirectories(exportRoot);
            }
            finally
            {
                _activeStaleCleanupRoots.TryRemove(exportRoot, out _);
            }
        });
    }

    private void CleanupStaleDirectories(string exportRoot)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(
                         exportRoot,
                         $"{BlockedDirectoryPrefix}*",
                         SearchOption.TopDirectoryOnly))
            {
                var normalizedDirectory = NormalizePath(directory);
                if (!IsBlockedDirectoryName(normalizedDirectory)
                    || _activeBlockedDirectories.ContainsKey(normalizedDirectory))
                {
                    continue;
                }

                try
                {
                    Cleanup(normalizedDirectory);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not remove stale blocked PCP staging directory {directory}", normalizedDirectory);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not inspect Penumbra export directory {directory} for stale blocked PCP data", exportRoot);
        }
    }

    private static bool TryValidateLayout(
        string directory,
        string exportRoot,
        bool requireComplete,
        out string normalizedDirectory,
        out bool pending,
        out string reason)
    {
        normalizedDirectory = NormalizePath(directory);
        var normalizedRoot = NormalizePath(exportRoot);
        pending = false;
        reason = "PCP staging directory has an unexpected layout";

        if (!Directory.Exists(normalizedRoot)
            || !string.Equals(Directory.GetParent(normalizedDirectory)?.FullName, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Directory.Exists(normalizedDirectory))
        {
            pending = true;
            return false;
        }

        if (IsReparsePoint(normalizedDirectory))
        {
            return false;
        }

        var entries = Directory.EnumerateFileSystemEntries(normalizedDirectory).ToArray();
        if (entries.Any(entry => !IsExpectedRootEntry(Path.GetFileName(entry))))
        {
            return false;
        }

        var metaFile = Path.Combine(normalizedDirectory, MetaFileName);
        if (Directory.Exists(metaFile))
        {
            return false;
        }

        if (!File.Exists(metaFile))
        {
            pending = true;
            return false;
        }

        if (!IsRegularFile(metaFile)
            || !IsOptionalRegularFile(Path.Combine(normalizedDirectory, DefaultModFileName))
            || !IsOptionalRegularFile(Path.Combine(normalizedDirectory, CharacterFileName)))
        {
            return false;
        }

        var filesDirectory = Path.Combine(normalizedDirectory, FilesDirectoryName);
        if (Directory.Exists(filesDirectory) && IsReparsePoint(filesDirectory))
        {
            return false;
        }

        if (File.Exists(filesDirectory))
        {
            return false;
        }

        if (requireComplete
            && (!IsRegularFile(Path.Combine(normalizedDirectory, DefaultModFileName))
                || !Directory.Exists(filesDirectory)
                || File.Exists(Path.Combine(normalizedDirectory, CharacterFileName))
                || entries.Length != 3))
        {
            return false;
        }

        var tags = JObject.Parse(File.ReadAllText(metaFile))["ModTags"]?.Values<string>();
        if (tags?.Contains("PCP", StringComparer.Ordinal) != true)
        {
            reason = "staging metadata is not marked as a PCP";
            return false;
        }

        return true;
    }

    private static bool IsExpectedRootEntry(string name)
        => string.Equals(name, MetaFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, DefaultModFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, FilesDirectoryName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, CharacterFileName, StringComparison.OrdinalIgnoreCase);

    private static void Cleanup(string directory)
    {
        var exportRoot = Directory.GetParent(directory)?.FullName
            ?? throw new IOException("blocked PCP staging directory has no export root");
        if (!TryValidateLayout(
                directory,
                exportRoot,
                requireComplete: false,
                out var normalizedDirectory,
                out _,
                out var reason))
        {
            throw new IOException(reason);
        }

        var filesDirectory = Path.Combine(normalizedDirectory, FilesDirectoryName);
        if (Directory.Exists(filesDirectory))
        {
            var files = Directory.EnumerateFileSystemEntries(filesDirectory).ToArray();
            if (files.Any(file => !IsRegularFile(file)))
            {
                throw new IOException("blocked PCP files directory contains an unexpected entry");
            }

            foreach (var file in files)
            {
                File.Delete(file);
            }

            Directory.Delete(filesDirectory);
        }

        DeleteOptionalFile(Path.Combine(normalizedDirectory, CharacterFileName));
        DeleteOptionalFile(Path.Combine(normalizedDirectory, DefaultModFileName));
        File.Delete(Path.Combine(normalizedDirectory, MetaFileName));
        Directory.Delete(normalizedDirectory);
    }

    private static void DeleteOptionalFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static bool IsOptionalRegularFile(string path)
        => File.Exists(path) ? IsRegularFile(path) : !Directory.Exists(path);

    private static bool IsRegularFile(string path)
        => File.Exists(path) && !IsReparsePoint(path);

    private static bool IsBlockedDirectoryName(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith(BlockedDirectoryPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name.AsSpan(BlockedDirectoryPrefix.Length), "N", out _);
    }

    private static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string NormalizePath(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
