using Lifestream.Enums;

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

    public static uint GetTerritoryId(ProfileHousingDistrict district)
        => (uint)(district switch
        {
            ProfileHousingDistrict.Mist => TerritoryTypeIdHousing.Mist,
            ProfileHousingDistrict.LavenderBeds => TerritoryTypeIdHousing.Lavender,
            ProfileHousingDistrict.Goblet => TerritoryTypeIdHousing.Goblet,
            ProfileHousingDistrict.Shirogane => TerritoryTypeIdHousing.Shirogane,
            ProfileHousingDistrict.Empyreum => TerritoryTypeIdHousing.Empyream,
            _ => TerritoryTypeIdHousing.Mist,
        });

    public static ProfileHousingDistrict GetDistrict(uint territoryId)
        => TryGetDistrictFromTerritoryId(territoryId, out ProfileHousingDistrict district) ? district : ProfileHousingDistrict.Mist;

    public static bool TryGetDistrictFromTerritoryId(uint territoryId, out ProfileHousingDistrict district)
    {
        ProfileHousingDistrict? resolvedDistrict = (TerritoryTypeIdHousing)territoryId switch
        {
            TerritoryTypeIdHousing.Mist => ProfileHousingDistrict.Mist,
            TerritoryTypeIdHousing.Lavender => ProfileHousingDistrict.LavenderBeds,
            TerritoryTypeIdHousing.Goblet => ProfileHousingDistrict.Goblet,
            TerritoryTypeIdHousing.Shirogane => ProfileHousingDistrict.Shirogane,
            TerritoryTypeIdHousing.Empyream => ProfileHousingDistrict.Empyreum,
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
        ProfileHousingDistrict? resolvedDistrict = territoryHousing.GetResidentialDistrict() switch
        {
            TerritoryTypeIdHousing.Mist => ProfileHousingDistrict.Mist,
            TerritoryTypeIdHousing.Lavender => ProfileHousingDistrict.LavenderBeds,
            TerritoryTypeIdHousing.Goblet => ProfileHousingDistrict.Goblet,
            TerritoryTypeIdHousing.Shirogane => ProfileHousingDistrict.Shirogane,
            TerritoryTypeIdHousing.Empyream => ProfileHousingDistrict.Empyreum,
            _ => null,
        };

        district = resolvedDistrict.GetValueOrDefault();
        return resolvedDistrict.HasValue;
    }
}
