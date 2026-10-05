using LightlessSync.LightlessConfiguration;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LightlessSync.Services.Animation;

internal enum AnimationCacheMutationType
{
    UpsertPapMetadata,
    DeletePapMetadata,
    UpsertSkeletonCapability,
    DeleteSkeletonCapability,
}

internal sealed class AnimationCacheMutationRecord
{
    public AnimationCacheMutationType Type { get; set; }
    public string Key { get; set; } = string.Empty;
    public string GameDataVersion { get; set; } = string.Empty;
    public CachedPapMetadataCacheEntry? PapMetadata { get; set; }
    public CachedSkeletonCapabilityCacheEntry? SkeletonCapability { get; set; }
}

internal sealed class AnimationCacheMutationService
{
    private const int MutationLogVersion = 1;
    private const string MutationLogVersionHeaderPrefix = "#lightless-animation-cache-mutation-version:";
    private static readonly byte[] MutationLogHeaderBytes = Encoding.UTF8.GetBytes(BuildMutationLogVersionHeader() + Environment.NewLine);
    private static readonly byte[] NewLineBytes = Encoding.UTF8.GetBytes(Environment.NewLine);

    private readonly Lock _ioLock = new();
    private readonly ILogger<AnimationCacheMutationService> _logger;
    private readonly string _mutationLogPath;

    public AnimationCacheMutationService(
        ILogger<AnimationCacheMutationService> logger,
        LightlessConfigService configService)
    {
        _logger = logger;
        _mutationLogPath = Path.Combine(configService.ConfigurationDirectory, "AnimationRuntimeCache.mutations");
    }

    public void AppendUpsertPapMetadata(string hash, CachedPapMetadataCacheEntry entry)
        => AppendRecord(new AnimationCacheMutationRecord
        {
            Type = AnimationCacheMutationType.UpsertPapMetadata,
            Key = AnimationCacheUtility.NormalizeCacheKey(hash),
            PapMetadata = entry,
        });

    public void AppendDeletePapMetadata(string hash)
        => AppendRecord(new AnimationCacheMutationRecord
        {
            Type = AnimationCacheMutationType.DeletePapMetadata,
            Key = AnimationCacheUtility.NormalizeCacheKey(hash),
        });

    public void AppendUpsertSkeletonCapability(string identity, CachedSkeletonCapabilityCacheEntry entry, string gameDataVersion)
        => AppendRecord(new AnimationCacheMutationRecord
        {
            Type = AnimationCacheMutationType.UpsertSkeletonCapability,
            Key = AnimationCacheUtility.NormalizeCacheKey(identity),
            GameDataVersion = AnimationCacheUtility.NormalizeGameDataVersion(gameDataVersion),
            SkeletonCapability = entry,
        });

    public void AppendDeleteSkeletonCapability(string identity, string gameDataVersion)
        => AppendRecord(new AnimationCacheMutationRecord
        {
            Type = AnimationCacheMutationType.DeleteSkeletonCapability,
            Key = AnimationCacheUtility.NormalizeCacheKey(identity),
            GameDataVersion = AnimationCacheUtility.NormalizeGameDataVersion(gameDataVersion),
        });

    public List<AnimationCacheMutationRecord> ReadAll()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_mutationLogPath))
                return [];

            List<AnimationCacheMutationRecord> operations = [];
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
                        "Unsupported animation cache mutation log version {Version} (expected {Expected}), ignoring mutation log",
                        version,
                        MutationLogVersion);
                    return [];
                }
            }
            else if (!string.IsNullOrWhiteSpace(firstLine))
            {
                if (TryParseRecord(firstLine, out var firstRecord))
                    operations.Add(firstRecord);
                else
                    _logger.LogWarning("Skipping invalid animation cache mutation line {Line}", lineNumber);
            }

            while (true)
            {
                var line = reader.ReadLine();
                if (line is null)
                    break;

                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (TryParseRecord(line, out var record))
                    operations.Add(record);
                else
                    _logger.LogWarning("Skipping invalid animation cache mutation line {Line}", lineNumber);
            }

            return operations;
        }
    }

    public bool Clear()
    {
        lock (_ioLock)
        {
            try
            {
                if (File.Exists(_mutationLogPath))
                    File.Delete(_mutationLogPath);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to clear animation cache mutation log {Path}", _mutationLogPath);
                return false;
            }
        }
    }

    private void AppendRecord(AnimationCacheMutationRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Key))
            return;

        lock (_ioLock)
        {
            try
            {
                var directory = Path.GetDirectoryName(_mutationLogPath);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                byte[] json = JsonSerializer.SerializeToUtf8Bytes(record, AnimationCacheUtility.MutationWriteJsonSerializerOptions);
                bool exists = File.Exists(_mutationLogPath);
                int prefixLength = exists ? 0 : MutationLogHeaderBytes.Length;
                int frameLength = prefixLength + json.Length + NewLineBytes.Length;
                byte[] line = ArrayPool<byte>.Shared.Rent(frameLength);
                try
                {
                    if (!exists)
                        MutationLogHeaderBytes.CopyTo(line.AsSpan());
                    json.CopyTo(line.AsSpan(prefixLength));
                    NewLineBytes.CopyTo(line.AsSpan(prefixLength + json.Length));

                    using FileStream stream = new(_mutationLogPath, exists ? FileMode.Append : FileMode.Create,
                        FileAccess.Write, FileShare.Read, bufferSize: 1);
                    stream.Write(line.AsSpan(0, frameLength));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(line);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to append animation cache mutation entry");
            }
        }
    }

    private static bool TryParseRecord(string line, out AnimationCacheMutationRecord record)
    {
        record = null!;

        try
        {
            var parsed = JsonSerializer.Deserialize<AnimationCacheMutationRecord>(line, AnimationCacheUtility.ReadJsonSerializerOptions);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.Key))
                return false;

            parsed.Key = AnimationCacheUtility.NormalizeCacheKey(parsed.Key);
            parsed.GameDataVersion = AnimationCacheUtility.NormalizeGameDataVersion(parsed.GameDataVersion);
            record = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildMutationLogVersionHeader()
        => $"{MutationLogVersionHeaderPrefix}{MutationLogVersion}";

    private static bool TryParseMutationLogVersion(string line, out int version)
    {
        version = 0;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        if (!line.StartsWith(MutationLogVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var versionSpan = line.AsSpan(MutationLogVersionHeaderPrefix.Length);
        return int.TryParse(versionSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out version);
    }

}
