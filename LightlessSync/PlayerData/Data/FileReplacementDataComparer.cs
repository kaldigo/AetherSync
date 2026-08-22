using LightlessSync.API.Data;
namespace LightlessSync.PlayerData.Data;

public sealed class FileReplacementDataComparer : IEqualityComparer<FileReplacementData>
{
    public static FileReplacementDataComparer Instance { get; } = new();

    public bool Equals(FileReplacementData? x, FileReplacementData? y)
    {
        if (ReferenceEquals(x, y))
            return true;
        if (x is null || y is null)
            return false;

        return string.Equals(x.Hash, y.Hash, StringComparison.OrdinalIgnoreCase)
            && ComparePathSets(x.GamePaths, y.GamePaths)
            && string.Equals(x.FileSwapPath ?? string.Empty, y.FileSwapPath ?? string.Empty, StringComparison.Ordinal);
    }

    public int GetHashCode(FileReplacementData obj)
    {
        var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Hash ?? string.Empty);
        hash = HashCode.Combine(hash, GetSetHashCode(obj.GamePaths));
        hash = HashCode.Combine(hash, StringComparer.Ordinal.GetHashCode(obj.FileSwapPath ?? string.Empty));
        return hash;
    }

    private static bool ComparePathSets(IEnumerable<string> first, IEnumerable<string> second)
    {
        return new HashSet<string>(first, StringComparer.OrdinalIgnoreCase).SetEquals(second);
    }

    private static int GetSetHashCode(IEnumerable<string> paths)
    {
        int hash = 0;
        foreach (var element in new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase))
        {
            hash = unchecked(hash + StringComparer.OrdinalIgnoreCase.GetHashCode(element));
        }

        return hash;
    }
}
