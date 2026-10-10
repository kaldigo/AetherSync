using LightlessSync.API.Data;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// NormalizedFileReplacement makes sure the hash is uppercased, game paths are
/// lowercased, and entries with the same (Hash, FileSwapPath) are merged.
/// </summary>
internal sealed class NormalizedFileReplacement(string hash, string fileSwapPath, ImmutableArray<string> gamePaths)
{
    public string Hash { get; } = hash;
    public string FileSwapPath { get; } = fileSwapPath;
    public ImmutableArray<string> GamePaths { get; } = gamePaths;

    public static ImmutableArray<NormalizedFileReplacement> Normalize(IEnumerable<FileReplacementData> replacements)
    {
        if (replacements is IReadOnlyList<FileReplacementData> materialized &&
            TryUseNormalizedList(materialized, out var canonical))
        {
            return canonical;
        }

        return NormalizeGeneral(replacements);
    }

    public static ImmutableArray<NormalizedFileReplacement> Merge(IEnumerable<NormalizedFileReplacement> replacements)
    {
        return replacements.GroupBy(static replacement => (replacement.Hash, replacement.FileSwapPath))
            .Select(static group => new NormalizedFileReplacement(group.Key.Hash, group.Key.FileSwapPath,
                group.SelectMany(static replacement => replacement.GamePaths)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToImmutableArray()))
            // Preserve Penumbra's last-writer rule: hashes first, explicit swaps last.
            .OrderBy(static replacement => replacement.FileSwapPath.Length == 0 ? 0 : 1)
            .ThenBy(static replacement => replacement.Hash, StringComparer.Ordinal)
            .ThenBy(static replacement => replacement.FileSwapPath, StringComparer.Ordinal)
            .ToImmutableArray();
    }

    private static ImmutableArray<NormalizedFileReplacement> NormalizeGeneral(
        IEnumerable<FileReplacementData> replacements)
    {
        return Merge(replacements.Select(Create));
    }

    public FileReplacementData Export()
    {
        return new FileReplacementData { Hash = Hash, FileSwapPath = FileSwapPath, GamePaths = [.. GamePaths] };
    }

    public static ImmutableArray<NormalizedFileReplacement> FilterGamePaths<TState>(
        ImmutableArray<NormalizedFileReplacement> replacements,
        TState state, Func<TState, NormalizedFileReplacement, string, bool> keepPath)
    {
        ImmutableArray<NormalizedFileReplacement>.Builder? filtered = null;
        ImmutableArray<string>.Builder? paths = null;
        for (int index = 0; index < replacements.Length; index++)
        {
            NormalizedFileReplacement replacement = replacements[index];
            int firstRemoved = 0;
            while (firstRemoved < replacement.GamePaths.Length
                && keepPath(state, replacement, replacement.GamePaths[firstRemoved]))
            {
                firstRemoved++;
            }

            if (replacement.GamePaths.Length > 0 && firstRemoved == replacement.GamePaths.Length)
            {
                filtered?.Add(replacement);
                continue;
            }

            if (filtered is null)
            {
                filtered = ImmutableArray.CreateBuilder<NormalizedFileReplacement>(replacements.Length);
                for (int previous = 0; previous < index; previous++)
                {
                    filtered.Add(replacements[previous]);
                }
            }

            if (firstRemoved > 0)
            {
                paths ??= ImmutableArray.CreateBuilder<string>(replacement.GamePaths.Length);
            }
            for (int pathIndex = 0; pathIndex < firstRemoved; pathIndex++)
            {
                paths!.Add(replacement.GamePaths[pathIndex]);
            }

            for (int pathIndex = firstRemoved + 1; pathIndex < replacement.GamePaths.Length; pathIndex++)
            {
                string path = replacement.GamePaths[pathIndex];
                if (keepPath(state, replacement, path))
                {
                    paths ??= ImmutableArray.CreateBuilder<string>(replacement.GamePaths.Length);
                    paths.Add(path);
                }
            }

            if (paths is { Count: > 0 })
            {
                filtered.Add(new NormalizedFileReplacement(replacement.Hash, replacement.FileSwapPath,
                    paths.ToImmutable()));
                paths.Clear();
            }
        }

        return filtered?.DrainToImmutable() ?? replacements;
    }

