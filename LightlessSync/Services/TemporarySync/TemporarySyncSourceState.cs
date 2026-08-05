using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;

namespace LightlessSync.Services.TemporarySync;

internal sealed class TemporarySyncSourceState
{
    private static readonly TimeSpan ObservationStabilityDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(2);

    private readonly TemporarySyncSource _source;
    private string[]? _candidateClaims;
    private string[] _sentClaims = [];
    private DateTimeOffset _candidateSince;
    private DateTimeOffset _lastSentAt;
    private DateTimeOffset _retryAfter;
    private DateTimeOffset _transitionDeadline;
    private long _revision;
    private long _epoch;
    private bool _active;
    private bool _clearPending;
    private bool _requestPending;
    private bool _transitionPending;

    public TemporarySyncSourceState(TemporarySyncSource source)
    {
        _source = source;
    }

    public bool HasPendingWork => _active || _clearPending || _transitionPending;

    public TemporarySyncOperation Plan(
        bool enabled,
        TemporarySyncObservation observation,
        TemporarySyncSourceCapabilitiesDto? capability,
        DateTimeOffset now)
    {
        if (!enabled || capability == null || capability.MaxObservedPeers <= 0 || capability.ClaimTtlSeconds <= 0)
        {
            return _active || _clearPending || _transitionPending
                ? CreateClearOperation()
                : TemporarySyncOperation.None;
        }

        if (now < _retryAfter)
        {
            return TemporarySyncOperation.None;
        }

        if (_clearPending)
        {
            return CreateClearOperation();
        }

        if (observation.Status != TemporarySyncObservationStatus.Ready)
        {
            _candidateClaims = null;
            _candidateSince = default;
            if (_transitionPending && now >= _transitionDeadline)
            {
                return CreateClearOperation();
            }

            return TemporarySyncOperation.None;
        }

        IReadOnlyList<string> claims = observation.ObservedHashedCids;
        if (claims.Count > capability.MaxObservedPeers)
        {
            return _active || _transitionPending
                ? CreateClearOperation()
                : TemporarySyncOperation.None;
        }

        if (_candidateClaims == null || !claims.SequenceEqual(_candidateClaims, StringComparer.Ordinal))
        {
            _candidateClaims = [.. claims];
            _candidateSince = now;
            return TemporarySyncOperation.None;
        }

        if (now - _candidateSince < ObservationStabilityDelay)
        {
            return TemporarySyncOperation.None;
        }

        if (claims.Count == 0)
        {
            return _active || _transitionPending
                ? CreateClearOperation()
                : TemporarySyncOperation.None;
        }

        TimeSpan refreshInterval = TimeSpan.FromSeconds(Math.Clamp(capability.ClaimTtlSeconds / 2d, 0.25d, 30d));
        bool changed = _transitionPending
            || !_active
            || !claims.SequenceEqual(_sentClaims, StringComparer.Ordinal);
        if (!changed && now - _lastSentAt < refreshInterval)
        {
            return TemporarySyncOperation.None;
        }

        _requestPending = true;
        return TemporarySyncOperation.Replace(_source, _epoch, ++_revision, claims);
    }

    public bool Commit(TemporarySyncOperation operation, DateTimeOffset now)
    {
        if (operation.Epoch != _epoch)
        {
            return false;
        }

        _retryAfter = default;
        _requestPending = false;
        _transitionPending = false;
        _transitionDeadline = default;
        if (operation.Kind == TemporarySyncOperationKind.Replace)
        {
            _active = true;
            _sentClaims = [.. operation.ObservedHashedCids];
            _lastSentAt = now;
            return true;
        }

        if (operation.Kind == TemporarySyncOperationKind.Clear)
        {
            _active = false;
            _clearPending = false;
            _sentClaims = [];
            _lastSentAt = default;
        }

        return true;
    }

    public void RecordFailure(TemporarySyncOperation operation, DateTimeOffset now)
    {
        if (operation.Epoch != _epoch)
        {
            return;
        }

        _requestPending = false;
        _retryAfter = now + FailureRetryDelay;
    }

    public void Reset()
    {
        _epoch++;
        _candidateClaims = null;
        _sentClaims = [];
        _candidateSince = default;
        _lastSentAt = default;
        _retryAfter = default;
        _transitionDeadline = default;
        _revision = 0;
        _active = false;
        _clearPending = false;
        _requestPending = false;
        _transitionPending = false;
    }

    public void BeginTransition(DateTimeOffset now, int claimTtlSeconds)
    {
        _epoch++;
        _candidateClaims = null;
        _candidateSince = default;
        _retryAfter = default;

        bool hadPendingRequest = _requestPending;
        _requestPending = false;
        if (_clearPending)
        {
            return;
        }

        if (!_active && !hadPendingRequest)
        {
            _transitionPending = false;
            _transitionDeadline = default;
            return;
        }

        DateTimeOffset deadline = GetClaimExpiry(now, claimTtlSeconds);
        if (!_transitionPending || deadline < _transitionDeadline)
        {
            _transitionDeadline = deadline;
        }

        _transitionPending = true;
    }

    private TemporarySyncOperation CreateClearOperation()
    {
        _requestPending = true;
        return TemporarySyncOperation.Clear(_source, _epoch);
    }

    private DateTimeOffset GetClaimExpiry(DateTimeOffset now, int claimTtlSeconds)
    {
        TimeSpan claimLifetime = TimeSpan.FromSeconds(Math.Max(0, claimTtlSeconds));
        if (_active && _lastSentAt != default)
        {
            DateTimeOffset expiry = _lastSentAt + claimLifetime;
            return expiry > now ? expiry : now;
        }

        return now + claimLifetime;
    }
}

internal enum TemporarySyncOperationKind : byte
{
    None,
    Replace,
    Clear,
}

internal readonly record struct TemporarySyncOperation(
    TemporarySyncOperationKind Kind,
    TemporarySyncSource Source,
    long Epoch,
    long Revision,
    IReadOnlyList<string> ObservedHashedCids)
{
    public static TemporarySyncOperation None { get; } =
        new(TemporarySyncOperationKind.None, TemporarySyncSource.None, 0, 0, Array.Empty<string>());

    public static TemporarySyncOperation Replace(
        TemporarySyncSource source,
        long epoch,
        long revision,
        IReadOnlyList<string> observedHashedCids)
        => new(TemporarySyncOperationKind.Replace, source, epoch, revision, [.. observedHashedCids]);

    public static TemporarySyncOperation Clear(TemporarySyncSource source, long epoch)
        => new(TemporarySyncOperationKind.Clear, source, epoch, 0, Array.Empty<string>());
}
