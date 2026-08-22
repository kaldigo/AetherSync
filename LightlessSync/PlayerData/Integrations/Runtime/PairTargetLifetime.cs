using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Identifies one <c>PairHandler</c> instance.
/// </summary>
internal readonly record struct PairHandlerRealizationLease(Guid SessionId)
{
    public bool IsValid => SessionId != Guid.Empty;
}

/// <summary>
/// Identifies a game object assigned to a pair handler. The handler uses it to
/// reject work for an object that has since been replaced.
/// </summary>
internal readonly record struct PairTargetIncarnationLease(Guid SessionId, ObjectKind TargetKind, long Incarnation)
{
    public bool IsValid => SessionId != Guid.Empty && Incarnation > 0;
}
