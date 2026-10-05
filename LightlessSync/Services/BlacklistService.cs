using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services
{
    public sealed class BlacklistService : DisposableMediatorSubscriberBase
    {
        private readonly Lock _lock = new();
        private readonly Lazy<ApiController> _api;
        private readonly HashSet<string> _blacklistedUids = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _mutationLock = new(1, 1);
        private int _connectionGeneration;

        public BlacklistService(
            ILogger<BlacklistService> logger,
            LightlessMediator mediator,
            Lazy<ApiController> api)
            : base(logger, mediator)
        {
            _api = api;

            Mediator.Subscribe<ActiveServerChangedMessage>(this, _ => ClearLocal());
            Mediator.Subscribe<ConnectedMessage>(this, _ => RefreshForConnection());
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
            await _mutationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ApiController api = _api.Value;
                ApiConnectionSession? session = api.ConnectionSession;
                if (session is null)
                    return;

                int generation;
                lock (_lock) generation = _connectionGeneration;

                var list = await api.UserGetBlacklistedUsers(session, CancellationToken.None).ConfigureAwait(false);

                var uids = list
                    .Select(x => x.BlacklistedUser.UID)
                    .Where(uid => !string.IsNullOrWhiteSpace(uid))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                lock (_lock)
                {
                    if (generation != _connectionGeneration
                        || !ReferenceEquals(session, api.ConnectionSession))
                    {
                        return;
                    }

                    _blacklistedUids.Clear();
                    foreach (var uid in uids)
                        _blacklistedUids.Add(uid);
                }

                Logger.LogInformation("Refreshed blacklist from server: {count} entries", uids.Count);

                PublishChanged();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to refresh blacklist from server.");
            }
            finally
            {
                _mutationLock.Release();
            }
        }

        public Task<bool> TryBlockCIDAsync(string hashedCID)
        {
            ApiConnectionSession? session = _api.Value.ConnectionSession;
            return session is null ? Task.FromResult(false) : TryBlockCIDAsync(session, hashedCID);
        }

        internal async Task<bool> TryBlockCIDAsync(ApiConnectionSession session, string hashedCID)
        {
            ApiController api = _api.Value;
            if (string.IsNullOrWhiteSpace(hashedCID) || session.Lifetime.IsCancellationRequested
                || !ReferenceEquals(session, api.ConnectionSession))
                return false;

            try
            {
                await api.TryUserBlacklistByHashedCid(session, hashedCID, CancellationToken.None).ConfigureAwait(false);
                if (!ReferenceEquals(session, api.ConnectionSession))
                    return false;

                PublishChanged();
                return true;
            }
            catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to block {HashedCID} server-side.", hashedCID);
                return false;
            }
        }

        public Task<bool> BlockAsync(string uid)
            => SetBlacklistedAsync(uid, blacklisted: true);

        public Task<bool> UnblockAsync(string uid)
            => SetBlacklistedAsync(uid, blacklisted: false);

        private async Task<bool> SetBlacklistedAsync(string uid, bool blacklisted)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return false;

            await _mutationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ApiController api = _api.Value;
                ApiConnectionSession? session = api.ConnectionSession;
                if (session is null)
                    return false;

                int generation;
                bool changed;
                lock (_lock)
                {
                    generation = _connectionGeneration;
                    changed = blacklisted
                        ? _blacklistedUids.Add(uid)
                        : _blacklistedUids.Remove(uid);
                }

                if (!changed)
                    return false;

                try
                {
                    if (blacklisted)
                        await api.UserBlacklist(session, uid, CancellationToken.None).ConfigureAwait(false);
                    else
                        await api.UserUnblacklist(session, uid, CancellationToken.None).ConfigureAwait(false);

                    if (!IsCurrentOperation(api, session, generation))
                        return false;

                    PublishChanged();
                    return true;
                }
                catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
                {
                    RestoreLocalState(uid, generation, !blacklisted);
                    return false;
                }
                catch (Exception ex)
                {
                    RestoreLocalState(uid, generation, !blacklisted);
                    Logger.LogError(ex, "Failed to {Action} {Uid} server-side.", blacklisted ? "block" : "unblock", uid);
                    return false;
                }
            }
            finally
            {
                _mutationLock.Release();
            }
        }

        private void ClearLocal()
        {
            lock (_lock)
            {
                _connectionGeneration++;
                _blacklistedUids.Clear();
            }
            PublishChanged();
        }

        private void RefreshForConnection()
        {
            lock (_lock) _connectionGeneration++;
            _ = RefreshFromServerAsync();
        }

        private bool IsCurrentOperation(
            ApiController api,
            ApiConnectionSession session,
            int generation)
        {
            if (!ReferenceEquals(session, api.ConnectionSession))
                return false;

            lock (_lock)
                return generation == _connectionGeneration;
        }

        private void RestoreLocalState(string uid, int generation, bool blacklisted)
        {
            lock (_lock)
            {
                if (generation != _connectionGeneration)
                    return;

                if (blacklisted)
                    _blacklistedUids.Add(uid);
                else
                    _blacklistedUids.Remove(uid);
            }
        }

        private void PublishChanged()
        {
            Mediator.Publish(new BlacklistChangedMessage());
            Mediator.Publish(new RefreshUiMessage());
            Mediator.Publish(new VisibilityChange());
        }
    }
}
