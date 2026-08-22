using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Utils;

/// <summary> shared path checks for pair redraw initiation </summary>
internal static class PairRedrawPathRules
{
    private static readonly string[] FullRedrawPathMarkers = ["/face/", "/hair/", "/tail/", "/animation/", "/skeleton/"];
    private static readonly string[] FullRedrawExtensions = [".mdl", ".scd"];
    private static readonly string[] TextureOrMaterialExtensions = [".tex", ".mtrl"];

    public static bool HasFullRedrawPath(IEnumerable<NormalizedFileReplacement> replacements)
    {
        foreach (var replacement in replacements)
        {
            if (replacement.GamePaths.Any(static path => IsFullRedrawPath(path)))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasTextureOrMaterialOnlyPath(IEnumerable<NormalizedFileReplacement> replacements)
    {
        var hasTextureOrMaterialPath = false;
        foreach (var replacement in replacements)
        {
            foreach (var path in replacement.GamePaths)
            {
                if (IsFullRedrawPath(path))
                {
                    return false;
                }

                if (!IsTextureOrMaterialPath(path))
                {
                    return false;
                }

                hasTextureOrMaterialPath = true;
            }
        }

        return hasTextureOrMaterialPath;
    }

    public static bool IsFullRedrawPath(string path)
        => FullRedrawExtensions.Any(extension =>
               path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
           || FullRedrawPathMarkers.Any(marker =>
               path.Contains(marker, StringComparison.OrdinalIgnoreCase));

    public static bool IsTextureOrMaterialPath(string path)
        => TextureOrMaterialExtensions.Any(extension =>
            path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
}