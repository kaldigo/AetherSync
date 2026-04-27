using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> identifies a pending outbound change for one owned object </summary>
internal readonly record struct PairOutboundPendingUpdate(
    ObjectKind ObjectKind,
    PairChangeType Type,
    bool RequiresFullRefresh = false)
{
    public static PairOutboundPendingUpdate ForPlayer(PairChangeType type)
        => new(ObjectKind.Player, type);

    public static PairOutboundPendingUpdate ForFullRefresh(ObjectKind objectKind)
        => new(objectKind, PairChangeType.None, true);
}
