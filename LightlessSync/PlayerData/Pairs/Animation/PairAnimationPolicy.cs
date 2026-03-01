using LightlessSync.PlayerData.Handlers;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using PlayerCharacterDataFragment = LightlessSync.PlayerData.Data.CharacterDataFragmentPlayer;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> thin animation policy backed by delegates </summary>
internal sealed partial class PairAnimationPolicy : IPairAnimationPolicy
{
    private Func<GameObjectHandler, ApiCharacterData, Dictionary<(string GamePath, string? Hash), string>, CancellationToken, Task<int>>? _stripIncompatiblePap;
    private Func<Dictionary<string, List<ushort>>?, PlayerCharacterDataFragment, CancellationToken, Task>? _verifyOutgoingPlayerAnimationBones;

    public PairAnimationPolicy(Func<GameObjectHandler, ApiCharacterData, Dictionary<(string GamePath, string? Hash), string>, CancellationToken, Task<int>> stripIncompatiblePap)
        : this(stripIncompatiblePap, static (_, _, _) => Task.CompletedTask)
    {
    }

    public PairAnimationPolicy(Func<Dictionary<string, List<ushort>>?, PlayerCharacterDataFragment, CancellationToken, Task> verifyOutgoingPlayerAnimationBones)
        : this(static (_, _, _, _) => Task.FromResult(0), verifyOutgoingPlayerAnimationBones)
    {
    }

    public PairAnimationPolicy(
        Func<GameObjectHandler, ApiCharacterData, Dictionary<(string GamePath, string? Hash), string>, CancellationToken, Task<int>> stripIncompatiblePap,
        Func<Dictionary<string, List<ushort>>?, PlayerCharacterDataFragment, CancellationToken, Task> verifyOutgoingPlayerAnimationBones)
    {
        _stripIncompatiblePap = stripIncompatiblePap;
        _verifyOutgoingPlayerAnimationBones = verifyOutgoingPlayerAnimationBones;
    }

    public Task<int> StripIncompatiblePapAsync(
        GameObjectHandler handlerForApply,
        ApiCharacterData charaData,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token)
    {
        return _stripIncompatiblePap?.Invoke(handlerForApply, charaData, papOnly, token) ?? Task.FromResult(0);
    }

    public bool IsBlockedPapHash(string? hash)
    {
        return !string.IsNullOrWhiteSpace(hash) && IsBlockedPapHashInternal(hash);
    }

    public Task VerifyOutgoingPlayerAnimationBonesAsync(
        Dictionary<string, List<ushort>>? playerBoneIndices,
        PlayerCharacterDataFragment fragment,
        CancellationToken token)
    {
        return _verifyOutgoingPlayerAnimationBones?.Invoke(playerBoneIndices, fragment, token) ?? Task.CompletedTask;
    }
}
