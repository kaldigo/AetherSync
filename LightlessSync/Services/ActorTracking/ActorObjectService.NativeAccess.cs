using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.Utils;

namespace LightlessSync.Services.ActorTracking;

public sealed partial class ActorObjectService
{
    public bool IsCurrentLifetime(ActorDescriptor descriptor)
        => descriptor.Lifetime is not null
            && TryGetTrackedDescriptor(descriptor.Address, out var current)
            && ReferenceEquals(current.Lifetime, descriptor.Lifetime)
            && current.ObjectIndex == descriptor.ObjectIndex;

    internal unsafe bool TryGetLiveActor(ActorDescriptor descriptor, out GameObject* actor)
    {
        actor = null;
        return CanAccessNativeActors && IsCurrentLifetime(descriptor)
            && TryGetGameObjectByDescriptor(descriptor, out actor);
    }

    internal unsafe bool TryGetLiveActor(nint address, out GameObject* actor)
    {
        actor = null;
        return CanAccessNativeActors && TryFindLiveGameObjectByAddress(address, out actor);
    }

    internal unsafe bool TryGetLiveActor(ushort index, nint expectedAddress, out GameObject* actor)
    {
        actor = null;
        return CanAccessNativeActors && NativeGameObjectUtils.TryGetGameObjectByIndex(index, expectedAddress, out actor);
    }

    internal unsafe bool TryGetLiveLocalPlayer(out Character* actor)
    {
        actor = null;
        return CanAccessNativeActors && NativeGameObjectUtils.TryGetLocalPlayer(out actor);
    }

    internal unsafe bool IsLiveLocalPlayer(nint address)
        => address != nint.Zero && TryGetLiveLocalPlayer(out var actor) && (nint)actor == address;

    internal unsafe bool TryReadLiveActor(nint address, out GameObject snapshot)
    {
        snapshot = default;
        if (!TryGetLiveActor(address, out var actor))
            return false;
        snapshot = *actor;
        return true;
    }

    internal unsafe bool TryGetLiveActorId(nint address, out ulong id)
    {
        id = NativeGameObjectUtils.InvalidGameObjectId;
        if (!TryGetLiveActor(address, out var actor))
            return false;
        id = actor->GetGameObjectId().Id;
        return true;
    }

    private bool CanAccessNativeActors => _framework.IsInFrameworkUpdateThread && !Volatile.Read(ref _trackingStopped);
}
