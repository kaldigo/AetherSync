using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.WebAPI.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI;

public partial class ApiController
{
    public async Task<List<PostingDto>> CommunityBoardGetPostings(World callerWorld)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<PostingDto>>(nameof(CommunityBoardGetPostings), callerWorld).ConfigureAwait(false);
    }

    internal Task<List<PostingDto>> CommunityBoardGetPostings(
        ApiConnectionSession session,
        World callerWorld,
        CancellationToken cancellationToken)
        => session.InvokeAsync<List<PostingDto>>(
            nameof(CommunityBoardGetPostings),
            [callerWorld],
            cancellationToken);

    public async Task<PostingDto?> CommunityBoardCreatePosting(PostingCreateRequest request)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<PostingDto?>(nameof(CommunityBoardCreatePosting), request).ConfigureAwait(false);
    }

    public async Task<PostingDto?> CommunityBoardEditPosting(PostingEditRequest request)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<PostingDto?>(nameof(CommunityBoardEditPosting), request).ConfigureAwait(false);
    }

    internal Task<PostingDto?> CommunityBoardCreatePosting(ApiConnectionSession session, PostingCreateRequest request)
        => session.InvokeAsync<PostingDto?>(nameof(CommunityBoardCreatePosting), [request], CancellationToken.None);

    internal Task<PostingDto?> CommunityBoardEditPosting(ApiConnectionSession session, PostingEditRequest request)
        => session.InvokeAsync<PostingDto?>(nameof(CommunityBoardEditPosting), [request], CancellationToken.None);

    public async Task CommunityBoardDeletePosting(Guid postingGuid)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(CommunityBoardDeletePosting), postingGuid).ConfigureAwait(false);
    }

    internal Task CommunityBoardDeletePosting(ApiConnectionSession session, Guid postingGuid)
        => session.InvokeAsync(nameof(CommunityBoardDeletePosting), [postingGuid], CancellationToken.None);
}
