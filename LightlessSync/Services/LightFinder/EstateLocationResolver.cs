using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lifestream.Enums;
using LightlessSync.LightlessConfiguration.Models;

namespace LightlessSync.Services.LightFinder;

public enum EstateLocationArea
{
    Interior,
    Yard,
}

public readonly record struct EstateLocation(EstateAddress Address, EstateLocationArea Area);

public enum EstateLocationResolutionStatus
{
    /// <summary>
    /// Housing data is incomplete or weird. (Such as a plot number that shouldn't exist.)
    /// </summary>
    Unknown,

    /// <summary>Location resolved correctly, but they're not at an estate.</summary>
    NotAtEstate,

    /// <summary>They're at an estate, and we have the (validated) address for it.</summary>
    Resolved,
}

public enum EstateLocationResolutionReason
{
    None,
    WorldUnavailable,
    TerritoryUnavailable,
    HousingManagerUnavailable,
    HousingDataUnavailable,
    HousingDataInconsistent,
    NotInHousing,
    NotOnPlot,
    UnsupportedHousing,
}

public readonly record struct EstateLocationResolution(
    EstateLocationResolutionStatus Status,
    EstateLocation? Location,
    EstateLocationResolutionReason Reason)
{
    public static EstateLocationResolution Unknown(EstateLocationResolutionReason reason)
        => new(EstateLocationResolutionStatus.Unknown, Location: null, reason);

    public static EstateLocationResolution NotAtEstate(EstateLocationResolutionReason reason)
        => new(EstateLocationResolutionStatus.NotAtEstate, Location: null, reason);

    public static EstateLocationResolution At(EstateAddress address, EstateLocationArea area)
        => new(EstateLocationResolutionStatus.Resolved, new EstateLocation(address, area), EstateLocationResolutionReason.None);
}

