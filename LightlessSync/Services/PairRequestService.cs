using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class PairRequestService : DisposableMediatorSubscriberBase
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PairUiService _pairUiService;
    private readonly BlacklistService _blacklistService;
    private readonly Lazy<WebAPI.ApiController> _apiController;
    private readonly Lock _syncRoot = new();
    private readonly List<PairRequestEntry> _requests = [];
    private readonly Dictionary<string, string> _displayNameCache = new(StringComparer.Ordinal);

    private static readonly TimeSpan _expiration = TimeSpan.FromMinutes(5);

    public PairRequestService(
        ILogger<PairRequestService> logger,
        LightlessMediator mediator,
        DalamudUtilService dalamudUtil,
        PairUiService pairUiService,
        BlacklistService blacklistService,
        Lazy<WebAPI.ApiController> apiController)
        : base(logger, mediator)
    {
        _dalamudUtil = dalamudUtil;
        _pairUiService = pairUiService;
        _blacklistService = blacklistService;
        _apiController = apiController;

        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearRequests());
        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ => ClearRequests());

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ =>
        {
            bool removed;
            lock (_syncRoot)
            {
                removed = CleanupExpiredUnsafe();
            }

            if (removed)
            {
                Mediator.Publish(new PairRequestsUpdatedMessage());
            }
        });
    }

    public PairRequestDisplay? RegisterIncomingRequest(string hashedCid, string messageTemplate)
    {
        ApiConnectionSession? session = _apiController.Value.ConnectionSession;
        if (string.IsNullOrWhiteSpace(hashedCid) || session is null || session.Lifetime.IsCancellationRequested)
            return null;

        messageTemplate ??= string.Empty;

        PairRequestEntry entry = new(hashedCid, messageTemplate, DateTime.UtcNow, session);
        lock (_syncRoot)
        {
            if (!ReferenceEquals(session, _apiController.Value.ConnectionSession) || session.Lifetime.IsCancellationRequested)
                return null;

            CleanupExpiredUnsafe();
            var index = _requests.FindIndex(r => string.Equals(r.HashedCid, hashedCid, StringComparison.Ordinal));

            if (index >= 0)
            {
                _requests[index] = entry;
            }
            else
            {
                _requests.Add(entry);
            }
        }

        var display = _dalamudUtil.IsOnFrameworkThread
            ? ToDisplay(entry)
            : ToDisplayOffThread(entry);

        Mediator.Publish(new PairRequestsUpdatedMessage());
        return display;
    }

    public IReadOnlyList<PairRequestDisplay> GetActiveRequests()
    {
        List<PairRequestEntry> entries;
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            entries = [.. _requests.OrderByDescending(r => r.ReceivedAt)];
        }

        return _dalamudUtil.IsOnFrameworkThread
            ? [.. entries.Select(ToDisplay)]
            : [.. entries.Select(ToDisplayOffThread)];
    }

    public int GetActiveRequestCount()
    {
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            return _requests.Count;
        }
    }

    public bool RemoveRequest(string hashedCid)
    {
        bool removed;
        lock (_syncRoot)
        {
            removed = _requests.RemoveAll(r => string.Equals(r.HashedCid, hashedCid, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                _displayNameCache.Remove(hashedCid);
            }
        }

        if (removed)
        {
            Mediator.Publish(new PairRequestsUpdatedMessage());
        }

        return removed;
    }

    public bool HasPendingRequests()
    {
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            return _requests.Count > 0;
        }
    }

    public bool RemoveRequest(PairRequestDisplay request)
    {
        lock (_syncRoot)
        {
            if (_requests.RemoveAll(entry => entry.Id == request.Id) == 0)
                return false;

            _displayNameCache.Remove(request.HashedCid);
        }

        Mediator.Publish(new PairRequestsUpdatedMessage());
        return true;
    }

    private PairRequestDisplay ToDisplay(PairRequestEntry entry)
    {
        var displayName = ResolveDisplayName(entry.HashedCid);
        var message = FormatMessage(entry.MessageTemplate, displayName);
        return new PairRequestDisplay(entry.HashedCid, displayName, message, entry.ReceivedAt) { Id = entry.Id };
    }

    private PairRequestDisplay ToDisplayOffThread(PairRequestEntry entry)
    {
        // Gets displayed name off the framework thread
        var displayName = ResolveDisplayNameOffThread(entry.HashedCid);
        var message = FormatMessage(entry.MessageTemplate, displayName);

        return new PairRequestDisplay(entry.HashedCid, displayName, message, entry.ReceivedAt) { Id = entry.Id };
    }

    private string ResolveDisplayNameOffThread(string hashedCid)
    {
        if (string.IsNullOrWhiteSpace(hashedCid))
        {
            return string.Empty;
        }

        // Use cached name if available
        if (TryGetCachedDisplayName(hashedCid, out var cached))
        {
            return cached;
        }

        // Check visible actor table, like ResolveDisplayNameInternal does.
        var (actorName, _) = _dalamudUtil.FindPlayerByNameHash(hashedCid);
        var immediateName = string.IsNullOrWhiteSpace(actorName) ? string.Empty : actorName;

        if (string.IsNullOrEmpty(immediateName))
        {
            string pairName = ResolvePairDisplayName(hashedCid);
            if (!string.IsNullOrEmpty(pairName))
            {
                CacheDisplayName(hashedCid, pairName);
                return pairName;
            }
        }

        // Queue up a framework thread to populate the cache if possible
        _ = _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var resolved = ResolveDisplayNameInternal(hashedCid);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                CacheDisplayName(hashedCid, resolved);
            }
        });

        return immediateName;
    }

    private string ResolveDisplayName(string hashedCid)
    {
        if (string.IsNullOrWhiteSpace(hashedCid))
        {
            return string.Empty;
        }

        if (TryGetCachedDisplayName(hashedCid, out var cached))
        {
            return cached;
        }

        var resolved = ResolveDisplayNameInternal(hashedCid);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            CacheDisplayName(hashedCid, resolved);
            return resolved;
        }

        return string.Empty;
    }

    private string ResolveDisplayNameInternal(string hashedCid)
    {
        var (name, address) = _dalamudUtil.FindPlayerByNameHash(hashedCid);
        if (!string.IsNullOrWhiteSpace(name))
        {
            var worldName = _dalamudUtil.GetWorldNameFromPlayerAddress(address);
            return !string.IsNullOrWhiteSpace(worldName)
                ? $"{name} @ {worldName}"
                : name;
        }

        return ResolvePairDisplayName(hashedCid);
    }

    private string ResolvePairDisplayName(string hashedCid)
    {
        var snapshot = _pairUiService.GetSnapshot();
        var pair = snapshot.PairsByUid.Values.FirstOrDefault(p => !string.IsNullOrEmpty(p.GetPlayerNameHash()) && string.Equals(p.Ident, hashedCid, StringComparison.Ordinal));

        if (pair != null)
        {
            if (!string.IsNullOrWhiteSpace(pair.PlayerName))
            {
                return pair.PlayerName;
            }

            if (!string.IsNullOrWhiteSpace(pair.UserData.AliasOrUID))
            {
                return pair.UserData.AliasOrUID;
            }
        }

        return string.Empty;
    }

    private static string FormatMessage(string template, string displayName)
    {
        var safeName = string.IsNullOrWhiteSpace(displayName) ? "Someone" : displayName;
        template ??= string.Empty;
        const string placeholder = "{DisplayName}";

        if (!string.IsNullOrEmpty(template) && template.Contains(placeholder, StringComparison.Ordinal))
        {
            return template.Replace(placeholder, safeName, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(template))
        {
            return $"{safeName}: {template}";
        }

        return $"{safeName} sent you a pair request.";
    }

    private bool CleanupExpiredUnsafe()
    {
        if (_requests.Count == 0)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var removedAny = false;
        for (var i = _requests.Count - 1; i >= 0; i--)
        {
            var entry = _requests[i];
            if (now - entry.ReceivedAt <= _expiration)
            {
                continue;
            }

            _displayNameCache.Remove(entry.HashedCid);
            _requests.RemoveAt(i);
            removedAny = true;
        }

        return removedAny;
    }

    public bool IsHandlingRequest(PairRequestDisplay request)
    {
        lock (_syncRoot)
            return _requests.Any(entry => entry.Id == request.Id && entry.Handling);
    }

    private PairRequestEntry? BeginRequestAction(PairRequestDisplay request)
    {
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            PairRequestEntry? entry = _requests.FirstOrDefault(candidate => candidate.Id == request.Id);
            if (entry is null || entry.Handling || entry.Session.Lifetime.IsCancellationRequested
                || !ReferenceEquals(entry.Session, _apiController.Value.ConnectionSession))
                return null;

            entry.Handling = true;
            return entry;
        }
    }

    public async Task AcceptPairRequestAsync(PairRequestDisplay request)
    {
        PairRequestEntry? entry = BeginRequestAction(request);
        if (entry is null)
            return;

        try
        {
            await _apiController.Value.TryPairWithContentId(entry.Session, entry.HashedCid, CancellationToken.None)
                .ConfigureAwait(false);
            lock (_syncRoot)
            {
                if (entry.Session.Lifetime.IsCancellationRequested
                    || !ReferenceEquals(entry.Session, _apiController.Value.ConnectionSession)
                    || !_requests.Remove(entry))
                    return;

                _displayNameCache.Remove(entry.HashedCid);
            }

            Mediator.Publish(new PairRequestsUpdatedMessage());
            string displayText = string.IsNullOrEmpty(request.DisplayName) ? entry.HashedCid : request.DisplayName;
            Mediator.Publish(new NotificationMessage(
                "Pair request accepted",
                $"Sent a pair request back to {displayText}.",
                NotificationType.Info,
                TimeSpan.FromSeconds(3)));
        }
        catch (OperationCanceledException) when (entry.Session.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to accept pair request for {HashedCid}", entry.HashedCid);
            Mediator.Publish(new NotificationMessage(
                "Failed to Accept Pair Request",
                ex.Message,
                NotificationType.Error,
                TimeSpan.FromSeconds(5)));
        }
        finally
        {
            lock (_syncRoot)
                entry.Handling = false;
        }
    }

    public async Task BlacklistPairRequestAsync(PairRequestDisplay request)
    {
        PairRequestEntry? entry = BeginRequestAction(request);
        if (entry is null)
            return;

        try
        {
            if (await _blacklistService.TryBlockCIDAsync(entry.Session, entry.HashedCid).ConfigureAwait(false))
            {
                RemoveRequest(request);
            }
            else if (!entry.Session.Lifetime.IsCancellationRequested
                && ReferenceEquals(entry.Session, _apiController.Value.ConnectionSession))
            {
                Mediator.Publish(new NotificationMessage("Could not blacklist user",
                    "The request was not declined. Check your connection and try again.", NotificationType.Error,
                    TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            lock (_syncRoot)
                entry.Handling = false;
        }
    }

    public void DeclinePairRequest(PairRequestDisplay request)
    {
        if (!RemoveRequest(request))
            return;

        string displayName = string.IsNullOrEmpty(request.DisplayName) ? request.HashedCid : request.DisplayName;
        Mediator.Publish(new NotificationMessage("Pair request declined",
            "Declined " + displayName + "'s pending pair request.",
            NotificationType.Info,
            TimeSpan.FromSeconds(3)));
        Logger.LogDebug("Declined pair request from {HashedCid}", request.HashedCid);
    }

    private void ClearRequests()
    {
        lock (_syncRoot)
        {
            _requests.Clear();
            _displayNameCache.Clear();
        }
        Mediator.Publish(new PairRequestsUpdatedMessage());
    }

    private sealed record PairRequestEntry(string HashedCid, string MessageTemplate, DateTime ReceivedAt, ApiConnectionSession Session)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool Handling { get; set; }
    }

    public readonly record struct PairRequestDisplay(string HashedCid, string DisplayName, string Message, DateTime ReceivedAt)
    {
        internal Guid Id { get; init; }
    }

    private bool TryGetCachedDisplayName(string hashedCid, out string displayName)
    {
        lock (_syncRoot)
        {
            if (!string.IsNullOrWhiteSpace(hashedCid) && _displayNameCache.TryGetValue(hashedCid, out var cached))
            {
                displayName = cached;
                return true;
            }
        }

        displayName = string.Empty;
        return false;
    }

    private void CacheDisplayName(string hashedCid, string displayName)
    {
        if (string.IsNullOrWhiteSpace(hashedCid) || string.IsNullOrWhiteSpace(displayName) || string.Equals(hashedCid, displayName, StringComparison.Ordinal))
        {
            return;
        }

        lock (_syncRoot)
        {
            _displayNameCache[hashedCid] = displayName;
        }
    }
}
