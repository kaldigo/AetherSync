using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightlessSync.Services.Animation;

internal static class AnimationCacheUtility
{
    public static readonly JsonSerializerOptions ReadJsonSerializerOptions = CreateJsonSerializerOptions(ignoreDefaultValues: false);
    public static readonly JsonSerializerOptions SnapshotWriteJsonSerializerOptions = CreateJsonSerializerOptions(ignoreDefaultValues: true);
    public static readonly JsonSerializerOptions MutationWriteJsonSerializerOptions = CreateJsonSerializerOptions(ignoreDefaultValues: false);

    public static string NormalizeCacheKey(string? key)
        => string.IsNullOrWhiteSpace(key) ? string.Empty : key.Trim().ToUpperInvariant();

    public static string NormalizeGameDataVersion(string? gameDataVersion)
        => string.IsNullOrWhiteSpace(gameDataVersion) ? string.Empty : gameDataVersion.Trim();

    internal static unsafe string ResolveGameDataVersion()
    {
        var framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        return framework == null ? string.Empty : NormalizeGameDataVersion(framework->GameVersionString);
    }

    public static string HashSignature(StringBuilder builder)
        => HashSignature(builder.ToString());

    public static string HashSignature(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string BuildIncomingSkeletonSourceSignature(
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        string missingHashMarker = "<MISSING-HASH>")
    {
        if (incomingSklbFiles.Count == 0)
            return "VANILLA";

        StringBuilder builder = new(incomingSklbFiles.Count * 64);
        foreach (var source in incomingSklbFiles
                     .OrderBy(static entry => entry.GamePath, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static entry => entry.Hash, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(NormalizeCacheKey(source.GamePath)).Append(':');
            builder.Append(NormalizeCacheKey(source.Hash ?? missingHashMarker)).Append('|');
        }

        return HashSignature(builder);
    }

    public static AnimationRuntimeCacheSnapshot NormalizeSnapshot(AnimationRuntimeCacheSnapshot snapshot)
    {
        snapshot.GameDataVersion = NormalizeGameDataVersion(snapshot.GameDataVersion);
        snapshot.PapMetadata ??= new(StringComparer.OrdinalIgnoreCase);
        snapshot.SkeletonCapabilities ??= new(StringComparer.OrdinalIgnoreCase);
        return snapshot;
    }

    private static JsonSerializerOptions CreateJsonSerializerOptions(bool ignoreDefaultValues)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = ignoreDefaultValues
                ? JsonIgnoreCondition.WhenWritingDefault
                : JsonIgnoreCondition.Never,
        };
        options.Converters.Add(new CachedPapAnimationTypeJsonConverter());
        return options;
    }
}
