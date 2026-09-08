using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed record IntonerPublicationDraft(
        ApiConnectionSession? Session,
        IntonerLayoutPublicationTargetDto Target,
        Guid LayoutId,
        string Description,
        long ServerRevision);

    internal sealed record IntonerPublicationEditorSnapshot(
        IntonerPublicationDraft? Draft,
        PreparedIntonerPublication? Preview,
        bool IsRunning,
        string Message,
        bool Failed);

    /// <summary>
    /// Manages the publication draft / preview / edit / publish / etc. operations.
    /// </summary>
    internal sealed class IntonerPublicationEditor : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly IntonerLayoutConfigService _configuration;
        private readonly IntonerLayoutPublisher _publisher;
        private readonly ApiController _api;

        private IntonerPublicationDraft? _draft;
        private PreparedIntonerPublication? _preview;
        private CancellationTokenSource? _operation;
        private string _message = string.Empty;
        private bool _failed;
        private bool _disposed;

        internal IntonerPublicationEditor(IntonerLayoutPublisher publisher, IntonerLayoutConfigService configuration,
            ApiController api)
        {
            _configuration = configuration;
            _publisher = publisher;
            _api = api;
        }

        internal IntonerPublicationEditorSnapshot Current
        {
            get
            {
                lock (_lock)
                {
                    return new IntonerPublicationEditorSnapshot(_draft, _preview, _operation is not null, _message, _failed);
                }
            }
        }

        internal void Observe(ApiConnectionSession? session, IntonerLayoutPublicationTargetDto target, long serverRevision,
            string? description, IReadOnlyList<IntonerApi.SavedObjectLayoutInfo> layouts)
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                if (_draft is null || !ReferenceEquals(_draft.Session, session) || _draft.Target != target)
                {
                    Cancel();
                    _draft = new IntonerPublicationDraft(session, target, Guid.Empty, description ?? string.Empty,
                        serverRevision);
                }

                _draft = _draft with { ServerRevision = serverRevision };
                if (session is null || layouts.Any(layout => layout.Id == _draft.LayoutId))
                {
                    return;
                }

                var binding = _configuration.GetBinding(session.ServiceUri, session.Connection.User.UID, target);
                var layoutId = binding is not null && layouts.Any(layout => layout.Id == binding.LocalSavedLayoutId)
                    ? binding.LocalSavedLayoutId
                    : layouts.FirstOrDefault()?.Id ?? Guid.Empty;
                if (_draft.LayoutId != layoutId)
                {
                    Cancel();
                    _draft = _draft with { LayoutId = layoutId };
                }
            }
        }

        internal void SelectLayout(Guid layoutId)
        {
            lock (_lock)
            {
                if (_disposed || _draft is null || _draft.LayoutId == layoutId)
                {
                    return;
                }

                Cancel();
                _draft = _draft with { LayoutId = layoutId };
                if (_draft.Session is { } session)
                {
                    _configuration.Select(session.ServiceUri, session.Connection.User.UID, _draft.Target, layoutId);
                }
            }
        }

        internal void EditDescription(string description)
        {
            lock (_lock)
            {
                if (_disposed || _draft is null || string.Equals(_draft.Description, description, StringComparison.Ordinal))
                {
                    return;
                }

                Cancel();
                _draft = _draft with { Description = description };
            }
        }

        internal Task PrepareAsync()
        {
            lock (_lock)
            {
                if (_draft is not { Session: not null, LayoutId: var id } draft || id == Guid.Empty)
                {
                    return Task.CompletedTask;
                }

                return RunAsync("Building preview...",
                    async token =>
                    {
                        var session = draft.Session;
                        _configuration.Select(session.ServiceUri, session.Connection.User.UID, draft.Target, draft.LayoutId);
                        var binding = _configuration.GetBinding(session.ServiceUri, session.Connection.User.UID, draft.Target)!;
                        var preview = await _publisher.PrepareAsync(session, binding, draft.ServerRevision,
                            draft.Description, token).ConfigureAwait(false);
                        return new Outcome("Preview is ready for review.", Preview: preview);
                    });
            }
        }

        internal Task PublishAsync()
        {
            lock (_lock)
            {
                if (_preview is not { } preview)
                {
                    return Task.CompletedTask;
                }

                return RunAsync("Publishing...", async token =>
                {
                    var result = await _publisher.PublishPreparedAsync(preview, token).ConfigureAwait(false);
                    return MutationOutcome(result, $"Published revision {result.CurrentPublicationRevision}.",
                        "Publication");
                }, true);
            }
        }

        internal Task UnpublishAsync()
        {
            lock (_lock)
            {
                if (_draft is not { Session: not null } draft)
                {
                    return Task.CompletedTask;
                }

                return RunAsync("Unpublishing...", async token =>
                {
                    var result = await _publisher.UnpublishAsync(draft.Session, draft.Target, draft.ServerRevision, token)
                        .ConfigureAwait(false);
                    return MutationOutcome(result,
                        $"Unpublished. The server revision is now {result.CurrentPublicationRevision}.", "Unpublish");
                }, true);
            }
        }

        internal Task UpdateAudienceAsync(IntonerLayoutPersonalAudienceDto audience)
        {
            lock (_lock)
            {
                if (_draft?.Session is not { } session)
                {
                    return Task.CompletedTask;
                }

                return RunAsync("Updating publication audience...", async token =>
                {
                    await _api.SetIntonerLayoutPersonalAudienceAsync(session, audience, token).ConfigureAwait(false);
                    return new Outcome("Publication audience updated.");
                });
            }
        }

        private sealed record Outcome(string Message, bool Failed = false, PreparedIntonerPublication? Preview = null);

        private static Outcome MutationOutcome(IntonerLayoutPublicationMutationResultDto result, string success,
            string action)
        {
            return result.Status == IntonerLayoutPublicationMutationStatus.Success
                ? new Outcome(success)
                : new Outcome(
                    string.IsNullOrWhiteSpace(result.Message)
                        ? $"{action} was not accepted ({result.Status})."
                        : result.Message, true);
        }

        // Called with the editor lock held. Start the command now so it captures
        // this connection before the selected publication owner can change.
        private async Task RunAsync(string message, Func<CancellationToken, Task<Outcome>> command,
            bool discardPreview = false)
        {
            if (_disposed || _operation is not null)
            {
                return;
            }

            using var operation = _draft?.Session is { } session
                ? CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime)
                : new CancellationTokenSource();
            _operation = operation;
            _message = message;
            _failed = false;
            if (discardPreview)
            {
                _preview = null;
            }

            Outcome? outcome = null;
            try
            {
                operation.Token.ThrowIfCancellationRequested();
                outcome = await command(operation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                outcome = new Outcome(exception.Message, true);
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_operation, operation))
                    {
                        if (operation.IsCancellationRequested)
                        {
                            outcome = null;
                        }

                        _operation = null;
                        _message = outcome?.Message ?? string.Empty;
                        _failed = outcome?.Failed ?? false;
                        if (outcome?.Preview is { } preview)
                        {
                            _preview = preview;
                        }
                    }
                }
            }
        }

        internal void DiscardPreview()
        {
            lock (_lock)
            {
                _preview = null;
            }
        }

        internal void Cancel()
        {
            lock (_lock)
            {
                var operation = _operation;
                _operation = null;
                _preview = null;
                _message = string.Empty;
                _failed = false;
                operation?.Cancel();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                Cancel();
            }
        }
    }
}
