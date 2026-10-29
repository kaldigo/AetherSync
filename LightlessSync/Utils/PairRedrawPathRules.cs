namespace LightlessSync.Utils;

/// <summary> shared path checks for pair redraw initiation </summary>
internal static class PairRedrawPathRules
{
    private static readonly string[] FullRedrawPathMarkers = ["/face/", "/hair/", "/tail/", "/animation/", "/skeleton/"];
    private static readonly string[] FullRedrawExtensions = [".mdl", ".scd"];
    private static readonly string[] TextureOrMaterialExtensions = [".tex", ".mtrl"];

    public static bool IsFullRedrawPath(string path)
    {
        foreach (string extension in FullRedrawExtensions)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string marker in FullRedrawPathMarkers)
        {
            if (path.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsTextureOrMaterialPath(string path)
    {
        foreach (string extension in TextureOrMaterialExtensions)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}