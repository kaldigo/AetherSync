using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.User;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TemporarySync;

/// <summary>
/// Maintains desired claims, retry logic, TTL refresh logic for a single source.
/// The goal is to make a 2nd source a very thin implementation of ITemporarySyncSource,
/// and leave all the other complicated logic in TemporarySync classes.
/// </summary>
internal sealed class TemporarySyncSourceReconciler(
    TemporarySyncSource source,
    ILogger logger,
    TimeProvider timeProvider)
{
    private static readonly TimeSpan ObservationStabilityDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(2);

    private TemporarySyncObservation _observation = TemporarySyncObservation.Disabled;
    private TemporarySyncSourceCapabilitiesDto? _capability;
    private string[]? _candidateClaims;
    private string[] _sentClaims = [];
    private DateTimeOffset _candidateSince;
    private DateTimeOffset _lastSentAt;
    private DateTimeOffset? _retryAt;
    private DateTimeOffset? _rateLimitUntil;
    private long _revision;
    private bool _currentKnown;

    public TemporarySyncSource Source { get; } = source;

    public void SetObservation(TemporarySyncObservation observation)
    {
        _observation = observation;
        UpdateCandidate();
    }

    public void ResetForSession(TemporarySyncSourceCapabilitiesDto? capability)
    {
        _capability = capability;
        _candidateClaims = null;
        _sentClaims = [];
        _candidateSince = default;
        _lastSentAt = default;
        _retryAt = null;
        _rateLimitUntil = null;
        _revision = 0;
        _currentKnown = true;
        UpdateCandidate();
    }

    /// <summary>
    /// Gets a claim that's due to be sent to the server (for any reason),
    /// OR returns a time at which the coordinator should come back and
    /// ask again.
    ///
    /// Both can also be null, if there's no pending claim nor any reason
    /// to check back in later.
    /// </summary>
    public DateTimeOffset? GetDueClaimOrNextWakeup(
        DateTimeOffset now,
        out TemporarySyncClaimDto? dueClaim)
    {
        dueClaim = null;
        if (_capability is null
            || _observation.Status == TemporarySyncObservationStatus.Unavailable
            || _candidateClaims is null)
            return null;

        if (_rateLimitUntil is { } rateLimitUntil && rateLimitUntil > now)
            return rateLimitUntil;

        if (_retryAt is { } retryAt && retryAt > now)
            return retryAt;

        var stableAt = _candidateSince + ObservationStabilityDelay;
        if (!_currentKnown || !_candidateClaims.SequenceEqual(_sentClaims, StringComparer.Ordinal))
        {
            if (stableAt > now)
                return stableAt;

            dueClaim = CreateClaim();
            return null;
        }

        if (_candidateClaims.Length == 0)
            return null;

        var refreshAt = _lastSentAt + RefreshInterval(_capability);
        if (refreshAt > now)
            return refreshAt;

        dueClaim = CreateClaim();
        return null;
    }

    private TemporarySyncClaimDto CreateClaim()
    {
        if (_candidateClaims is null)
            throw new InvalidOperationException($"Temporary-sync source {Source} has no claims to reconcile");

        return new TemporarySyncClaimDto(Source, ++_revision, [.. _candidateClaims]);
    }

    public void RecordSuccess(TemporarySyncClaimDto claim, DateTimeOffset now)
    {
        _sentClaims = [.. claim.ObservedHashedCids];
        _lastSentAt = now;
        _retryAt = null;
        _rateLimitUntil = null;
        _currentKnown = true;
    }

    public void RecordFailure(DateTimeOffset now)
    {
        _currentKnown = false;
        _retryAt = now + FailureRetryDelay;
    }

    public void RecordRateLimit(DateTimeOffset retryAt)
    {
        _rateLimitUntil = retryAt;
    }

    public void MarkUnsupportedForSession()
    {
        _capability = null;
        _candidateClaims = null;
        _retryAt = null;
        _rateLimitUntil = null;
        _currentKnown = true;
    }

    private void UpdateCandidate()
    {
        if (_capability is null)
        {
            _candidateClaims = null;
            return;
        }

        if (_observation.Status == TemporarySyncObservationStatus.Unavailable)
        {
            // Pause if unknown -- we don't know what's going on.
            return;
        }

        string[] desired;
        var stableImmediately = _observation.Status == TemporarySyncObservationStatus.Disabled;
        if (_observation.Status == TemporarySyncObservationStatus.Disabled)
        {
            desired = [];
        }
        else if (_observation.ObservedHashedCids.Count > _capability.MaxObservedPeers)
        {
            logger.LogWarning(
                "Temporary-sync source {Source} observed {Count} peers, exceeding the server limit of {Limit}",
                Source,
                _observation.ObservedHashedCids.Count,
                _capability.MaxObservedPeers);
            desired = [];
            stableImmediately = true;
        }
        else
        {
            desired = [.. _observation.ObservedHashedCids];
        }

        if (_candidateClaims is not null
            && desired.SequenceEqual(_candidateClaims, StringComparer.Ordinal))
        {
            return;
        }

        _candidateClaims = desired;
        _candidateSince = stableImmediately
            ? DateTimeOffset.MinValue
            : timeProvider.GetUtcNow();
        _retryAt = null;
    }

    private static TimeSpan RefreshInterval(TemporarySyncSourceCapabilitiesDto capability)
        => TimeSpan.FromSeconds(capability.ClaimTtlSeconds / 2d);
}
