using Lifestream.Enums;
using System.Collections.Generic;

namespace LightlessSync.Services.Profiles;

public enum ProfileHousingDistrict
{
    Mist,
    Empyreum,
    Shirogane,
    LavenderBeds,
    Goblet
}

public enum ProfileHousingSize
{
    Small,
    Medium,
    Large
}

public readonly record struct ProfileHousingAddress(
    ProfileHousingDistrict District,
    int Ward,
    int Plot,
    ProfileHousingSize Size,
    bool IsLocked = false)
{
    private static readonly IReadOnlyDictionary<ProfileHousingDistrict, HashSet<int>> MediumPlots = new Dictionary<ProfileHousingDistrict, HashSet<int>>
    {
        [ProfileHousingDistrict.Empyreum] = new HashSet<int> { 21, 18, 17, 8, 7, 2, 26 },
        [ProfileHousingDistrict.Shirogane] = new HashSet<int> { 28, 24, 19, 1, 8, 13, 15 },
        [ProfileHousingDistrict.Goblet] = new HashSet<int> { 4, 6, 11, 12, 8, 25, 19 },
        [ProfileHousingDistrict.Mist] = new HashSet<int> { 1, 4, 6, 7, 14, 29, 30 },
        [ProfileHousingDistrict.LavenderBeds] = new HashSet<int> { 30, 27, 21, 5, 1, 16, 11 }
    };

    private static readonly IReadOnlyDictionary<ProfileHousingDistrict, HashSet<int>> LargePlots = new Dictionary<ProfileHousingDistrict, HashSet<int>>
    {
        [ProfileHousingDistrict.Empyreum] = new HashSet<int> { 22, 30, 12 },
        [ProfileHousingDistrict.Shirogane] = new HashSet<int> { 30, 16, 7 },
        [ProfileHousingDistrict.Goblet] = new HashSet<int> { 5, 13, 30 },
        [ProfileHousingDistrict.Mist] = new HashSet<int> { 2, 5, 15 },
        [ProfileHousingDistrict.LavenderBeds] = new HashSet<int> { 28, 3, 6 }
    };

    public bool IsValid => Ward is >= 1 and <= 30 && Plot is >= 1 and <= 60;

    public uint IconId => GetIconId(Size, IsLocked);

    public static int NormalizePlot(int plot)
    {
        if (plot <= 0)
            return plot;

        return plot > 30 ? plot - 30 : plot;
    }

    public static ProfileHousingSize GetSize(ProfileHousingDistrict district, int plot)
    {
        var normalizedPlot = NormalizePlot(plot);
        if (LargePlots.TryGetValue(district, out var large) && large.Contains(normalizedPlot))
            return ProfileHousingSize.Large;

        if (MediumPlots.TryGetValue(district, out var medium) && medium.Contains(normalizedPlot))
            return ProfileHousingSize.Medium;

        return ProfileHousingSize.Small;
    }

    public static uint GetIconId(ProfileHousingSize size, bool isLocked)
    {
        return (size, isLocked) switch
        {
            (ProfileHousingSize.Small, true) => 60751,
            (ProfileHousingSize.Medium, true) => 60752,
            (ProfileHousingSize.Large, true) => 60753,

            (ProfileHousingSize.Small, false) => 60754,
            (ProfileHousingSize.Medium, false) => 60755,
            (ProfileHousingSize.Large, false) => 60756,
            _ => 60754
        };
    }

    public static uint GetTerritoryId(ProfileHousingDistrict district) => district switch
    {
        ProfileHousingDistrict.Mist => 339u,
        ProfileHousingDistrict.LavenderBeds => 340u,
        ProfileHousingDistrict.Goblet => 341u,
        ProfileHousingDistrict.Shirogane => 641u,
        ProfileHousingDistrict.Empyreum => 979u,
        _ => 339u,
    };

    public static ProfileHousingDistrict GetDistrict(uint territoryId)
        => TryGetDistrictFromTerritoryId(territoryId, out ProfileHousingDistrict district) ? district : ProfileHousingDistrict.Mist;

    public static bool TryGetDistrictFromTerritoryId(uint territoryId, out ProfileHousingDistrict district)
    {
        ProfileHousingDistrict? resolvedDistrict = territoryId switch
        {
            339u => ProfileHousingDistrict.Mist,
            340u => ProfileHousingDistrict.LavenderBeds,
            341u => ProfileHousingDistrict.Goblet,
            641u => ProfileHousingDistrict.Shirogane,
            979u => ProfileHousingDistrict.Empyreum,
            _ => null,
        };

        district = resolvedDistrict.GetValueOrDefault();
        return resolvedDistrict.HasValue;
    }

    public static ResidentialAetheryteKind GetResidentialAetheryteKind(uint territoryId)
    {
        if (!TryGetDistrictFromTerritoryId(territoryId, out ProfileHousingDistrict district))
            return ResidentialAetheryteKind.None;

        return district switch
        {
            ProfileHousingDistrict.Mist => ResidentialAetheryteKind.Limsa,
            ProfileHousingDistrict.LavenderBeds => ResidentialAetheryteKind.Gridania,
            ProfileHousingDistrict.Goblet => ResidentialAetheryteKind.Uldah,
            ProfileHousingDistrict.Shirogane => ResidentialAetheryteKind.Kugane,
            ProfileHousingDistrict.Empyreum => ResidentialAetheryteKind.Foundation,
            _ => ResidentialAetheryteKind.None,
        };
    }

    public static bool TryGetDistrict(TerritoryTypeIdHousing territoryHousing, out ProfileHousingDistrict district)
    {
        ProfileHousingDistrict? resolvedDistrict = territoryHousing switch
        {
            TerritoryTypeIdHousing.Shirogane or
            TerritoryTypeIdHousing.ShiroganeApartment or
            TerritoryTypeIdHousing.ShiroganeSmall or
            TerritoryTypeIdHousing.ShiroganeMedium or
            TerritoryTypeIdHousing.ShiroganeLarge or
            TerritoryTypeIdHousing.ShiroganeFCRoom or
            TerritoryTypeIdHousing.ShiroganeFCWorkshop
            => ProfileHousingDistrict.Shirogane,

            TerritoryTypeIdHousing.Lavender or
            TerritoryTypeIdHousing.LavenderSmall or
            TerritoryTypeIdHousing.LavenderMedium or
            TerritoryTypeIdHousing.LavenderLarge or
            TerritoryTypeIdHousing.LavenderApartment or
            TerritoryTypeIdHousing.LavenderFCRoom or
            TerritoryTypeIdHousing.LavenderFCWorkshop
            => ProfileHousingDistrict.LavenderBeds,

            TerritoryTypeIdHousing.Mist or
            TerritoryTypeIdHousing.MistSmall or
            TerritoryTypeIdHousing.MistMedium or
            TerritoryTypeIdHousing.MistLarge or
            TerritoryTypeIdHousing.MistApartment or
            TerritoryTypeIdHousing.MistFCRoom or
            TerritoryTypeIdHousing.MistFCWorkshop
            => ProfileHousingDistrict.Mist,

            TerritoryTypeIdHousing.Goblet or
            TerritoryTypeIdHousing.GobletSmall or
            TerritoryTypeIdHousing.GobletMedium or
            TerritoryTypeIdHousing.GobletLarge or
            TerritoryTypeIdHousing.GobletApartment or
            TerritoryTypeIdHousing.GobletFCRoom or
            TerritoryTypeIdHousing.GobletFCWorkshop
            => ProfileHousingDistrict.Goblet,

            TerritoryTypeIdHousing.Empyream or
            TerritoryTypeIdHousing.EmpyreamSmall or
            TerritoryTypeIdHousing.EmpyreamMedium or
            TerritoryTypeIdHousing.EmpyreamLarge or
            TerritoryTypeIdHousing.EmpyreamApartment or
            TerritoryTypeIdHousing.EmpyreamFCRoom or
            TerritoryTypeIdHousing.EmpyreamFCWorkshop
            => ProfileHousingDistrict.Empyreum,
            _ => null,
        };

        district = resolvedDistrict.GetValueOrDefault();
        return resolvedDistrict.HasValue;
    }
}
