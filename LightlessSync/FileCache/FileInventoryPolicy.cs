using System.Collections.Immutable;
using System.IO.Enumeration;

namespace LightlessSync.FileCache;

internal readonly struct FileInventoryPolicy
{
    public static ImmutableArray<string> AllowedFileExtensions => FileReplacementFormatPolicy.AllowedExtensions;

    private readonly InventorySource _source;
    private readonly bool _blockCharacterLegacyShpk;

    private FileInventoryPolicy(string rootPath, InventorySource source, bool blockCharacterLegacyShpk = false)
    {
        RootPath = rootPath;
        _source = source;
        _blockCharacterLegacyShpk = blockCharacterLegacyShpk;
    }

    public string RootPath { get; }
    public bool RecurseSubdirectories => _source == InventorySource.Penumbra;
    public bool MissingRootIsEmpty => _source == InventorySource.Penumbra;

    public static FileInventoryPolicy ForPenumbra(string scopePath, bool blockCharacterLegacyShpk)
        => new(scopePath, InventorySource.Penumbra, blockCharacterLegacyShpk);

    public static FileInventoryPolicy ForCache(string cachePath)
        => new(cachePath, InventorySource.Cache);

    public bool IncludesPath(string path)
    {
        if (!FileInventoryPath.TryGetRelative(RootPath, path, out var relative))
        {
            return false;
        }

        return _source == InventorySource.Cache
            ? IsCachePath(path)
            : IsAllowedPenumbraPath(relative);
    }

    internal bool IncludesEntry(ref FileSystemEntry entry)
        => !entry.IsDirectory
            && (_source == InventorySource.Cache
                ? IsCacheEntry(ref entry)
                : IsAllowedPenumbraFile(entry.FileName));

    internal bool ShouldRecurse(ref FileSystemEntry entry)
        => _source != InventorySource.Penumbra || !IsExcludedPenumbraDirectory(entry.FileName);

    private bool IsAllowedPenumbraPath(string relativePath)
    {
        var remaining = relativePath.AsSpan();
        while (true)
        {
            var separator = remaining.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (separator < 0)
            {
                return IsAllowedPenumbraFile(remaining);
            }

            if (IsExcludedPenumbraDirectory(remaining[..separator]))
            {
                return false;
            }

            remaining = remaining[(separator + 1)..];
        }
    }

    private bool IsAllowedPenumbraFile(ReadOnlySpan<char> fileName)
    {
        if (_blockCharacterLegacyShpk
            && fileName.Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(fileName);
        foreach (var allowed in AllowedFileExtensions)
        {
            if (extension.Equals(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCacheEntry(ref FileSystemEntry entry)
    {
        ReadOnlySpan<char> fileName = entry.FileName;
        ReadOnlySpan<char> extension = Path.GetExtension(fileName);
        if (extension.Equals(".etag", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> baseName = Path.GetFileNameWithoutExtension(fileName);
        return !(extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)
                && IsHashLength(baseName.Length)
                && File.Exists(entry.ToFullPath() + ".etag"))
            && (IsHashLength(fileName.Length) || IsHashLength(baseName.Length));
    }

    private static bool IsCachePath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        var extension = Path.GetExtension(fileName);
        if (extension.Equals(".etag", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        return !(extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)
                && IsHashLength(baseName.Length)
                && File.Exists(path + ".etag"))
            && (IsHashLength(fileName.Length) || IsHashLength(baseName.Length));
    }

    private static bool IsExcludedPenumbraDirectory(ReadOnlySpan<char> name)
        => name.Equals("bg", StringComparison.OrdinalIgnoreCase)
            || name.Equals("bgcommon", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ui", StringComparison.OrdinalIgnoreCase);

    private static bool IsHashLength(int length)
        => length is 40 or 64;

    private enum InventorySource
    {
        Penumbra,
        Cache,
    }
}
