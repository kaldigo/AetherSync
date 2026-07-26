using System.Collections.Concurrent;
using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.RuntimeCompatibility;

/// <summary> reports one local condition that requires synced appearance handling to be suspended </summary>
internal interface IRuntimeCompatibilitySource
{
    /// <summary> raised when the source state changes </summary>
    event Action<IRuntimeCompatibilitySource>? Changed;

    /// <summary> identifies the source </summary>
    string Id { get; }

    /// <summary> reason sync is suspended, or null when the source is clear </summary>
    string? BlockReason { get; }
}

public sealed class RuntimeCompatibilityService
{
    internal static TimeSpan WarningNotificationDuration { get; } = TimeSpan.FromMinutes(2);

    private sealed record State(string[] BlockReasons)
    {
        public static State Empty { get; } = new([]);

        public bool IsSuspended => BlockReasons.Length != 0;
        public string Reason => string.Join("; ", BlockReasons);
    }

    private readonly ILogger<RuntimeCompatibilityService> _logger;
    private readonly LightlessMediator                     _mediator;
    private readonly Lock                                  _stateLock = new();
    private readonly SortedDictionary<string, string>      _sourceReasons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte>    _pairSuspensions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte>    _pairCleanupBlocks = new(StringComparer.Ordinal);

    private State _state = State.Empty;

    internal RuntimeCompatibilityService(
        ILogger<RuntimeCompatibilityService> logger,
        LightlessMediator mediator)
    {
        _logger   = logger;
        _mediator = mediator;
    }

    public bool IsSyncSuspended => Volatile.Read(ref _state).IsSuspended;
    public string SuspensionReason => Volatile.Read(ref _state).Reason;

    internal bool CanSync(string uid)
        => !IsSyncSuspended && !IsPairUnavailable(uid);

    internal bool IsPairSuspended(string uid)
        => !string.IsNullOrWhiteSpace(uid) && _pairSuspensions.ContainsKey(uid);

    internal bool TrySuspendPair(string uid)
        => !string.IsNullOrWhiteSpace(uid) && _pairSuspensions.TryAdd(uid, 0);

    internal void BeginPairCleanup(string uid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        _pairCleanupBlocks.TryAdd(uid, 0);
    }

    internal void EndPairCleanup(string uid)
        => _pairCleanupBlocks.TryRemove(uid, out _);

    internal bool FilterRecipients(List<UserData> recipients)
    {
        if (IsSyncSuspended)
        {
            recipients.Clear();
            return false;
        }

        recipients.RemoveAll(user => IsPairUnavailable(user.UID));
        return recipients.Count > 0;
    }

    internal void UpdateSource(string sourceId, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        State previous;
        State next;
        lock (_stateLock)
        {
            if (!UpdateSourceReason(sourceId, reason))
            {
                return;
            }

            previous = Volatile.Read(ref _state);
            next = new State(_sourceReasons.Values.ToArray());
            Volatile.Write(ref _state, next);
        }

        if (previous.IsSuspended != next.IsSuspended)
        {
            _mediator.Publish(new RuntimeCompatibilityChangedMessage(next.IsSuspended));
            PublishTransition(sourceId, next);
        }
        else
        {
            _logger.LogInformation("Runtime compatibility reasons changed from {source}: {reason}", sourceId, next.Reason);
        }
    }

    private bool IsPairUnavailable(string uid)
        => !string.IsNullOrWhiteSpace(uid)
            && (_pairSuspensions.ContainsKey(uid) || _pairCleanupBlocks.ContainsKey(uid));

    private bool UpdateSourceReason(string sourceId, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return _sourceReasons.Remove(sourceId);
        }

        if (_sourceReasons.TryGetValue(sourceId, out var current)
            && string.Equals(current, reason, StringComparison.Ordinal))
        {
            return false;
        }

        _sourceReasons[sourceId] = reason;
        return true;
    }

    private void PublishTransition(string source, State state)
    {
        if (state.IsSuspended)
        {
            _logger.LogWarning("Runtime compatibility suspension active from {source}: {reason}", source, state.Reason);
            _mediator.Publish(new NotificationMessage(
                "Syncing paused",
                $"Synced appearances are paused: {state.Reason}.",
                NotificationType.Warning,
                WarningNotificationDuration));
            return;
        }

        _logger.LogInformation("Runtime compatibility suspension cleared from {source}", source);
        _mediator.Publish(new NotificationMessage(
            "Syncing resumed",
            "Compatibility blocking checks cleared.",
            NotificationType.Info,
            TimeSpan.FromSeconds(6)));
    }
}
