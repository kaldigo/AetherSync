using System.Collections.Generic;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.UI.Models;

public sealed record PairDisplayEntry(
    Pair Pair,
    IReadOnlyList<GroupFullInfoDto> Groups,
    IPairHandler? Handler)
{
    public PairUniqueIdentifier Ident => new(Pair.UserData.UID);
    public UserData User => Pair.UserData;
    public bool IsOnline => Pair.IsOnline;
    public bool IsVisible => Handler?.IsVisible ?? false;
    public bool IsDirectlyPaired => Pair.IsDirectlyPaired;
    public bool IsOneSided => Pair.IsOneSidedPair;
    public bool HasAnyConnection => Pair.HasAnyConnection();
    public string? IdentString => string.IsNullOrEmpty(Pair.Ident) ? null : Pair.Ident;
    public UserPermissions SelfPermissions => Pair.UserPair.OwnPermissions;
    public UserPermissions OtherPermissions => Pair.UserPair.OtherPermissions;
    public IndividualPairStatus? PairStatus => Pair.UserPair.IndividualPairStatus;
}
