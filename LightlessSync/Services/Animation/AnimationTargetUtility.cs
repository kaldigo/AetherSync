using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace LightlessSync.Services.Animation;

internal static class AnimationTargetUtility
{
    private const int CharacterUtilityResourceHandlesOffset = 0x8;
    private const int FaceEstResourceIndex = 72;
    private const int EstControlEntrySize = 4;
    private const int EstSkeletonEntrySize = 2;
    private static readonly Regex FamilyCodeRegex = new(@"(?<![a-z0-9])([cdmw]\d{4})(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BaseSkeletonRegex = new(@"\bskl_[cdmw]\d{4}b\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FaceSkeletonRegex = new(@"\bskl_[cdmw]\d{4}f\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryGetPrimaryFamilyCode(string? glamourerStateBase64, out string familyCode)
    {
        familyCode = string.Empty;

        if (!TryParseGlamourerState(glamourerStateBase64, out var root))
            return false;

        var customize = root["Customize"] as JObject;
        if (customize == null)
            return false;

        var race = (Race)(customize[nameof(CustomizeIndex.Race)]?["Value"]?.ToObject<byte>() ?? 0);
        var clan = (SubRace)(customize[nameof(CustomizeIndex.Clan)]?["Value"]?.ToObject<byte>() ?? 0);
        var gender = (Gender)((customize[nameof(CustomizeIndex.Gender)]?["Value"]?.ToObject<byte>() ?? 0) + 1);

        var modelRace = ToModelRace(race, clan);
        if (modelRace == ModelRace.Unknown || gender == Gender.Unknown)
            return false;

        familyCode = "c" + Names.CombinedRace(gender, modelRace).ToRaceCode();
        return true;
    }

    public static bool TryGetPrimaryFaceTargetSkeletonGamePath(
        string? glamourerStateBase64,
        string familyCode,
        out string gamePath)
    {
        gamePath = string.Empty;

        if (!familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryParseGlamourerState(glamourerStateBase64, out var root))
            return false;

        var customize = root["Customize"] as JObject;
        if (customize == null)
            return false;

        var faceValue = customize[nameof(CustomizeIndex.Face)]?["Value"]?.ToObject<int>() ?? -1;
        if (faceValue <= 0)
            return false;

        if (!TryResolveHumanFaceSkeletonSetId(familyCode, faceValue, out var faceSkeletonSetId))
            return false;

        gamePath = faceSkeletonSetId == 0
            ? BuildVanillaSkeletonGamePath(familyCode)
            : BuildHumanFaceSkeletonGamePath(familyCode, faceSkeletonSetId);

        return !string.IsNullOrWhiteSpace(gamePath);
    }

    public static string BuildVanillaSkeletonGamePath(string familyCode)
    {
        if (string.IsNullOrWhiteSpace(familyCode) || familyCode.Length != 5)
            return string.Empty;

        var normalized = familyCode.Trim().ToLowerInvariant();
        return normalized[0] switch
        {
            'c' => $"chara/human/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            'd' => $"chara/demihuman/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            'm' => $"chara/monster/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            'w' => $"chara/weapon/{normalized}/skeleton/base/b0001/skl_{normalized}b0001.sklb",
            _ => string.Empty,
        };
    }

    public static string BuildHumanFaceSkeletonGamePath(string familyCode, int faceSlot)
    {
        if (string.IsNullOrWhiteSpace(familyCode)
            || familyCode.Length != 5
            || !familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)
            || faceSlot <= 0)
        {
            return string.Empty;
        }

        var normalized = familyCode.Trim().ToLowerInvariant();
        return $"chara/human/{normalized}/skeleton/face/f{faceSlot:0000}/skl_{normalized}f{faceSlot:0000}.sklb";
    }

    public static bool IsBaseSkeletonGamePath(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return false;

        var normalized = gamePath.Replace('\\', '/').Trim().TrimStart('/');
        return normalized.Contains("/skeleton/base/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsFaceSkeletonGamePath(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return false;

        var normalized = gamePath.Replace('\\', '/').Trim().TrimStart('/');
        return normalized.Contains("/skeleton/face/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsBaseSkeletonName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var normalized = rawName.Replace('\\', '/').Trim().TrimStart('/');
        return IsBaseSkeletonGamePath(normalized)
            || BaseSkeletonRegex.IsMatch(normalized);
    }

    public static bool IsFaceSkeletonName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var normalized = rawName.Replace('\\', '/').Trim().TrimStart('/');
        return IsFaceSkeletonGamePath(normalized)
            || FaceSkeletonRegex.IsMatch(normalized);
    }

    public static bool PathContainsFamilyCode(string? gamePath, string familyCode)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(familyCode))
            return false;

        foreach (Match match in FamilyCodeRegex.Matches(gamePath))
        {
            if (string.Equals(match.Groups[1].Value, familyCode, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static IEnumerable<string> CollectFamilyCodes(IEnumerable<string> gamePaths)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (var gamePath in gamePaths)
        {
            if (string.IsNullOrWhiteSpace(gamePath))
                continue;

            foreach (Match match in FamilyCodeRegex.Matches(gamePath))
                result.Add(match.Groups[1].Value.ToLowerInvariant());
        }

        return result;
    }

    private static ModelRace ToModelRace(Race race, SubRace clan)
        => clan switch
        {
            SubRace.Midlander => ModelRace.Midlander,
            SubRace.Highlander => ModelRace.Highlander,
            _ => race switch
            {
                Race.Elezen => ModelRace.Elezen,
                Race.Lalafell => ModelRace.Lalafell,
                Race.Miqote => ModelRace.Miqote,
                Race.Roegadyn => ModelRace.Roegadyn,
                Race.AuRa => ModelRace.AuRa,
                Race.Hrothgar => ModelRace.Hrothgar,
                Race.Viera => ModelRace.Viera,
                _ => ModelRace.Unknown,
            },
        };

    private static bool TryParseGlamourerState(string? glamourerStateBase64, out JObject root)
    {
        root = null!;

        if (string.IsNullOrWhiteSpace(glamourerStateBase64))
            return false;

        try
        {
            var bytes = Convert.FromBase64String(glamourerStateBase64);
            if (bytes.Length == 0)
                return false;

            string json;
            if (bytes[0] == (byte)'{')
            {
                json = Encoding.UTF8.GetString(bytes);
            }
            else
            {
                using var compressed = new MemoryStream(bytes, 1, bytes.Length - 1, writable: false);
                using var zip = new GZipStream(compressed, CompressionMode.Decompress);
                using var result = new MemoryStream();
                zip.CopyTo(result);
                json = Encoding.UTF8.GetString(result.ToArray());
            }

            root = JObject.Parse(json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseHumanRaceSexId(string familyCode, out ushort raceSexId)
    {
        raceSexId = 0;

        if (string.IsNullOrWhiteSpace(familyCode)
            || familyCode.Length != 5
            || !familyCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ushort.TryParse(familyCode.AsSpan(1), out raceSexId) && raceSexId > 0;
    }

    private static unsafe bool TryResolveHumanFaceSkeletonSetId(string familyCode, int facePrimaryId, out int faceSkeletonSetId)
    {
        faceSkeletonSetId = 0;

        if (facePrimaryId <= 0
            || facePrimaryId > ushort.MaxValue
            || !TryParseHumanRaceSexId(familyCode, out var raceSexId))
        {
            return false;
        }

        var characterUtility = CharacterUtility.Instance();
        if (characterUtility == null)
            return false;

        var resourceHandles = (ResourceHandle**)((byte*)characterUtility + CharacterUtilityResourceHandlesOffset);
        var faceEstResource = resourceHandles[FaceEstResourceIndex];
        if (faceEstResource == null)
            return false;

        ReadOnlySpan<byte> estData;
        try
        {
            estData = faceEstResource->GetDataSpan();
        }
        catch
        {
            return false;
        }

        return TryReadFaceSkeletonSetId(estData, raceSexId, (ushort)facePrimaryId, out faceSkeletonSetId);
    }

    internal static bool TryReadFaceSkeletonSetId(ReadOnlySpan<byte> estData, ushort raceSexId,
        ushort faceSetId, out int faceSkeletonSetId)
    {
        faceSkeletonSetId = 0;
        if (raceSexId == 0 || faceSetId == 0 || estData.Length < sizeof(int))
            return false;

        var entryCount = BinaryPrimitives.ReadInt32LittleEndian(estData);
        if (entryCount < 0 || sizeof(int) + (long)entryCount * (EstControlEntrySize + EstSkeletonEntrySize) > estData.Length)
            return false;

        var skeletonTableOffset = sizeof(int) + entryCount * EstControlEntrySize;
        for (var i = 0; i < entryCount; i++)
        {
            var controlOffset = sizeof(int) + i * EstControlEntrySize;
            var setId = BinaryPrimitives.ReadUInt16LittleEndian(estData.Slice(controlOffset, sizeof(ushort)));
            var entryRaceSexId = BinaryPrimitives.ReadUInt16LittleEndian(estData.Slice(controlOffset + sizeof(ushort), sizeof(ushort)));
            if (entryRaceSexId != raceSexId || setId != faceSetId)
                continue;

            var skeletonOffset = skeletonTableOffset + i * EstSkeletonEntrySize;
            faceSkeletonSetId = BinaryPrimitives.ReadUInt16LittleEndian(estData.Slice(skeletonOffset, sizeof(ushort)));
            return true;
        }

        return true;
    }
}
