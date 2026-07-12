using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ActorTracking;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies pair permissions and receiver local filters to inbound character data </summary>
internal sealed class PairInboundFilterPolicy
{
    [Flags]
    private enum FileFilter
    {
        None = 0,
        Vfx = 1 << 0,
        Sound = 1 << 1,
        Animations = 1 << 2,
    }

    private enum MinionOrMountKind
    {
        Unknown,
        Minion,
        Mount,
    }

    private readonly LightlessConfigService _configService;
    private readonly ActorObjectService      _actorObjectService;

    public PairInboundFilterPolicy(LightlessConfigService configService, ActorObjectService actorObjectService)
    {
        _configService      = configService;
        _actorObjectService = actorObjectService;
    }

    public bool RequiresMinionOrMountReevaluation
    {
        get
        {
            var filters = _configService.Current.GlobalModFilter;
            return filters.HasFlag(GlobalModFilter.Mounts)
                != filters.HasFlag(GlobalModFilter.Minions);
        }
    }

    public void Apply(CharacterData data, UserPermissions pairPermissions, uint ownerEntityId)
    {
        var globalFilters = _configService.Current.GlobalModFilter;
        ApplyOwnedObjectFilters(data.GlamourerData, data.CustomizePlusData, data.FileReplacements, globalFilters, ownerEntityId);
        ApplyFileFilters(data.FileReplacements, GetFileFilters(pairPermissions, globalFilters));
    }

    public void Apply(PairInboundDeltaState deltaState, UserPermissions pairPermissions, uint ownerEntityId)
    {
        var globalFilters = _configService.Current.GlobalModFilter;
        ApplyOwnedObjectFilters(deltaState.GlamourerData, deltaState.CustomizePlusData, deltaState.FileReplacements, globalFilters, ownerEntityId);
        ApplyFileFilters(deltaState.FileReplacements, GetFileFilters(pairPermissions, globalFilters));
    }

    private void ApplyOwnedObjectFilters(
        Dictionary<LightlessObjectKind, string> glamourerData,
        Dictionary<LightlessObjectKind, string> customizePlusData,
        Dictionary<LightlessObjectKind, List<FileReplacementData>> fileReplacements,
        GlobalModFilter filters,
        uint ownerEntityId)
    {
        if (filters.HasFlag(GlobalModFilter.Pets))
        {
            RemoveObjectData(LightlessObjectKind.Pet, glamourerData, customizePlusData, fileReplacements);
            RemoveObjectData(LightlessObjectKind.Companion, glamourerData, customizePlusData, fileReplacements);
        }

        if (filters.HasFlag(GlobalModFilter.FashionAccessories))
        {
            RemoveObjectData(LightlessObjectKind.FashionAccessory, glamourerData, customizePlusData, fileReplacements);
        }

        if (ShouldFilterMinionOrMount(filters, ownerEntityId))
        {
            RemoveObjectData(LightlessObjectKind.MinionOrMount, glamourerData, customizePlusData, fileReplacements);
        }
    }

    private bool ShouldFilterMinionOrMount(GlobalModFilter filters, uint ownerEntityId)
    {
        bool filterMounts = filters.HasFlag(GlobalModFilter.Mounts);
        bool filterMinions = filters.HasFlag(GlobalModFilter.Minions);
        if (filterMounts == filterMinions)
            return filterMounts;

        var kind = ResolveMinionOrMountKind(ownerEntityId);
        return kind switch
        {
            MinionOrMountKind.Mount => filterMounts,
            MinionOrMountKind.Minion => filterMinions,
            _ => true,
        };
    }

    private MinionOrMountKind ResolveMinionOrMountKind(uint ownerEntityId)
    {
        if (!_actorObjectService.TryGetOwnedObject(ownerEntityId, LightlessObjectKind.MinionOrMount, out var address, out _)
            || !_actorObjectService.TryResolveDescriptorByAddress(address, out var descriptor))
        {
            return MinionOrMountKind.Unknown;
        }

        return descriptor.ObjectKind switch
        {
            DalamudObjectKind.Mount => MinionOrMountKind.Mount,
            DalamudObjectKind.Companion => MinionOrMountKind.Minion,
            _ => MinionOrMountKind.Unknown,
        };
    }

    private static void RemoveObjectData(
        LightlessObjectKind objectKind,
        Dictionary<LightlessObjectKind, string> glamourerData,
        Dictionary<LightlessObjectKind, string> customizePlusData,
        Dictionary<LightlessObjectKind, List<FileReplacementData>> fileReplacements)
    {
        glamourerData.Remove(objectKind);
        customizePlusData.Remove(objectKind);
        fileReplacements.Remove(objectKind);
    }

    private static FileFilter GetFileFilters(UserPermissions permissions, GlobalModFilter globalFilters)
    {
        var filters = FileFilter.None;
        if (permissions.IsDisableVFX() || globalFilters.HasFlag(GlobalModFilter.Vfx))
            filters |= FileFilter.Vfx;
        if (permissions.IsDisableSounds() || globalFilters.HasFlag(GlobalModFilter.Sound))
            filters |= FileFilter.Sound;
        if (permissions.IsDisableAnimations() || globalFilters.HasFlag(GlobalModFilter.Animations))
            filters |= FileFilter.Animations;
        return filters;
    }

    private static void ApplyFileFilters(
        Dictionary<LightlessObjectKind, List<FileReplacementData>> fileReplacements,
        FileFilter filters)
    {
        if (filters == FileFilter.None)
            return;

        foreach (var replacements in fileReplacements.Values)
        {
            for (var replacementIndex = replacements.Count - 1; replacementIndex >= 0; replacementIndex--)
            {
                var replacement = replacements[replacementIndex];
                var retainedPaths = FilterPaths(replacement.GamePaths, filters);
                if (retainedPaths.Length == 0)
                    replacements.RemoveAt(replacementIndex);
                else if (retainedPaths.Length != replacement.GamePaths.Length)
                    replacement.GamePaths = retainedPaths;
            }
        }
    }

    private static string[] FilterPaths(string[] paths, FileFilter filters)
    {
        List<string>? retainedPaths = null;
        for (var pathIndex = 0; pathIndex < paths.Length; pathIndex++)
        {
            if (!ShouldFilterPath(paths[pathIndex], filters))
            {
                retainedPaths?.Add(paths[pathIndex]);
                continue;
            }

            retainedPaths ??= new List<string>(paths.Length - 1);
            for (var retainedIndex = 0; retainedIndex < pathIndex; retainedIndex++)
                retainedPaths.Add(paths[retainedIndex]);
        }

        return retainedPaths?.ToArray() ?? paths;
    }

    private static bool ShouldFilterPath(string path, FileFilter filters)
        => filters.HasFlag(FileFilter.Sound) && path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
        || filters.HasFlag(FileFilter.Animations)
            && (path.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))
        || filters.HasFlag(FileFilter.Vfx)
            && (path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase));
}
