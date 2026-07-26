using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.Interop.Ipc;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Utils;
using NativeObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace LightlessSync.Services.CharaData;

/// <summary> owns /gpose actor discovery, identity, and target resolution </summary>
internal sealed class GposeActorService
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcCallerBrio _brio;

    public GposeActorService(DalamudUtilService dalamudUtil, IpcCallerBrio brio)
    {
        _dalamudUtil = dalamudUtil;
        _brio = brio;
    }

    public Task<ActorIdentity?> GetTargetAsync()
        => _dalamudUtil.RunOnFrameworkThread(GetTarget);

    public unsafe ActorIdentity? GetTarget()
    {
        _dalamudUtil.EnsureIsOnFramework();
        return _dalamudUtil.IsInGpose
            && TryCreateTarget(DalamudUtilService.GposeTarget, out var target)
                ? target
                : null;
    }

    public unsafe IReadOnlyList<ActorIdentity> GetActors()
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_dalamudUtil.IsInGpose)
            return [];

        var actors = new List<ActorIdentity>();
        var addresses = new HashSet<nint>();
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return actors;

        var objects = manager->Objects.IndexSorted;
        for (var i = GposeIndexUtils.GposePlayerIndexStart;
             i < Math.Min(GposeIndexUtils.GposePlayerIndexEnd, objects.Length);
             i++)
        {
            AddActor(objects[i].Value, i, actors, addresses);
        }

        foreach (var address in _brio.GetActorAddresses())
        {
            if (!addresses.Contains(address)
                && TryFindTableIndex((GameObject*)address, out var tableIndex))
            {
                AddActor(objects[tableIndex].Value, tableIndex, actors, addresses);
            }
        }

        actors.Sort(static (left, right) => left.TableIndex.CompareTo(right.TableIndex));
        return actors;
    }

    public Task<nint> ResolveAddressAsync(ActorIdentity target)
        => _dalamudUtil.RunOnFrameworkThread(() => ResolveAddress(target));

    public Task<ActorIdentity?> FindActorAsync(nint address)
        => _dalamudUtil.RunOnFrameworkThread(() => FindActor(address, 0));

    public Task<ActorIdentity?> FindGposeActorAsync(nint address)
        => _dalamudUtil.RunOnFrameworkThread(() => FindActor(address, GposeIndexUtils.GposeCameraIndex));

    public Task<ActorIdentity?> FindGposeMirrorAsync(string name)
        => _dalamudUtil.RunOnFrameworkThread(() => FindGposeMirror(name));

    public unsafe ActorIdentity? FindGposeMirror(string name)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (!_dalamudUtil.IsInGpose || string.IsNullOrEmpty(name))
            return null;

        var manager = GameObjectManager.Instance();
        if (manager == null)
            return null;

        var objects = manager->Objects.IndexSorted;
        for (var i = GposeIndexUtils.GposePlayerIndexStart;
             i < Math.Min(GposeIndexUtils.GposePlayerIndexEnd, objects.Length);
             i++)
        {
            var actor = objects[i].Value;
            if (actor != null
                && actor->ObjectKind == NativeObjectKind.Pc
                && string.Equals(actor->NameString ?? string.Empty, name, StringComparison.Ordinal))
            {
                return CreateIdentity(actor, i);
            }
        }

        return null;
    }

    private unsafe ActorIdentity? FindActor(nint address, int firstIndex)
    {
        _dalamudUtil.EnsureIsOnFramework();
        var manager = GameObjectManager.Instance();
        if (address == nint.Zero || manager == null)
            return null;

        var objects = manager->Objects.IndexSorted;
        for (var i = firstIndex;
             i < Math.Min(GposeIndexUtils.ClientObjectIndexEndExclusive, objects.Length);
             i++)
        {
            var actor = objects[i].Value;
            if ((nint)actor == address && actor->ObjectKind == NativeObjectKind.Pc)
                return CreateIdentity(actor, i);
        }

        return null;
    }

    public unsafe nint ResolveAddress(ActorIdentity target)
    {
        _dalamudUtil.EnsureIsOnFramework();
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return nint.Zero;

        var objects = manager->Objects.IndexSorted;
        if ((uint)target.TableIndex >= (uint)objects.Length)
            return nint.Zero;

        var candidate = objects[target.TableIndex].Value;
        if (candidate == null || candidate->ObjectKind != NativeObjectKind.Pc)
            return nint.Zero;

        var address = (nint)candidate;
        return address == target.Address ? address : nint.Zero;
    }

    public unsafe bool SetTarget(ActorIdentity target)
    {
        var address = ResolveAddress(target);
        if (address == nint.Zero)
            return false;

        DalamudUtilService.GposeTarget = (GameObject*)address;
        return true;
    }

    private static unsafe void AddActor(GameObject* actor, int tableIndex,
        List<ActorIdentity> actors, HashSet<nint> addresses)
    {
        if (actor == null || actor->ObjectKind != NativeObjectKind.Pc)
            return;

        var address = (nint)actor;
        if (addresses.Add(address))
            actors.Add(CreateIdentity(actor, tableIndex));
    }

    private static unsafe bool TryCreateTarget(GameObject* actor, out ActorIdentity target)
    {
        target = default;
        var manager = GameObjectManager.Instance();
        if (actor == null || manager == null)
            return false;

        if (!TryFindTableIndex(actor, out var tableIndex))
            return false;

        var candidate = manager->Objects.IndexSorted[tableIndex].Value;
        if (candidate == null || candidate->ObjectKind != NativeObjectKind.Pc)
            return false;

        target = CreateIdentity(candidate, tableIndex);
        return true;
    }

    private static unsafe ActorIdentity CreateIdentity(GameObject* actor, int tableIndex)
        => new(tableIndex, (nint)actor, actor->NameString ?? string.Empty);

    private static unsafe bool TryFindTableIndex(GameObject* actor, out int tableIndex)
    {
        tableIndex = -1;
        var manager = GameObjectManager.Instance();
        if (actor == null || manager == null)
            return false;

        var objects = manager->Objects.IndexSorted;
        for (var i = GposeIndexUtils.GposeCameraIndex;
             i < Math.Min(GposeIndexUtils.ClientObjectIndexEndExclusive, objects.Length);
             i++)
        {
            if (objects[i].Value != actor)
                continue;

            tableIndex = i;
            return true;
        }

        return false;
    }
}
