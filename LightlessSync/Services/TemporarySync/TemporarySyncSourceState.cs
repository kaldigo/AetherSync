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
    private long _revision;
    private bool _active;

    public TemporarySyncSourceState(TemporarySyncSource source)
    {
        _source = source;
    }

    public bool HasActiveClaim => _active;

    public TemporarySyncOperation Plan(
        bool enabled,
        TemporarySyncObservation observation,
        TemporarySyncSourceCapabilitiesDto? capability,
        DateTimeOffset now)
    {
        if (!enabled || capability == null || capability.MaxObservedPeers <= 0 || capability.ClaimTtlSeconds <= 0)
        {
            return _active ? TemporarySyncOperation.Clear(_source) : TemporarySyncOperation.None;
        }

        if (now < _retryAfter)
        {
            return TemporarySyncOperation.None;
        }

        if (observation.Status != TemporarySyncObservationStatus.Ready)
        {
            _candidateClaims = null;
            _candidateSince = default;
            return TemporarySyncOperation.None;
        }

        IReadOnlyList<string> claims = observation.ObservedHashedCids;
        if (claims.Count > capability.MaxObservedPeers)
        {
            return _active ? TemporarySyncOperation.Clear(_source) : TemporarySyncOperation.None;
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
            return _active ? TemporarySyncOperation.Clear(_source) : TemporarySyncOperation.None;
        }

        TimeSpan refreshInterval = TimeSpan.FromSeconds(Math.Clamp(capability.ClaimTtlSeconds / 2d, 0.25d, 30d));
        bool changed = !_active || !claims.SequenceEqual(_sentClaims, StringComparer.Ordinal);
        if (!changed && now - _lastSentAt < refreshInterval)
        {
            return TemporarySyncOperation.None;
        }

        return TemporarySyncOperation.Replace(_source, ++_revision, claims);
    }

    public void Commit(TemporarySyncOperation operation, DateTimeOffset now)
    {
        _retryAfter = default;
        if (operation.Kind == TemporarySyncOperationKind.Replace)
        {
            _active = true;
            _sentClaims = [.. operation.ObservedHashedCids];
            _lastSentAt = now;
            return;
        }

        if (operation.Kind == TemporarySyncOperationKind.Clear)
        {
            _active = false;
            _sentClaims = [];
            _lastSentAt = default;
        }
    }

    public void RecordFailure(DateTimeOffset now)
        => _retryAfter = now + FailureRetryDelay;

    public void Reset()
    {
        _candidateClaims = null;
        _sentClaims = [];
        _candidateSince = default;
        _lastSentAt = default;
        _retryAfter = default;
        _revision = 0;
        _active = false;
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
    long Revision,
    IReadOnlyList<string> ObservedHashedCids)
{
    public static TemporarySyncOperation None { get; } =
        new(TemporarySyncOperationKind.None, TemporarySyncSource.None, 0, Array.Empty<string>());

    public static TemporarySyncOperation Replace(
        TemporarySyncSource source,
        long revision,
        IReadOnlyList<string> observedHashedCids)
        => new(TemporarySyncOperationKind.Replace, source, revision, [.. observedHashedCids]);

    public static TemporarySyncOperation Clear(TemporarySyncSource source)
        => new(TemporarySyncOperationKind.Clear, source, 0, Array.Empty<string>());
}