/// <summary>
/// Responsible for figuring out what estate the player is at, if any.
/// Super defensive code, checks all sorts of conditions in case things go awry
/// in future updates.
///
/// Also, all of this requires the framework thread.
/// </summary>
public sealed class EstateLocationResolver(
    DalamudUtilService dalamudUtil,
    IClientState clientState,
    IPlayerState playerState)
{
    /// <summary>
    /// Figures out which estate the player is at, if any.
    /// </summary>
    public unsafe EstateLocationResolution ResolveOnFrameworkThread()
    {
        dalamudUtil.EnsureIsOnFramework();

        if (dalamudUtil.IsZoning)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataUnavailable);

        var currentWorld = playerState.CurrentWorld.RowId;
        if (currentWorld is 0 or > ushort.MaxValue)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.WorldUnavailable);

        var currentTerritory = clientState.TerritoryType;
        if (currentTerritory == 0)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.TerritoryUnavailable);

        var housing = HousingManager.Instance();
        if (housing == null)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingManagerUnavailable);

        var worldId = (ushort)currentWorld;
        if (IsApartmentLobbyTerritory(currentTerritory))
            return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.UnsupportedHousing);

        var activeTerritory = housing->CurrentTerritory;
        if (activeTerritory == null)
            return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.NotInHousing);

        if (!activeTerritory->IsLoaded())
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataUnavailable);

        return activeTerritory->GetTerritoryType() switch
        {
            HousingTerritoryType.Indoor
                when housing->IndoorTerritory != null
                    && (HousingTerritory*)housing->IndoorTerritory == activeTerritory
                => ResolveInterior(housing->IndoorTerritory, worldId),
            HousingTerritoryType.Outdoor
                when housing->OutdoorTerritory != null
                    && (HousingTerritory*)housing->OutdoorTerritory == activeTerritory
                => ResolveYard(housing, worldId, currentTerritory),
            HousingTerritoryType.Workshop
                when housing->WorkshopTerritory != null
                    && (HousingTerritory*)housing->WorkshopTerritory == activeTerritory
                => EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.UnsupportedHousing),
            HousingTerritoryType.None
                => EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.UnsupportedHousing),
            _ => EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent),
        };
    }

    private static unsafe EstateLocationResolution ResolveInterior(
        IndoorTerritory* indoor,
        ushort currentWorld)
    {
        var house = indoor->HouseId;
        if (house.WorldId != 0 && house.WorldId != currentWorld || house.WardIndex >= 30)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);

        var originalTerritoryId = HousingManager.GetOriginalHouseTerritoryTypeId();
        if (IsMissingTerritoryId(originalTerritoryId) && IsMissingTerritoryId(house.TerritoryTypeId))
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataUnavailable);

        if (!TryGetResidentialDistrict(originalTerritoryId, out var district)
            && !TryGetResidentialDistrict(house.TerritoryTypeId, out district))
            return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.UnsupportedHousing);

        // See https://github.com/aers/FFXIVClientStructs/blob/50e46a849ce2b2ada83e8fe4209c50b6a34d7695/FFXIVClientStructs/FFXIV/Client/Game/HousingManager.cs#L194
        const byte apartmentFlag = 0x80;
        const byte unitIndexMask = 0x7F;
        var rawUnit = house.Unit.Value;
        var isApartment = (rawUnit & apartmentFlag) != 0;
        var unitIndex = (byte)(rawUnit & unitIndexMask);

        var ward = checked((byte)(house.WardIndex + 1));
        if (isApartment)
        {
            var room = house.RoomNumber;
            switch (room)
            {
                case <= 0:
                    return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.NotInHousing);
                case > 90:
                    return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);
            }

            var division = unitIndex switch
            {
                0 => EstateApartmentDivision.Main,
                1 => EstateApartmentDivision.Subdivision,
                _ => EstateApartmentDivision.None,
            };
            if (division == EstateApartmentDivision.None)
                return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);

            var address = EstateAddress.Apartment(currentWorld, district, ward, division, (ushort)room);
            return address.IsValid
                ? EstateLocationResolution.At(address, EstateLocationArea.Interior)
                : EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);
        }

        if (house.IsWorkshop || house.RoomNumber != 0)
            return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.UnsupportedHousing);

        if (unitIndex >= 60)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);

        var houseAddress = EstateAddress.House(currentWorld, district, ward, checked((byte)(unitIndex + 1)));
        return houseAddress.IsValid
            ? EstateLocationResolution.At(houseAddress, EstateLocationArea.Interior)
            : EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);
    }

    private static unsafe EstateLocationResolution ResolveYard(
        HousingManager* housing,
        ushort currentWorld,
        uint currentTerritory)
    {
        if (housing->OutdoorTerritory == null)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataUnavailable);

        if (!TryGetResidentialDistrict(currentTerritory, out var district))
            return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.UnsupportedHousing);

        var plotIndex = housing->GetCurrentPlot();
        switch (plotIndex)
        {
            case < 0: // road or common area, in an apartment, etc.
                return EstateLocationResolution.NotAtEstate(EstateLocationResolutionReason.NotOnPlot);
            case >= 60: // plots don't go this high
                return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);
        }

        var wardIndex = housing->GetCurrentWard();
        if (wardIndex is < 0 or >= 30)
            return EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);

        var address = EstateAddress.House(
            currentWorld,
            district,
            checked((byte)(wardIndex + 1)),
            checked((byte)(plotIndex + 1)));
        return address.IsValid
            ? EstateLocationResolution.At(address, EstateLocationArea.Yard)
            : EstateLocationResolution.Unknown(EstateLocationResolutionReason.HousingDataInconsistent);
    }

    private static bool TryGetResidentialDistrict(uint territoryId, out TerritoryTypeIdHousing district)
    {
        district = ((TerritoryTypeIdHousing)territoryId).GetResidentialDistrict();
        return district != TerritoryTypeIdHousing.None;
    }

    private static bool IsMissingTerritoryId(uint territoryId)
        => territoryId is 0 or ushort.MaxValue;

    private static bool IsApartmentLobbyTerritory(uint territoryId)
        => territoryId is 573 or 574 or 575 or 654 or 985;
}
