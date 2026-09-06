using LightlessSync.API.Dto.Intoner;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal enum IntonerLayoutActivationPhase : byte
    {
        Unknown,
        MissingDependency,
        Absent,
        Staging,
        Applied,
        Degraded,
        Error,
    }

    internal enum IntonerLayoutRuntimeState : byte
    {
        Unknown,
        NotInstalled,
        ActiveHere,
        PresentButInactive,
        NotForCurrentLocation,
        DegradedHere,
    }

    internal sealed record IntonerLayoutActivationSnapshot(
        IntonerLayoutActivationKeyDto ActivationKey,
        IntonerLayoutSummaryDto? Summary,
        bool ReceiveIntent,
        IntonerLayoutDesiredKind Desired,
        IntonerLayoutActivationPhase Phase,
        IntonerLayoutRuntimeState Runtime,
        bool? AffectsCurrentLocation,
        IntonerLayoutRefDto? AppliedLayout,
        string Message);

    internal sealed record IntonerLayoutCoordinatorSnapshot(
        IntonerApi.IntonerApiAvailability Availability,
        string? SourceNamespace,
        ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutActivationSnapshot> Activations)
    {
        internal static IntonerLayoutCoordinatorSnapshot Initial { get; } = new(
            new IntonerApi.IntonerApiAvailability(IntonerApi.IntonerApiConnectionStatus.Unavailable), null,
            ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutActivationSnapshot>.Empty);
    }

    // Builds and publishes UI status without changing installation state.
    internal sealed partial class IntonerLayoutCoordinator
    {
        private string AvailabilityMessage()
        {
            return _availability.Status switch
            {
                IntonerApi.IntonerApiConnectionStatus.Unavailable => "Intoner is not installed or is not running.",
                IntonerApi.IntonerApiConnectionStatus.Incompatible =>
                    "The installed Intoner API is incompatible with Lightless.",
                IntonerApi.IntonerApiConnectionStatus.Faulted => string.IsNullOrWhiteSpace(_availability.Message)
                    ? "Intoner IPC is unavailable."
                    : _availability.Message,
                _ when _availability.Info is not null &&
                       !_availability.Info.Supports(IntonerApi.ObjectApiCapabilities.TemporarySources) =>
                    "This Intoner version does not support temporary sources.",
                _ => "Intoner is not ready.",
            };
        }

        private void PublishSnapshot()
        {
            try
            {
                var next = CreateSnapshot();
                if (SnapshotsEqual(next, _snapshot))
                {
                    return;
                }

                Volatile.Write(ref _snapshot, next);
                _mediator.Publish(new IntonerLayoutStateChangedMessage());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not publish the Intoner layout coordinator snapshot");
            }
        }

        private IntonerLayoutCoordinatorSnapshot CreateSnapshot()
        {
            var currentScope = _currentSourceNamespace;
            var installationsByRequester = new Dictionary<IntonerLayoutActivationKeyDto, InstallationState>();
            foreach (var state in _states.Values)
            {
                if (string.Equals(state.Identity.SourceNamespace, currentScope, StringComparison.Ordinal) &&
                    state.RequestedBy is { } requester)
                {
                    installationsByRequester.TryAdd(requester, state);
                }
            }

            var activations = _activations.ToImmutableDictionary(static item => item.Key,
                item => CreateActivationSnapshot(currentScope, item.Value, installationsByRequester));
            return new IntonerLayoutCoordinatorSnapshot(_availability, currentScope, activations);
        }

        private (IntonerLayoutActivationPhase Phase, string Message) DescribeInstallation(InstallationState state)
        {
            if (state.Desired.Kind == IntonerLayoutDesiredKind.Unknown)
            {
                return (IntonerLayoutActivationPhase.Unknown, state.Installed?.VerificationProblem ?? string.Empty);
            }

            if (!CanMutate)
            {
                return (IntonerLayoutActivationPhase.MissingDependency, AvailabilityMessage());
            }

            if (state.Failure is { } failure)
            {
                return (IntonerLayoutActivationPhase.Error, failure.Message);
            }

            if (!_hostObservationCurrent)
            {
                return (IntonerLayoutActivationPhase.MissingDependency,
                    _observationProblem ?? "Waiting to observe Intoner-owned sources.");
            }

            if (state.Desired.Kind == IntonerLayoutDesiredKind.WantNone && state.Installed is null)
            {
                return (IntonerLayoutActivationPhase.Absent, string.Empty);
            }

            if (state.Desired.Kind == IntonerLayoutDesiredKind.Want &&
                LayoutInstallKeysEqual(state.Installed?.AppliedLayout, state.Desired.LayoutRef))
            {
                var degraded = state.RuntimeApplyProblem is not null ||
                               state.Runtime == IntonerLayoutRuntimeState.DegradedHere;
                return (degraded ? IntonerLayoutActivationPhase.Degraded : IntonerLayoutActivationPhase.Applied,
                    state.RuntimeApplyProblem ?? string.Empty);
            }

            if (state.IsPreparing)
            {
                return (IntonerLayoutActivationPhase.Staging, string.Empty);
            }

            return (IntonerLayoutActivationPhase.Unknown, string.Empty);
        }

        private IntonerLayoutActivationSnapshot CreateActivationSnapshot(string? currentScope, ActivationState activation,
            IReadOnlyDictionary<IntonerLayoutActivationKeyDto, InstallationState> installationsByRequester)
        {
            var entry = activation.Entry;
            var (state, previous) = FindActivationInstallations(currentScope, activation, installationsByRequester);
            var phase = IntonerLayoutActivationPhase.Unknown;
            var message = string.Empty;
            if (entry.Desired.Kind == IntonerLayoutDesiredKind.WantNone &&
                state?.Desired.Kind != IntonerLayoutDesiredKind.WantNone)
            {
                phase = IntonerLayoutActivationPhase.Absent;
            }
            else if (state is not null)
            {
                (phase, message) = DescribeInstallation(state);
            }

            var visibleState = state?.Installed is not null ? state : previous;
            var applied = entry.Desired.Kind switch
            {
                IntonerLayoutDesiredKind.Want when state?.Installed?.AppliedLayout is not null => entry.Desired.LayoutRef,
                IntonerLayoutDesiredKind.Want => previous?.Installed?.AppliedLayout,
                IntonerLayoutDesiredKind.Unknown => state?.Installed?.AppliedLayout,
                _ => null,
            };
            var runtime = entry.Desired.Kind == IntonerLayoutDesiredKind.WantNone
                ? IntonerLayoutRuntimeState.NotInstalled
                : IntonerLayoutRuntimeState.Unknown;
            return new IntonerLayoutActivationSnapshot(entry.ActivationKey, entry.Summary, entry.ReceiveIntent,
                entry.Desired.Kind, phase, visibleState?.Runtime ?? runtime, visibleState?.AffectsCurrentLocation, applied,
                message);
        }

        private (InstallationState? Target, InstallationState? Previous) FindActivationInstallations(string? currentScope,
            ActivationState activation,
            IReadOnlyDictionary<IntonerLayoutActivationKeyDto, InstallationState> installationsByRequester)
        {
            if (currentScope is null)
            {
                return (null, null);
            }

            var entry = activation.Entry;
            var key = activation.RetainedKey;
            if (entry.Desired.LayoutRef is { } desiredRef)
            {
                key = IntonerLayoutInstallKey.From(desiredRef);
            }
            else if (key is null && entry.Summary is { } summary)
            {
                key = IntonerLayoutInstallKey.From(summary.LayoutRef);
            }

            InstallationState? target = null;
            InstallationState? previous = null;
            if (key is { } installKey)
            {
                _states.TryGetValue(new InstallationIdentity(currentScope, installKey), out target);
            }

            if (activation.RetainedKey is { } previousKey && previousKey != key)
            {
                _states.TryGetValue(new InstallationIdentity(currentScope, previousKey), out previous);
            }

            target ??= installationsByRequester.GetValueOrDefault(entry.ActivationKey);
            return (target, previous);
        }

        private static IntonerLayoutRuntimeState DeriveRuntime(IReadOnlyCollection<IntonerApi.RuntimeObjectState> runtime)
        {
            if (runtime.Count == 0)
            {
                return IntonerLayoutRuntimeState.Unknown;
            }

            if (runtime.Any(static item => item.State == IntonerApi.RuntimeObjectStateKind.LoadFailed))
            {
                return IntonerLayoutRuntimeState.DegradedHere;
            }

            if (runtime.Any(static item => item.State == IntonerApi.RuntimeObjectStateKind.Active))
            {
                return IntonerLayoutRuntimeState.ActiveHere;
            }

            if (runtime.Any(static item => item.State == IntonerApi.RuntimeObjectStateKind.Inactive))
            {
                return IntonerLayoutRuntimeState.PresentButInactive;
            }

            if (runtime.All(static item => item.State == IntonerApi.RuntimeObjectStateKind.LocationMismatch))
            {
                return IntonerLayoutRuntimeState.NotForCurrentLocation;
            }

            return IntonerLayoutRuntimeState.Unknown;
        }

        private static bool SnapshotsEqual(IntonerLayoutCoordinatorSnapshot left, IntonerLayoutCoordinatorSnapshot right)
        {
            if (!Equals(left.Availability, right.Availability) ||
                !string.Equals(left.SourceNamespace, right.SourceNamespace, StringComparison.Ordinal) ||
                left.Activations.Count != right.Activations.Count)
            {
                return false;
            }

            foreach (var (key, value) in left.Activations)
            {
                if (!right.Activations.TryGetValue(key, out var other) || !Equals(value, other))
                {
                    return false;
                }
            }

            return true;
        }
    }
}