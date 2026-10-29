using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.WebAPI.SignalR;

namespace LightlessSync.WebAPI;

public partial class ApiController
{
    public async Task<IntonerLayoutCatalogDto> IntonerLayoutsGetCatalogEntries(List<IntonerLayoutActivationKeyDto> keys,
        CancellationToken cancellationToken = default)
    {
        var session = RequireCurrentIntonerSession();
        return await ExecuteIntonerSessionCommandAsync<IntonerLayoutCatalogDto>(
            session, nameof(IntonerLayoutsGetCatalogEntries), [keys], cancellationToken).ConfigureAwait(false);
    }

    public async Task<IntonerLayoutCatalogDto> IntonerLayoutsGetCatalog(CancellationToken cancellationToken = default)
    {
        var session = RequireCurrentIntonerSession();
        return await ExecuteIntonerSessionCommandAsync<IntonerLayoutCatalogDto>(
                session, nameof(IntonerLayoutsGetCatalog), [], cancellationToken)
            .ConfigureAwait(false);
    }

    public Task IntonerLayoutsRenewPersonalLease()
    {
        var session = RequireCurrentIntonerSession();
        return RenewIntonerLayoutPersonalLeaseAsync(session, CancellationToken.None);
    }

    internal async Task RenewIntonerLayoutPersonalLeaseAsync(
        ApiConnectionSession session,
        CancellationToken cancellationToken)
    {
        await ExecuteIntonerSessionCommandAsync(
                session, nameof(IntonerLayoutsRenewPersonalLease), [],
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<IntonerLayoutPersonalAudienceDto> IntonerLayoutSetPersonalAudience(
        IntonerLayoutPersonalAudienceDto dto)
        => SetIntonerLayoutPersonalAudienceAsync(RequireCurrentIntonerSession(), dto, CancellationToken.None);

    internal async Task<IntonerLayoutPersonalAudienceDto> SetIntonerLayoutPersonalAudienceAsync(
        ApiConnectionSession session,
        IntonerLayoutPersonalAudienceDto dto,
        CancellationToken cancellationToken)
    {
        var mutationCommitted = false;
        try
        {
            var result = await ExecuteIntonerSessionCommandAsync<IntonerLayoutPersonalAudienceDto>(
                    session, nameof(IntonerLayoutSetPersonalAudience), [dto],
                    cancellationToken)
                .ConfigureAwait(false);
            mutationCommitted = _intonerLayoutCatalog.CommitPersonalAudienceMutation(session, result);
            return result;
        }
        finally
        {
            if (!mutationCommitted)
                _intonerLayoutCatalog.Invalidate(session,
                    [new(IntonerLayoutActivationKind.Pair, session.Connection.User.UID)]);
        }
    }

    public async Task<IntonerLayoutIntentMutationResultDto> IntonerLayoutSetPairOptIn(IntonerLayoutPairOptInDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.PublisherUID))
            throw new ArgumentException("Publisher UID cannot be empty", nameof(dto));
        var normalizedDto = dto with { PublisherUID = dto.PublisherUID.Trim() };
        var session = RequireCurrentIntonerSession();
        var mutationCommitted = false;
        try
        {
            var result = await ExecuteIntonerSessionCommandAsync<IntonerLayoutIntentMutationResultDto>(
                    session, nameof(IntonerLayoutSetPairOptIn), [normalizedDto])
                .ConfigureAwait(false);
            mutationCommitted = _intonerLayoutCatalog.CommitIntentMutation(session, result.Entry);
            return result;
        }
        finally
        {
            if (!mutationCommitted)
                _intonerLayoutCatalog.Invalidate(session,
                    [new(IntonerLayoutActivationKind.Pair, normalizedDto.PublisherUID)]);
        }
    }

    public async Task<IntonerLayoutIntentMutationResultDto> IntonerLayoutSetSyncshellSubscription(
        IntonerLayoutSyncshellSubscriptionDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.GroupGID))
            throw new ArgumentException("Syncshell GID cannot be empty", nameof(dto));
        var normalizedDto = dto with { GroupGID = dto.GroupGID.Trim() };
        var session = RequireCurrentIntonerSession();
        var mutationCommitted = false;
        try
        {
            var result = await ExecuteIntonerSessionCommandAsync<IntonerLayoutIntentMutationResultDto>(
                    session, nameof(IntonerLayoutSetSyncshellSubscription), [normalizedDto])
                .ConfigureAwait(false);
            mutationCommitted = _intonerLayoutCatalog.CommitIntentMutation(session, result.Entry);
            return result;
        }
        finally
        {
            if (!mutationCommitted)
                _intonerLayoutCatalog.Invalidate(session,
                    [new(IntonerLayoutActivationKind.Syncshell, normalizedDto.GroupGID)]);
        }
    }

    private async Task<TResult> ExecuteIntonerSessionCommandAsync<TResult>(
        ApiConnectionSession session,
        string methodName, object?[] args,
        CancellationToken cancellationToken = default)
    {
        if (!IsCurrentConnectionSession(session))
            throw IntonerSessionChanged(session);
        var result = await session.InvokeAsync<TResult>(methodName, args, cancellationToken).ConfigureAwait(false);
        if (!IsCurrentConnectionSession(session))
            throw IntonerSessionChanged(session);
        return result;
    }

    private async Task ExecuteIntonerSessionCommandAsync(
        ApiConnectionSession session,
        string methodName, object?[] args,
        CancellationToken cancellationToken = default)
    {
        if (!IsCurrentConnectionSession(session))
            throw IntonerSessionChanged(session);
        await session.InvokeAsync(methodName, args, cancellationToken).ConfigureAwait(false);
        if (!IsCurrentConnectionSession(session))
            throw IntonerSessionChanged(session);
    }

    private ApiConnectionSession RequireCurrentIntonerSession()
    {
        var session = ConnectionSession;
        if (session is null || !IsCurrentConnectionSession(session))
            throw new InvalidDataException("No ready Lightless connection is available");
        return session;
    }

    private static OperationCanceledException IntonerSessionChanged(ApiConnectionSession session)
        => new(
            "The Lightless connection changed while the Intoner operation was in progress",
            session.Lifetime);
}
