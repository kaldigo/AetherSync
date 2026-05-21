using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI;

public partial class ApiController
{
    public async Task<List<PostingDto>> CommunityBoardGetPostings(World callerWorld)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<List<PostingDto>>(nameof(CommunityBoardGetPostings), callerWorld).ConfigureAwait(false);
    }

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

    public async Task CommunityBoardDeletePosting(Guid postingGuid)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(CommunityBoardDeletePosting), postingGuid).ConfigureAwait(false);
    }
}