    public bool SemanticallyEquals(NormalizedFileReplacement other)
    {
        return string.Equals(Hash, other.Hash, StringComparison.Ordinal) &&
               string.Equals(FileSwapPath, other.FileSwapPath, StringComparison.Ordinal) &&
               GamePaths.AsSpan().SequenceEqual(other.GamePaths.AsSpan());
    }

    private static NormalizedFileReplacement Create(FileReplacementData replacement)
    {
        var fileSwapPath = NormalizePath(replacement.FileSwapPath ?? string.Empty);
        return new NormalizedFileReplacement(
            fileSwapPath.Length == 0 ? replacement.Hash.ToUpperInvariant() : string.Empty, fileSwapPath,
            NormalizeGamePaths(replacement.GamePaths ?? []));
    }

    private static bool TryUseNormalizedList(IReadOnlyList<FileReplacementData> replacements,
        out ImmutableArray<NormalizedFileReplacement> canonical)
    {
        FileReplacementData? previous = null;
        foreach (var replacement in replacements)
        {
            if (!HasCanonicalIdentity(replacement) ||
                (previous is not null && CompareIdentity(previous, replacement) >= 0))
            {
                canonical = default;
                return false;
            }

            previous = replacement;
        }

        var builder = ImmutableArray.CreateBuilder<NormalizedFileReplacement>(replacements.Count);
        foreach (var replacement in replacements)
        {
            builder.Add(new NormalizedFileReplacement(replacement.Hash, replacement.FileSwapPath,
                CopyOrNormalizeGamePaths(replacement.GamePaths)));
        }

        canonical = builder.MoveToImmutable();
        return true;
    }

    private static bool HasCanonicalIdentity(FileReplacementData replacement)
    {
        return IsNormalizedLowerPath(replacement.FileSwapPath) &&
               (replacement.FileSwapPath.Length == 0
                   ? IsNormalizedUpper(replacement.Hash)
                   : replacement.Hash.Length == 0);
    }

    private static ImmutableArray<string> CopyOrNormalizeGamePaths(string[]? gamePaths)
    {
        if (gamePaths is null)
        {
            return [];
        }

        string? previous = null;
        foreach (var path in gamePaths)
        {
            if (string.IsNullOrEmpty(path) ||
                !IsNormalizedLowerPath(path) ||
                (previous is not null && string.CompareOrdinal(previous, path) >= 0))
            {
                return NormalizeGamePaths(gamePaths);
            }

            previous = path;
        }

        return [.. gamePaths];
    }

    private static int CompareIdentity(FileReplacementData left, FileReplacementData right)
    {
        var category = (left.FileSwapPath.Length == 0 ? 0 : 1).CompareTo(right.FileSwapPath.Length == 0 ? 0 : 1);
        if (category != 0)
        {
            return category;
        }

        var hash = string.CompareOrdinal(left.Hash, right.Hash);
        return hash != 0 ? hash : string.CompareOrdinal(left.FileSwapPath, right.FileSwapPath);
    }

    private static bool IsNormalizedUpper(string value)
    {
        var hasNonAscii = false;
        foreach (var character in value)
        {
            if (character is >= 'a' and <= 'z')
            {
                return false;
            }

            hasNonAscii |= character > '\x7f';
        }

        return !hasNonAscii || string.Equals(value, value.ToUpperInvariant(), StringComparison.Ordinal);
    }

    private static bool IsNormalizedLowerPath(string value)
    {
        var hasNonAscii = false;
        foreach (var character in value)
        {
            if (character is '\\' or >= 'A' and <= 'Z')
            {
                return false;
            }

            hasNonAscii |= character > '\x7f';
        }

        return !hasNonAscii || string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal);
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').ToLowerInvariant();
    }

    private static ImmutableArray<string> NormalizeGamePaths(IEnumerable<string> gamePaths)
    {
        return gamePaths.Where(static path => !string.IsNullOrEmpty(path))
            .Select(NormalizePath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
    }
}