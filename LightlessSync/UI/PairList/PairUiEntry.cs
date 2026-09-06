using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Intoner;
using LightlessSync.UI.Models;

namespace LightlessSync.UI.PairList;

public sealed record PairUiEntry(
    PairDisplayEntry DisplayEntry,
    string AliasOrUid,
    string DisplayName,
    string Note,
    bool IsVisible,
    bool IsOnline,
    bool IsDirectlyPaired,
    bool IsTemporaryOnly,
    bool IsOneSided,
    bool HasAnyConnection,
    bool IsPaused,
    UserPermissions SelfPermissions,
    UserPermissions OtherPermissions,
    IndividualPairStatus? PairStatus,
    long LastAppliedDataBytes,
    long LastAppliedDataTris,
    long LastAppliedApproximateEffectiveTris,
    long LastAppliedApproximateVramBytes,
    long LastAppliedApproximateEffectiveVramBytes,
    PairUiThresholdWarning? ThresholdWarning,
    PairUiSoundActivity? RecentSoundActivity,
    PairUiLocation? Location,
    IntonerLayoutUiState? IntonerLayout = null)
{
    public PairUniqueIdentifier Ident => DisplayEntry.Ident;
    public IReadOnlyList<GroupFullInfoDto> Groups => DisplayEntry.Groups;
    public DateTime? LastSoundActivityAt => RecentSoundActivity?.LastObservedAtUtc;

    public long GetVramBytes(bool preferEffective)
        => preferEffective && LastAppliedApproximateEffectiveVramBytes >= 0
            ? LastAppliedApproximateEffectiveVramBytes
            : LastAppliedApproximateVramBytes;

    public long GetTriangleCount(bool preferEffective)
        => preferEffective && LastAppliedApproximateEffectiveTris >= 0
            ? LastAppliedApproximateEffectiveTris
            : LastAppliedDataTris;
}
