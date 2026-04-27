using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> one inbound delta hint item used to build apply changes without full diffing </summary>
public readonly record struct PairInboundDeltaHint(
    ObjectKind ObjectKind,
    PairChangeType Type);
