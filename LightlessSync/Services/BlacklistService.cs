using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services
{
    public sealed class BlacklistService : DisposableMediatorSubscriberBase
    {
        private readonly Lock _lock = new();
        private readonly Lazy<ApiController> _api;
        private readonly HashSet<string> _blacklistedUids = new(StringComparer.Ordinal);

        public BlacklistService(
            ILogger<BlacklistService> logger,
            LightlessMediator mediator,
            Lazy<ApiController> api)
            : base(logger, mediator)
        {
            _api = api;

            Mediator.Subscribe<ConnectedMessage>(this, _ => RefreshFromServerAsync());
            Mediator.Subscribe<HubReconnectedMessage>(this, _ => RefreshFromServerAsync());
            Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearLocal());
        }

        public bool IsBlacklisted(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return false;
            lock (_lock) return _blacklistedUids.Contains(uid);
        }

        public string[] GetAll()
        {
            lock (_lock)
                return [.. _blacklistedUids.Order(StringComparer.Ordinal)];
        }

        public async Task RefreshFromServerAsync()
        {
            try
            {
                var list = await _api.Value.UserGetBlacklistedUsers().ConfigureAwait(false);

                var uids = list
                    .Select(x => x.BlacklistedUser.UID) 
                    .Where(uid => !string.IsNullOrWhiteSpace(uid))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                lock (_lock)
                {
                    _blacklistedUids.Clear();
                    foreach (var uid in uids)
                        _blacklistedUids.Add(uid);
                }

                Logger.LogInformation("Refreshed blacklist from server: {count} entries", uids.Count);

                Mediator.Publish(new RefreshUiMessage());
                Mediator.Publish(new VisibilityChange());
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to refresh blacklist from server.");
            }
        }

        public async Task<bool> TryBlockCIDAsync(string hashedCID)
        {
            if (string.IsNullOrWhiteSpace(hashedCID)) return false;

            try
            {
                await _api.Value.TryUserBlacklistByHashedCid(hashedCID).ConfigureAwait(false);
                Mediator.Publish(new RefreshUiMessage());
                Mediator.Publish(new VisibilityChange());
                return true;
            }
            catch (Exception ex)
            {
                lock (_lock) _blacklistedUids.Remove(hashedCID);
                Logger.LogError(ex, "Failed to block {HashedCID} server-side.", hashedCID   );
                return false;
            }
        }

        public async Task<bool> BlockAsync(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return false;

            bool added;
            lock (_lock) added = _blacklistedUids.Add(uid);
            if (!added) return false;

            try
            {
                await _api.Value.UserBlacklist(uid).ConfigureAwait(false);
                Mediator.Publish(new RefreshUiMessage());
                Mediator.Publish(new VisibilityChange());
                return true;
            }
            catch (Exception ex)
            {
                lock (_lock) _blacklistedUids.Remove(uid);
                Logger.LogError(ex, "Failed to block {Uid} server-side.", uid);
                return false;
            }
        }

        public async Task<bool> UnblockAsync(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return false;

            bool removed;
            lock (_lock) removed = _blacklistedUids.Remove(uid);
            if (!removed) return false;

            try
            {
                await _api.Value.UserUnblacklist(uid).ConfigureAwait(false);
                Mediator.Publish(new RefreshUiMessage());
                Mediator.Publish(new VisibilityChange());
                return true;
            }
            catch (Exception ex)
            {
                lock (_lock) _blacklistedUids.Add(uid);
                Logger.LogError(ex, "Failed to unblock {Uid} server-side.", uid);
                return false;
            }
        }

        private void ClearLocal()
        {
            lock (_lock) _blacklistedUids.Clear();
            Mediator.Publish(new RefreshUiMessage());
            Mediator.Publish(new VisibilityChange());
        }
    }
}