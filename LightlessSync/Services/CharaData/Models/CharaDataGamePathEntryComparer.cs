using LightlessSync.API.Dto.CharaData;

namespace LightlessSync.Services.CharaData.Models;

internal sealed class CharaDataGamePathEntryComparer : IEqualityComparer<GamePathEntry>
{
    public static readonly CharaDataGamePathEntryComparer Instance = new();

    private CharaDataGamePathEntryComparer()
    {
    }

    public bool Equals(GamePathEntry? x, GamePathEntry? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;

        return string.Equals(x.GamePath, y.GamePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.HashOrFileSwap, y.HashOrFileSwap, StringComparison.OrdinalIgnoreCase);
    }

    public int GetHashCode(GamePathEntry obj)
    {
        return HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.GamePath ?? string.Empty),
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.HashOrFileSwap ?? string.Empty));
    }
}
