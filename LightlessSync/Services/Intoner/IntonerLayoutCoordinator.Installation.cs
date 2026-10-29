using LightlessSync.API.Dto.Intoner;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed partial class IntonerLayoutCoordinator
    {
        private sealed class InstallationState : IDisposable
        {
            private CancellationTokenSource? _preparation;

            internal required InstallationIdentity Identity { get; init; }
            internal string SourceId => CreateSourceId(Identity);
            private Guid SessionId { get; set; } = Guid.NewGuid();
            private long NextRevision { get; set; } = 1;

            internal IntonerLayoutDesiredState Desired { get; private set; } = IntonerLayoutDesiredState.Unknown;
            internal IntonerLayoutSummaryDto? Summary { get; private set; }
            internal IntonerLayoutActivationKeyDto? RequestedBy { get; private set; }
            internal ObservedIntonerLayout? Installed { get; private set; }
            internal PreparedIntonerLayout? Prepared { get; private set; }
            internal InstallationFailure? Failure { get; private set; }
            internal string? RuntimeApplyProblem { get; private set; }
            internal IntonerLayoutRuntimeState Runtime { get; private set; } = IntonerLayoutRuntimeState.Unknown;
            internal bool? AffectsCurrentLocation { get; private set; }

            internal bool IsPreparing => _preparation is not null;

            internal bool CanForget =>
                Desired.Kind == IntonerLayoutDesiredKind.WantNone &&
                Failure is null &&
                Installed is null &&
                Prepared is null &&
                !IsPreparing;

            internal bool SetDesired(IntonerLayoutDesiredState desired, IntonerLayoutSummaryDto? summary,
                IntonerLayoutActivationKeyDto? requestedBy)
            {
                Summary = summary;
                RequestedBy = requestedBy;
                // Identity fixes the content; only the desired kind can change here.
                if (Desired.Kind == desired.Kind)
                {
                    return false;
                }

                Desired = desired;
                Failure = null;
                DiscardPreparation();

                return true;
            }

            internal CancellationToken BeginPreparation(CancellationToken lifetime)
            {
                _preparation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                return _preparation.Token;
            }

            internal bool TryCompletePreparation(CancellationToken attempt)
            {
                if (_preparation is null || _preparation.Token != attempt)
                {
                    return false;
                }

                _preparation.Dispose();
                _preparation = null;
                return true;
            }

            internal void SetPreparedLayout(PreparedIntonerLayout prepared)
            {
                DiscardPreparedLayout();
                Prepared = prepared;
                Failure = null;
            }

            internal void CancelPreparation()
            {
                if (_preparation is null)
                {
                    return;
                }

                CancellationTokenSource preparation = _preparation;
                _preparation = null;
                try
                {
                    preparation.Cancel();
                }
                finally
                {
                    preparation.Dispose();
                }
            }

            internal void DiscardPreparation()
            {
                try
                {
                    CancelPreparation();
                }
                finally
                {
                    DiscardPreparedLayout();
                }
            }

            private void DiscardPreparedLayout()
            {
                Prepared?.Dispose();
                Prepared = null;
            }

            internal IntonerApi.TemporarySourceApplyRequest CreateApplyRequest()
            {
                return Prepared!.CreateSource(SourceId, SessionId, NextRevision++);
            }

            internal IntonerApi.TemporarySourceRemoveRequest CreateRemoveRequest()
            {
                return new IntonerApi.TemporarySourceRemoveRequest(SourceId, SessionId, NextRevision++);
            }

            internal void AcceptApply(IntonerApi.TemporarySourceApplyRequest request,
                IntonerApi.TemporarySourceMutationResult receipt)
            {
                var source = new IntonerApi.TemporarySourceInfo(request.SourceId, request.SessionId, request.Name,
                    Math.Max(request.Revision, receipt.SourceRevision), DateTime.UtcNow, request.Objects,
                    request.Collections);
                NextRevision = Math.Max(NextRevision, receipt.SourceRevision + 1);
                AcceptPreparedLayout(source);
                var runtimeFailed = receipt.Status == IntonerApi.TemporarySourceMutationStatus.RuntimeApplyFailed;
                RuntimeApplyProblem = runtimeFailed && !string.IsNullOrEmpty(receipt.Message) ? receipt.Message : null;
                Runtime = runtimeFailed ? IntonerLayoutRuntimeState.DegradedHere : IntonerLayoutRuntimeState.Unknown;
            }

            internal void AcceptPreparedLayout(IntonerApi.TemporarySourceInfo source)
            {
                var installed = ObservedIntonerLayout.Accept(source, Prepared!);
                Prepared = null;
                ReplaceInstalled(installed);
                Failure = null;
            }

            internal void AcceptRemoval(IntonerApi.TemporarySourceMutationResult receipt)
            {
                ReplaceInstalled(null);
                NextRevision = Math.Max(NextRevision, receipt.SourceRevision + 1);
                ConfirmAbsent();
            }

            internal void ConfirmAbsent()
            {
                Runtime = IntonerLayoutRuntimeState.NotInstalled;
                AffectsCurrentLocation = null;
                Failure = null;
            }

            internal void ObserveInstalled(ObservedIntonerLayout installed)
            {
                ReplaceInstalled(installed);
                SessionId = installed.Source.SessionId;
                NextRevision = Math.Max(installed.Source.Revision + 1, 1);
            }

            internal void ObserveAbsent(bool hostChanged)
            {
                ReplaceInstalled(null);
                if (hostChanged)
                {
                    SessionId = Guid.NewGuid();
                    NextRevision = 1;
                }
            }

            private void ReplaceInstalled(ObservedIntonerLayout? replacement)
            {
                var previous = Installed;
                if (ReferenceEquals(previous, replacement))
                {
                    return;
                }

                Installed = replacement;
                RuntimeApplyProblem = null;
                SetRuntime(replacement is null ? IntonerLayoutRuntimeState.NotInstalled : IntonerLayoutRuntimeState.Unknown,
                    null);
                previous?.Dispose();
            }

            internal void SetRuntime(IntonerLayoutRuntimeState runtime, bool? affectsCurrentLocation)
            {
                Runtime = runtime;
                AffectsCurrentLocation = affectsCurrentLocation;
            }

            internal void RecordFailure(string message, long? retryAt)
            {
                Failure = new InstallationFailure(message, retryAt);
                if (retryAt is null)
                {
                    DiscardPreparedLayout();
                }
            }

            internal void ClearFailure()
            {
                Failure = null;
            }

            internal void RetryIfDue(long now)
            {
                if (Failure?.RetryAt is { } retryAt && retryAt <= now)
                {
                    Failure = null;
                }
            }

            public void Dispose()
            {
                try
                {
                    DiscardPreparation();
                }
                finally
                {
                    ReplaceInstalled(null);
                }
            }
        }
    }
}