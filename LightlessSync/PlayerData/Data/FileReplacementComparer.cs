namespace LightlessSync.PlayerData.Data;

public class FileReplacementComparer : IEqualityComparer<FileReplacement>
{
    private static readonly FileReplacementComparer _instance = new();

    private FileReplacementComparer()
    { }

    public static FileReplacementComparer Instance => _instance;

    public bool Equals(FileReplacement? x, FileReplacement? y)
    {
        return x != null
            && y != null
            && string.Equals(x.ResolvedPath, y.ResolvedPath, StringComparison.Ordinal)
            && x.GamePaths.SetEquals(y.GamePaths);
    }

    public int GetHashCode(FileReplacement obj)
    {
        return HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(obj.ResolvedPath),
            GetOrderIndependentHashCode(obj.GamePaths));
    }

    private static int GetOrderIndependentHashCode<T>(IEnumerable<T> source) where T : notnull
    {
        int hash = 0;
        foreach (T element in source)
        {
            hash = unchecked(hash +
                EqualityComparer<T>.Default.GetHashCode(element));
        }
        return hash;
    }
}