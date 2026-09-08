#nullable disable

using System.Text.Json.Serialization;

namespace LightlessSync.FileCache;

public class FileCacheEntity
{
    private const long NullSize = long.MinValue;
    private long _compressedSize = NullSize;
    private int _contentHashVerified;
    private FileGenerationIdentity _generation;
    private long _lastModifiedDateTicks;
    private string _resolvedFilepath;
    private string _resolvedPathRoot;
    private int _resolvedPathPrefixLength;
    private long _size = NullSize;

    [JsonConstructor]
    public FileCacheEntity(
        string hash,
        string prefixedFilePath,
        string lastModifiedDateTicks,
        long? size = null,
        long? compressedSize = null,
        string contentHash = null)
        : this(hash, prefixedFilePath, size, compressedSize, contentHash)
    {
        LastModifiedDateTicks = lastModifiedDateTicks;
    }

    internal FileCacheEntity(
        string hash,
        string prefixedFilePath,
        long lastModifiedDateTicks,
        long? size = null,
        long? compressedSize = null,
        string contentHash = null,
        FileGenerationIdentity generation = null)
        : this(hash, prefixedFilePath, size, compressedSize, contentHash)
    {
        _lastModifiedDateTicks = lastModifiedDateTicks;
        Generation = generation is { IsValid: true } ? generation : null;
    }

    private FileCacheEntity(
        string hash,
        string prefixedFilePath,
        long? size,
        long? compressedSize,
        string contentHash)
    {
        Size = size;
        CompressedSize = compressedSize;
        Hash = FileCacheKey.NormalizeHash(hash);
        var normalizedContentHash = string.IsNullOrWhiteSpace(contentHash)
            ? Hash
            : FileCacheKey.NormalizeHash(contentHash);
        ContentHash = string.Equals(normalizedContentHash, Hash, StringComparison.Ordinal) ? Hash : normalizedContentHash;
        PrefixedFilePath = FileCacheKey.NormalizePath(prefixedFilePath);
    }

    public long? CompressedSize
    {
        get => _compressedSize == NullSize ? null : _compressedSize;
        set => _compressedSize = value ?? NullSize;
    }
    public string ContentHash { get; set; }
    public string Hash { get; set; }
    internal FileGenerationIdentity Generation
    {
        get => Volatile.Read(ref _generation);
        set => Volatile.Write(ref _generation, value);
    }
    public bool IsCacheEntry => PrefixedFilePath.StartsWith(FileCacheManager.CachePrefix, StringComparison.OrdinalIgnoreCase);
    public bool PreservesLookupHashOnContentChange => IsCacheEntry;
    public string EffectiveContentHash => string.IsNullOrWhiteSpace(ContentHash) ? Hash : ContentHash;
    public string LookupHash => Hash;
    public string LastModifiedDateTicks
    {
        get => _lastModifiedDateTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        set => _lastModifiedDateTicks = long.TryParse(
            value,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var ticks)
                ? ticks
                : 0;
    }
    internal long LastModifiedTicks
    {
        get => _lastModifiedDateTicks;
        set => _lastModifiedDateTicks = value;
    }
    internal bool ContentHashVerified => Volatile.Read(ref _contentHashVerified) != 0;
    public string PrefixedFilePath { get; init; }
    public string ResolvedFilepath
    {
        get
        {
            if (_resolvedFilepath != null)
            {
                return _resolvedFilepath;
            }

            if (_resolvedPathRoot == null)
            {
                return string.Empty;
            }

            var resolved = FileCacheKey.NormalizePath(
                string.Concat(_resolvedPathRoot, PrefixedFilePath.AsSpan(_resolvedPathPrefixLength)));
            Interlocked.CompareExchange(ref _resolvedFilepath, resolved, null);
            return _resolvedFilepath;
        }
        internal set => SetResolvedFilePath(value);
    }
    public long? Size
    {
        get => _size == NullSize ? null : _size;
        set => _size = value ?? NullSize;
    }

    public void SetResolvedFilePath(string filePath)
    {
        var resolved = FileCacheKey.NormalizePath(filePath);
        Interlocked.Exchange(ref _resolvedFilepath, resolved);
        _resolvedPathRoot = null;
        _resolvedPathPrefixLength = 0;
    }

    internal void SetResolvedPathRoot(string root, int prefixLength)
    {
        var normalizedRoot = string.IsNullOrEmpty(root) ? null : FileCacheKey.NormalizePath(root);
        if (_resolvedPathPrefixLength == prefixLength
            && string.Equals(_resolvedPathRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _resolvedPathPrefixLength = prefixLength;
        _resolvedPathRoot = normalizedRoot;
        Volatile.Write(ref _resolvedFilepath, null);
    }

    internal void MarkContentHashVerified()
        => Volatile.Write(ref _contentHashVerified, 1);

    internal bool TryAdoptGeneration(FileGenerationSnapshot snapshot)
    {
        if (ContentHashVerified
            || Generation != null
            || snapshot.Identity is not { IsValid: true } generation
            || !MatchesMetadata(snapshot))
        {
            return false;
        }

        Generation = generation;
        MarkContentHashVerified();
        return true;
    }

    internal bool TryVerifyLegacyMetadata(FileGenerationSnapshot snapshot)
    {
        if (ContentHashVerified || Generation != null || !MatchesMetadata(snapshot))
        {
            return false;
        }

        MarkContentHashVerified();
        return true;
    }

    internal void ResetContentHashVerification()
        => Volatile.Write(ref _contentHashVerified, 0);

    private bool MatchesMetadata(FileGenerationSnapshot snapshot)
        => Size is { } size
            && snapshot.Length == size
            && snapshot.LastModifiedTicks == LastModifiedTicks;
}