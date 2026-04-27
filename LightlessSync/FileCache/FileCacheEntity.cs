#nullable disable

using System.Text.Json.Serialization;

namespace LightlessSync.FileCache;

public class FileCacheEntity
{
    [JsonConstructor]
    public FileCacheEntity(
        string hash,
        string prefixedFilePath,
        string lastModifiedDateTicks,
        long? size = null,
        long? compressedSize = null,
        string contentHash = null)
    {
        Size = size;
        CompressedSize = compressedSize;
        Hash = NormalizeHash(hash);
        ContentHash = string.IsNullOrWhiteSpace(contentHash) ? Hash : NormalizeHash(contentHash);
        PrefixedFilePath = prefixedFilePath;
        LastModifiedDateTicks = lastModifiedDateTicks;
    }

    public long? CompressedSize { get; set; }
    public string CsvEntry
    {
        get
        {
            var normalizedContentHash = EffectiveContentHash;
            var metadata = $"{LastModifiedDateTicks}|{Size ?? -1}|{CompressedSize ?? -1}";

            if (string.Equals(normalizedContentHash, Hash, StringComparison.OrdinalIgnoreCase))
            {
                return $"{Hash}{FileCacheManager.CsvSplit}{PrefixedFilePath}{FileCacheManager.CsvSplit}{metadata}";
            }

            return $"{Hash}{FileCacheManager.CsvSplit}{PrefixedFilePath}{FileCacheManager.CsvSplit}{metadata}|{normalizedContentHash}";
        }
    }
    public string ContentHash { get; set; }
    public string Hash { get; set; }
    public bool IsCacheEntry => PrefixedFilePath.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase);
    public bool PreservesLookupHashOnContentChange => IsCacheEntry;
    public string EffectiveContentHash => string.IsNullOrWhiteSpace(ContentHash) ? Hash : ContentHash;
    public string LookupHash => Hash;
    public string LastModifiedDateTicks { get; set; }
    public string PrefixedFilePath { get; init; }
    public string ResolvedFilepath { get; internal set; } = string.Empty;
    public long? Size { get; set; }

    public void SetResolvedFilePath(string filePath)
        => ResolvedFilepath = filePath.Replace("\\\\", "\\", StringComparison.Ordinal);

    private static string NormalizeHash(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return string.Empty;
        }

        return hash.Trim().ToUpperInvariant();
    }
}