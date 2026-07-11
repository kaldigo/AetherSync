namespace LightlessSync.Services.ModelDecimation;

internal static class ModelDecimationFilters
{
    // MODELS ONLY HERE, NOT MATERIALS
    internal static readonly string[] HairPaths =
    [
        "/hair/",
        "hir.mdl",
    ];

    internal static readonly string[] ClothingPaths =
    [
        "chara/equipment/",
        "/equipment/",

        "met.mdl",
        "top.mdl",
        "glv.mdl",
        "dwn.mdl",
        "sho.mdl",
    ];

    internal static readonly string[] AccessoryPaths =
    [
        "/accessory/",
        "chara/accessory/",

        "ear.mdl",
        "nek.mdl",
        "wrs.mdl",
        "ril.mdl",
        "rir.mdl",
    ];

    internal static readonly string[] BodyPaths =
    [
        "/body/",
        "chara/equipment/e0000/model/",
        "chara/equipment/e9903/model/",
        "chara/equipment/e0279/model/",
    ];

    internal static readonly string[] FaceHeadPaths =
    [
        "/face/",
        "/obj/face/",
        "/head/",
        "fac.mdl",
    ];

    internal static readonly string[] TailOrEarPaths =
    [
        "/tail/",
        "/obj/tail/",
        "/zear/",
        "/obj/zear/",

        "til.mdl",
        "zer.mdl",
    ];

    // BODY MATERIALS ONLY, NOT MESHES
    internal static readonly string[] BodyMaterials =
    [
        "b0001_bibo.mtrl",
        "b0101_bibo.mtrl",

        "b0001_a.mtrl",
        "b0001_b.mtrl",

        "b0101_a.mtrl",
        "b0101_b.mtrl",
    ];

    internal static string NormalizePath(string path)
        => path.Replace('\\', '/').ToLowerInvariant();

    internal static bool IsHairPath(string normalizedPath)
        => ContainsAny(normalizedPath, HairPaths);

    internal static bool IsClothingPath(string normalizedPath)
        => ContainsAny(normalizedPath, ClothingPaths);

    internal static bool IsAccessoryPath(string normalizedPath)
        => ContainsAny(normalizedPath, AccessoryPaths);

    internal static bool IsBodyPath(string normalizedPath)
        => ContainsAny(normalizedPath, BodyPaths);

    internal static bool IsFaceHeadPath(string normalizedPath)
        => ContainsAny(normalizedPath, FaceHeadPaths);

    internal static bool IsTailOrEarPath(string normalizedPath)
        => ContainsAny(normalizedPath, TailOrEarPaths);

    internal static bool ContainsAny(string normalizedPath, IReadOnlyList<string> markers)
    {
        for (var i = 0; i < markers.Count; i++)
        {
            if (normalizedPath.Contains(markers[i], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsBodyMaterial(string materialPath)
    {
        if (string.IsNullOrWhiteSpace(materialPath))
        {
            return false;
        }

        var normalized = NormalizePath(materialPath);
        if (normalized.Contains("/body/", StringComparison.Ordinal))
        {
            return true;
        }

        var nameStart = normalized.LastIndexOf('/');
        var fileName = nameStart >= 0 ? normalized[(nameStart + 1)..] : normalized;
        foreach (var marker in BodyMaterials)
        {
            if (fileName.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}