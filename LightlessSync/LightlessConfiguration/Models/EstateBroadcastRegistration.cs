using Lifestream.Enums;
using System.Text.Json.Serialization;

namespace LightlessSync.LightlessConfiguration.Models;

public enum EstateKind
{
    House,
    Apartment,
}

public enum EstateApartmentDivision : byte
{
    None = 0,
    Main = 1,
    Subdivision = 2,
}

/// <summary>
/// Current-world address for either a house or apartment. Houses use Plot.
/// Apartments use ApartmentDivision and Room. District is always the "base"
/// district (ex: "Mist" -- not "MistSmall" or whatever).
/// </summary>
public readonly record struct EstateAddress(
    ushort WorldId,
    TerritoryTypeIdHousing District,
    EstateKind Kind,
    byte Ward,
    byte Plot,
    EstateApartmentDivision ApartmentDivision,
    ushort Room)
{
    private const ushort MaxApartmentRoomNumber = 90;

    [JsonIgnore]
    public bool IsValid
        => WorldId != 0
            && District.IsBaseResidentialDistrict()
            && Ward is >= 1 and <= 30
            && Kind switch
            {
                EstateKind.House => Plot is >= 1 and <= 60
                    && ApartmentDivision == EstateApartmentDivision.None
                    && Room == 0,
                EstateKind.Apartment => Plot == 0
                    && ApartmentDivision is EstateApartmentDivision.Main or EstateApartmentDivision.Subdivision
                    && Room is >= 1 and <= MaxApartmentRoomNumber,
                _ => false,
            };

    public static EstateAddress House(ushort worldId, TerritoryTypeIdHousing district, byte ward, byte plot)
        => new(worldId, district, EstateKind.House, ward, plot, EstateApartmentDivision.None, 0);

    public static EstateAddress Apartment(
        ushort worldId,
        TerritoryTypeIdHousing district,
        byte ward,
        EstateApartmentDivision division,
        ushort room)
        => new(worldId, district, EstateKind.Apartment, ward, 0, division, room);

    public string ToDisplayString(string? worldName = null)
    {
        var world = string.IsNullOrWhiteSpace(worldName) ? $"World {WorldId}" : worldName.Trim();
        var district = District switch
        {
            TerritoryTypeIdHousing.Mist => "Mist",
            TerritoryTypeIdHousing.Lavender => "Lavender Beds",
            TerritoryTypeIdHousing.Goblet => "The Goblet",
            TerritoryTypeIdHousing.Shirogane => "Shirogane",
            TerritoryTypeIdHousing.Empyream => "Empyreum",
            _ => $"District {(uint)District}",
        };

        return Kind switch
        {
            EstateKind.House => $"{world} · {district} · Ward {Ward} · Plot {Plot}",
            EstateKind.Apartment => $"{world} · {district} · Ward {Ward} · "
                + $"{(ApartmentDivision == EstateApartmentDivision.Subdivision ? "Subdivision " : string.Empty)}Apartment {Room}",
            _ => $"{world} · {district}",
        };
    }

    public override string ToString() => ToDisplayString();
}

/// <summary>
/// Registration of an estate and the syncshell to broadcast there.
/// This is the DTO that's serialized to JSON and saved in config.
///
/// Syncshells and their permissions are per-service and per-user, so both
/// identities are part of the registration key.
/// </summary>
[Serializable]
public sealed class EstateBroadcastRegistration
{
    public string ServiceUri { get; set; } = string.Empty;
    public string UserUid { get; set; } = string.Empty;
    public EstateAddress Estate { get; set; }
    public string SyncshellGid { get; set; } = string.Empty;
    public string LastKnownSyncshellName { get; set; } = string.Empty;
    public bool IncludeYard { get; set; } = true;

    [JsonIgnore]
    public bool IsValid
        => Estate.IsValid
            && !string.IsNullOrWhiteSpace(ServiceUri)
            && !string.IsNullOrWhiteSpace(UserUid)
            && !string.IsNullOrWhiteSpace(SyncshellGid);

    public bool IsFor(string serviceUri, string userUid, EstateAddress estate)
        => Estate == estate
            && ServiceUrisEqual(ServiceUri, serviceUri)
            && string.Equals(UserUid, userUid, StringComparison.Ordinal);

    public static bool ServiceUrisEqual(string? left, string? right)
    {
        var normalizedLeft = NormalizeServiceUri(left);
        var normalizedRight = NormalizeServiceUri(right);
        if (normalizedLeft.Length == 0 || normalizedRight.Length == 0)
            return false;

        return string.Equals(
            normalizedLeft,
            normalizedRight,
            StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeServiceUri(string? serviceUri)
        => string.IsNullOrWhiteSpace(serviceUri)
            ? string.Empty
            : serviceUri.Trim().TrimEnd('/');
}
