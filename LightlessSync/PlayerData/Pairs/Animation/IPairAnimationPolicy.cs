using LightlessSync.PlayerData.Handlers;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using PlayerCharacterDataFragment = LightlessSync.PlayerData.Data.CharacterDataFragmentPlayer;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns incoming and outgoing pap filtering contracts </summary>
internal interface IPairAnimationPolicy
{
    Task<int> StripIncompatiblePapAsync(
        GameObjectHandler handlerForApply,
        ApiCharacterData charaData,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token);

    bool IsBlockedPapHash(string? hash);

    Task VerifyOutgoingPlayerAnimationBonesAsync(
        Dictionary<string, List<ushort>>? playerBoneIndices,
        PlayerCharacterDataFragment fragment,
        CancellationToken token);
}
