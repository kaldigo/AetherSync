using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;

namespace LightlessSync.UI.CommunityBoard;

internal static class CommunityBoardPromotionModel
{
    public static PostingDto[] Select(
        IReadOnlyList<PostingDto> postings,
        IReadOnlySet<World> visibleWorlds,
        Guid? ownPosting,
        DateTimeOffset now,
        bool allowNsfw,
        Random random)
    {
        PostingDto[] selected = postings
            .Where(posting => visibleWorlds.Contains(posting.ServerId)
                && posting.Guid != ownPosting
                && posting.Open
                && posting.EndTime > now
                && !string.IsNullOrWhiteSpace(posting.Title)
                && (allowNsfw || !posting.IsNSFW))
            .ToArray();

        random.Shuffle(selected);
        return selected;
    }

    public static int CountUnseen(IReadOnlyList<PostingDto> postings, DateTime lastSeenUtc)
        => postings.Count(posting => posting.LastUpdate.UtcDateTime > lastSeenUtc);

    public static DateTime GetSeenMarker(IReadOnlyList<PostingDto> postings, DateTime nowUtc)
    {
        DateTime marker = nowUtc;
        foreach (PostingDto posting in postings)
            marker = posting.LastUpdate.UtcDateTime > marker ? posting.LastUpdate.UtcDateTime : marker;

        return marker;
    }
}
