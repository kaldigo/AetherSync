using Lifestream.Enums;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace LightlessSync.Services
{
    public class LocationShareService : DisposableMediatorSubscriberBase
    {
        private readonly record struct LocationCacheEntry(LocationInfo Location, DateTimeOffset ExpiresAt);

        private readonly DalamudUtilService _dalamudUtilService;
        private readonly ApiController _apiController;
        private readonly IMemoryCache _locations = new MemoryCache(new MemoryCacheOptions());
        private readonly IMemoryCache _sharingStatus = new MemoryCache(new MemoryCacheOptions());
        private CancellationTokenSource _resetToken = new();
        private uint? _lastSentInstanceId;

        public LocationShareService(ILogger<LocationShareService> logger, LightlessMediator mediator, DalamudUtilService dalamudUtilService, ApiController apiController) : base(logger, mediator)
        {
            _dalamudUtilService = dalamudUtilService;
            _apiController = apiController;


            Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
            {
                _lastSentInstanceId = null;
                var resetToken = Interlocked.Exchange(ref _resetToken, new());
                resetToken.Cancel();
                resetToken.Dispose();
                NotifyStateChanged();
            });
            Mediator.Subscribe<ConnectedMessage>(this, (msg) =>
            {
                PushLocation();
                _ = RequestAllLocation(_resetToken.Token);
            } );
            Mediator.Subscribe<LocationSharingMessage>(this, UpdateLocationList);
            Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => PushLocation());
            Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => CheckInstanceChange());
        }

        private void PushLocation()
            => _ = PushLocationAsync();

        private async Task PushLocationAsync()
        {
            var mapData = _dalamudUtilService.GetMapData();
            _lastSentInstanceId = mapData.InstanceId;
            try
            {
                await _apiController.UpdateLocation(new LocationDto(new UserData(_apiController.UID, _apiController.DisplayName), mapData)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not update shared location");
            }
        }

        private void CheckInstanceChange()
        {
            if (_lastSentInstanceId is not { } lastInstance) return;
            if (_dalamudUtilService.IsZoning || !_dalamudUtilService.IsLoggedIn) return;

            if (_dalamudUtilService.GetCurrentInstanceId() == lastInstance) return;

            PushLocation();
        }

        private void UpdateLocationList(LocationSharingMessage msg)
        {
            if (_locations.TryGetValue(msg.User.UID, out _) && msg.LocationInfo.ServerId is 0)
            {
                _locations.Remove(msg.User.UID);
                NotifyStateChanged();
                return;
            }

            if ( msg.LocationInfo.ServerId is not 0 && msg.ExpireAt > DateTime.UtcNow)
            {
                AddLocationInfo(msg.User.UID, msg.LocationInfo, msg.ExpireAt);
                NotifyStateChanged();
            }
        }

        private void AddLocationInfo(string uid, LocationInfo location, DateTimeOffset expireAt)
            => AddLocationInfo(uid, location, expireAt, _resetToken.Token);

        private async Task RequestAllLocation(CancellationToken resetToken)
        {
            try
            {
                var (data, status) = await _apiController.RequestAllLocationInfo().ConfigureAwait(false);
                if (resetToken.IsCancellationRequested)
                {
                    return;
                }

                foreach (var dto in data)
                {
                    AddLocationInfo(dto.LocationDto.User.UID, dto.LocationDto.Location, dto.ExpireAt, resetToken);
                }

                foreach (var dto in status)
                {
                    AddStatus(dto.User.UID, dto.ExpireAt, resetToken);
                }

                NotifyStateChanged();
            }
            catch (Exception) when (resetToken.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Could not load shared locations");
            }
        }

        private void AddLocationInfo(string uid, LocationInfo location, DateTimeOffset expireAt, CancellationToken resetToken)
        {
            _locations.Set(uid, new LocationCacheEntry(location, expireAt), CreateCacheOptions(expireAt, resetToken));
        }

        private void AddStatus(string uid, DateTimeOffset expireAt)
            => AddStatus(uid, expireAt, _resetToken.Token);

        private void AddStatus(string uid, DateTimeOffset expireAt, CancellationToken resetToken)
        {
            _sharingStatus.Set(uid, expireAt, CreateCacheOptions(expireAt, resetToken));
        }

        private static MemoryCacheEntryOptions CreateCacheOptions(DateTimeOffset expireAt, CancellationToken resetToken)
            => new MemoryCacheEntryOptions()
                .SetAbsoluteExpiration(expireAt)
                .AddExpirationToken(new CancellationChangeToken(resetToken));

        internal LocationShareSnapshot GetSnapshot(string uid)
        {
            var hasLocation = _locations.TryGetValue<LocationCacheEntry>(uid, out var location);
            var sharingUntil = _sharingStatus.TryGetValue<DateTimeOffset>(uid, out var expiresAt)
                ? expiresAt
                : DateTimeOffset.MinValue;

            return new LocationShareSnapshot(
                hasLocation ? location.Location : null,
                hasLocation ? _dalamudUtilService.LocationToString(location.Location) : string.Empty,
                hasLocation ? location.ExpiresAt : DateTimeOffset.MinValue,
                sharingUntil);
        }

        public AddressBookEntryTuple? GetAddressBookEntryByLocation(LocationInfo location)
        {
            if (location.ServerId is 0 || location.TerritoryId is 0)
            {
                return null;
            }

            var territoryHousing = (TerritoryTypeIdHousing)location.TerritoryId;

            if (territoryHousing == TerritoryTypeIdHousing.None || !Enum.IsDefined(typeof(TerritoryTypeIdHousing), territoryHousing))
            {
                return null;
            }

            var city = GetResidentialAetheryteKind(territoryHousing);

            if (city == ResidentialAetheryteKind.None)
            {
                return null;
            }

            if (location.HouseId is not 0 and not 100)
            {
                AddressBookEntryTuple addressEntry = (
                    Name: "",
                    World: (int)location.ServerId,
                    City: (int)city,
                    Ward: (int)location.WardId,
                    PropertyType: 0,
                    Plot: (int)location.HouseId,
                    Apartment: 0,
                    ApartmentSubdivision: location.DivisionId == 2,
                    AliasEnabled: false,
                    Alias: ""
                );
                return addressEntry;
            }
            else if (location.HouseId is 100)
            {
                AddressBookEntryTuple addressEntry = (
                    Name: "",
                    World: (int)location.ServerId,
                    City: (int)city,
                    Ward: (int)location.WardId,
                    PropertyType: 1,
                    Plot: 0,
                    Apartment: (int)location.RoomId,
                    ApartmentSubdivision: location.DivisionId == 2,
                    AliasEnabled: false,
                    Alias: ""
                );
                return addressEntry;
            }

            return null;
        }

        private ResidentialAetheryteKind GetResidentialAetheryteKind(TerritoryTypeIdHousing territoryHousing)
        {
            return territoryHousing switch
            {
                TerritoryTypeIdHousing.Shirogane or
                TerritoryTypeIdHousing.ShiroganeApartment or
                TerritoryTypeIdHousing.ShiroganeSmall or
                TerritoryTypeIdHousing.ShiroganeMedium or
                TerritoryTypeIdHousing.ShiroganeLarge or
                TerritoryTypeIdHousing.ShiroganeFCRoom or
                TerritoryTypeIdHousing.ShiroganeFCWorkshop
                => ResidentialAetheryteKind.Kugane,
                
                TerritoryTypeIdHousing.Lavender or
                TerritoryTypeIdHousing.LavenderSmall or
                TerritoryTypeIdHousing.LavenderMedium or
                TerritoryTypeIdHousing.LavenderLarge or
                TerritoryTypeIdHousing.LavenderApartment or
                TerritoryTypeIdHousing.LavenderFCRoom or
                TerritoryTypeIdHousing.LavenderFCWorkshop
                => ResidentialAetheryteKind.Gridania,
                
                TerritoryTypeIdHousing.Mist or
                TerritoryTypeIdHousing.MistSmall or
                TerritoryTypeIdHousing.MistMedium or
                TerritoryTypeIdHousing.MistLarge or
                TerritoryTypeIdHousing.MistApartment or
                TerritoryTypeIdHousing.MistFCRoom or
                TerritoryTypeIdHousing.MistFCWorkshop
                => ResidentialAetheryteKind.Limsa,
                
                TerritoryTypeIdHousing.Goblet or
                TerritoryTypeIdHousing.GobletSmall or
                TerritoryTypeIdHousing.GobletMedium or
                TerritoryTypeIdHousing.GobletLarge or
                TerritoryTypeIdHousing.GobletApartment or
                TerritoryTypeIdHousing.GobletFCRoom or
                TerritoryTypeIdHousing.GobletFCWorkshop
                => ResidentialAetheryteKind.Uldah,
                
                TerritoryTypeIdHousing.Empyream or
                TerritoryTypeIdHousing.EmpyreamSmall or
                TerritoryTypeIdHousing.EmpyreamMedium or
                TerritoryTypeIdHousing.EmpyreamLarge or
                TerritoryTypeIdHousing.EmpyreamApartment or
                TerritoryTypeIdHousing.EmpyreamFCRoom or
                TerritoryTypeIdHousing.EmpyreamFCWorkshop
                => ResidentialAetheryteKind.Foundation,
                
                _ => ResidentialAetheryteKind.None
            };
        }

        public string? GetMapAddressByLocation(LocationInfo location)
        {
            string? liString = null;
            var territoryHousing = (TerritoryTypeIdHousing)location.TerritoryId;
            if (GetResidentialAetheryteKind(territoryHousing) == ResidentialAetheryteKind.None)
            {
                liString = _dalamudUtilService.LocationToLifestream(location);
            }
            return liString;
        }

        public void UpdateSharingStatus(List<string> users, DateTimeOffset expireAt)
        {
            foreach (var user in users)
            {
                AddStatus(user, expireAt);
            }

            NotifyStateChanged();
        }

        private void NotifyStateChanged()
            => Mediator.Publish(new LocationShareStateChangedMessage());

        protected override void Dispose(bool disposing)
        {
            _resetToken.Cancel();
            _resetToken.Dispose();
            _locations.Dispose();
            _sharingStatus.Dispose();
            base.Dispose(disposing);
        }
        
    }

    internal readonly record struct LocationShareSnapshot(
        LocationInfo? ReceivedLocation,
        string ReceivedLocationText,
        DateTimeOffset ReceivedUntil,
        DateTimeOffset SharedUntil);
}