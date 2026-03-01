using LightlessSync.LightlessConfiguration;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace LightlessSync.FileCache;

public enum FileCacheMutationType
{
    Upsert,
    Delete,
}

public readonly record struct FileCacheMutationOperation(
    FileCacheMutationType Type,
    FileCacheEntity? Entity,
    string Hash,
    string PrefixedFilePath);

public sealed class FileCacheMutationService
{
    private const int MutationLogVersion = 1;
    private const string MutationLogVersionHeaderPrefix = "#lightless-file-cache-mutation-version:";
    private const char UpsertOperationToken = 'U';
    private const char DeleteOperationToken = 'D';

    private readonly Lock _ioLock = new();
    private readonly ILogger<FileCacheMutationService> _logger;
    private readonly string _mutationLogPath;

    public FileCacheMutationService(
        ILogger<FileCacheMutationService> logger,
        LightlessConfigService configService)
    {
        _logger = logger;
        _mutationLogPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.mutations");
    }

    public void AppendUpsert(FileCacheEntity entity)
    {
        if (entity is null)
        {
            return;
        }

        var normalizedHash = NormalizeHash(entity.Hash);
        var normalizedContentHash = string.IsNullOrWhiteSpace(entity.ContentHash)
            ? normalizedHash
            : NormalizeHash(entity.ContentHash);
        var serialized = string.Join(
            FileCacheManager.CsvSplit,
            UpsertOperationToken.ToString(CultureInfo.InvariantCulture),
            normalizedHash,
            entity.PrefixedFilePath,
            entity.LastModifiedDateTicks,
            (entity.Size ?? -1).ToString(CultureInfo.InvariantCulture),
            (entity.CompressedSize ?? -1).ToString(CultureInfo.InvariantCulture),
            normalizedContentHash);

        AppendLine(serialized);
    }

    public void AppendDelete(string hash, string prefixedFilePath)
    {
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(prefixedFilePath))
        {
            return;
        }

        var serialized = string.Join(
            FileCacheManager.CsvSplit,
            DeleteOperationToken.ToString(CultureInfo.InvariantCulture),
            NormalizeHash(hash),
            prefixedFilePath);

        AppendLine(serialized);
    }

    public List<FileCacheMutationOperation> ReadAll()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_mutationLogPath))
            {
                return [];
            }

            var operations = new List<FileCacheMutationOperation>();
            using var stream = new FileStream(_mutationLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            var lineNumber = 0;
            var firstLine = reader.ReadLine();
            lineNumber = 1;
            if (!string.IsNullOrWhiteSpace(firstLine) && TryParseMutationLogVersion(firstLine, out var version))
            {
                if (version != MutationLogVersion)
                {
                    _logger.LogWarning(
                        "Unsupported file cache mutation log version {Version} (expected {Expected}), ignoring mutation log",
                        version,
                        MutationLogVersion);
                    return [];
                }
            }
            else if (!string.IsNullOrWhiteSpace(firstLine))
            {
                if (TryParseOperation(firstLine, out var firstOperation))
                {
                    operations.Add(firstOperation);
                }
                else
                {
                    _logger.LogWarning("Skipping invalid file cache mutation line {Line}", lineNumber);
                }
            }

            while (true)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (TryParseOperation(line, out var operation))
                {
                    operations.Add(operation);
                }
                else
                {
                    _logger.LogWarning("Skipping invalid file cache mutation line {Line}", lineNumber);
                }
            }

            return operations;
        }
    }

    public void Clear()
    {
        lock (_ioLock)
        {
            try
            {
                if (File.Exists(_mutationLogPath))
                {
                    File.Delete(_mutationLogPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to clear file cache mutation log {Path}", _mutationLogPath);
            }
        }
    }

    private void AppendLine(string line)
    {
        lock (_ioLock)
        {
            try
            {
                var directory = Path.GetDirectoryName(_mutationLogPath);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                if (!File.Exists(_mutationLogPath))
                {
                    var header = BuildMutationLogVersionHeader();
                    File.WriteAllText(_mutationLogPath, header + Environment.NewLine + line + Environment.NewLine);
                    return;
                }

                File.AppendAllText(_mutationLogPath, line + Environment.NewLine);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to append file cache mutation entry");
            }
        }
    }

    private static bool TryParseOperation(string line, out FileCacheMutationOperation operation)
    {
        operation = default;
        var split = line.Split(FileCacheManager.CsvSplit, StringSplitOptions.None);
        if (split.Length < 3)
        {
            return false;
        }

        var operationToken = split[0];
        if (string.IsNullOrWhiteSpace(operationToken))
        {
            return false;
        }

        switch (char.ToUpperInvariant(operationToken[0]))
        {
            case UpsertOperationToken:
            {
                if (split.Length < 7)
                {
                    return false;
                }

                var hash = NormalizeHash(split[1]);
                var path = split[2];
                var ticks = split[3];
                var size = ParseNullableLong(split[4]);
                var compressedSize = ParseNullableLong(split[5]);
                var contentHash = string.IsNullOrWhiteSpace(split[6]) ? hash : NormalizeHash(split[6]);
                var entity = new FileCacheEntity(hash, path, ticks, size, compressedSize, contentHash);
                operation = new FileCacheMutationOperation(FileCacheMutationType.Upsert, entity, hash, path);
                return true;
            }
            case DeleteOperationToken:
            {
                var hash = NormalizeHash(split[1]);
                var path = split[2];
                operation = new FileCacheMutationOperation(FileCacheMutationType.Delete, null, hash, path);
                return true;
            }
            default:
                return false;
        }
    }

    private static string BuildMutationLogVersionHeader()
        => $"{MutationLogVersionHeaderPrefix}{MutationLogVersion}";

    private static bool TryParseMutationLogVersion(string line, out int version)
    {
        version = 0;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        if (!line.StartsWith(MutationLogVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var versionSpan = line.AsSpan(MutationLogVersionHeaderPrefix.Length);
        return int.TryParse(versionSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out version);
    }

    private static long? ParseNullableLong(string value)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        return parsed >= 0 ? parsed : null;
    }

    private static string NormalizeHash(string hash)
        => string.IsNullOrWhiteSpace(hash) ? string.Empty : hash.Trim().ToUpperInvariant();
}
