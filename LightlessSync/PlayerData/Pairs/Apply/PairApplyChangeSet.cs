using System.Text;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

[Flags]
internal enum PairApplyChangeKinds
{
    None = 0,
    ModdedPaths = 1 << 0,
    Customization = 1 << 1,
}

[Flags]
internal enum PairApplyObjectChanges
{
    None = 0,
    ModFiles = 1 << 0,
    ModManip = 1 << 1,
    Glamourer = 1 << 2,
    Customize = 1 << 3,
    Heels = 1 << 4,
    Honorific = 1 << 5,
    Moodles = 1 << 6,
    PetNames = 1 << 7,
}

internal readonly record struct PairApplyObjectChangeEntry(ObjectKind ObjectKind, PairApplyObjectChanges Changes);

/// <summary> compact per object apply changes in stable object order </summary>
internal sealed class PairApplyObjectChangeMap
{
    private PairApplyObjectChanges _player;
    private PairApplyObjectChanges _minionOrMount;
    private PairApplyObjectChanges _companion;
    private PairApplyObjectChanges _pet;
    private PairApplyObjectChanges _fashionAccessory;

    public bool HasChanges => _player != PairApplyObjectChanges.None
        || _minionOrMount != PairApplyObjectChanges.None
        || _companion != PairApplyObjectChanges.None
        || _pet != PairApplyObjectChanges.None
        || _fashionAccessory != PairApplyObjectChanges.None;

    public void Add(ObjectKind objectKind, PlayerChanges change)
    {
        Add(objectKind, change.ToObjectChanges());
    }

    public void Add(ObjectKind objectKind, PairApplyObjectChanges changes)
    {
        if (changes == PairApplyObjectChanges.None)
        {
            return;
        }

        switch (objectKind)
        {
            case ObjectKind.Player:
                _player |= changes;
                break;
            case ObjectKind.MinionOrMount:
                _minionOrMount |= changes;
                break;
            case ObjectKind.Companion:
                _companion |= changes;
                break;
            case ObjectKind.Pet:
                _pet |= changes;
                break;
            case ObjectKind.FashionAccessory:
                _fashionAccessory |= changes;
                break;
        }
    }

    public PairApplyObjectChanges Get(ObjectKind objectKind)
    {
        return objectKind switch
        {
            ObjectKind.Player => _player,
            ObjectKind.MinionOrMount => _minionOrMount,
            ObjectKind.Companion => _companion,
            ObjectKind.Pet => _pet,
            ObjectKind.FashionAccessory => _fashionAccessory,
            _ => PairApplyObjectChanges.None,
        };
    }

    public bool TryGetValue(ObjectKind objectKind, out PairApplyObjectChanges changes)
    {
        changes = Get(objectKind);
        return changes != PairApplyObjectChanges.None;
    }

    public Enumerator GetEnumerator() => new(this);

    public override string ToString()
    {
        if (!HasChanges)
        {
            return "none";
        }

        var sb = new StringBuilder();
        var hasEntry = false;
        foreach (var entry in this)
        {
            if (hasEntry)
            {
                sb.Append(';');
            }

            hasEntry = true;
            sb.Append(entry.ObjectKind);
            sb.Append('=');
            AppendChanges(sb, entry.Changes);
        }

        return sb.ToString();
    }

    private static void AppendChanges(StringBuilder sb, PairApplyObjectChanges changes)
    {
        var hasChange = false;
        foreach (var change in changes.EnumerateInOrder())
        {
            if (hasChange)
            {
                sb.Append('|');
            }

            hasChange = true;
            sb.Append(change);
        }

        if (!hasChange)
        {
            sb.Append(PairApplyObjectChanges.None);
        }
    }

    internal struct Enumerator
    {
        private readonly PairApplyObjectChangeMap _owner;
        private int _index;

        public Enumerator(PairApplyObjectChangeMap owner)
        {
            _owner = owner;
            _index = 0;
            Current = default;
        }

        public PairApplyObjectChangeEntry Current { get; private set; }

        public bool MoveNext()
        {
            while (_index < PairTrackedObjectKinds.All.Length)
            {
                var objectKind = PairTrackedObjectKinds.All[_index++];
                var changes = _owner.Get(objectKind);
                if (changes == PairApplyObjectChanges.None)
                {
                    continue;
                }

                Current = new PairApplyObjectChangeEntry(objectKind, changes);
                return true;
            }

            return false;
        }
    }
}

/// <summary> normalized apply change summary derived from diff output </summary>
internal readonly record struct PairApplyChangeSet(
    PairApplyObjectChangeMap UpdatedData,
    PairApplyChangeKinds ChangeKinds)
{
    public bool HasChanges => UpdatedData.HasChanges;
    public bool RequiresModdedPathUpdate => ChangeKinds.HasFlag(PairApplyChangeKinds.ModdedPaths);
    public bool HasCustomizationChanges => ChangeKinds.HasFlag(PairApplyChangeKinds.Customization);
    public bool HasModChanges => RequiresModdedPathUpdate;
    public bool RequiresHeavyApply => RequiresModdedPathUpdate;

    public static PairApplyChangeSet Empty => new(new PairApplyObjectChangeMap(), PairApplyChangeKinds.None);

    public PairApplyChangeSet FilterToObject(ObjectKind objectKind)
    {
        if (!UpdatedData.TryGetValue(objectKind, out var changes))
        {
            return Empty;
        }

        var updatedData = new PairApplyObjectChangeMap();
        updatedData.Add(objectKind, changes);
        return new PairApplyChangeSet(updatedData, changes.DeriveChangeKinds());
    }

    public IReadOnlyList<ObjectKind> GetModFileKinds()
    {
        List<ObjectKind>? kinds = null;
        foreach (var entry in UpdatedData)
        {
            if (!entry.Changes.Has(PlayerChanges.ModFiles))
            {
                continue;
            }

            kinds ??= [];
            kinds.Add(entry.ObjectKind);
        }

        if (kinds != null)
            return kinds;

        return Array.Empty<ObjectKind>();
    }

    public static void AccumulateChangeKinds(ref PairApplyChangeKinds changeKinds, PlayerChanges change)
    {
        if (change == PlayerChanges.ModFiles)
        {
            changeKinds |= PairApplyChangeKinds.ModdedPaths;
        }

        if (IsCustomizationChange(change))
        {
            changeKinds |= PairApplyChangeKinds.Customization;
        }
    }

    public static bool IsCustomizationChange(PlayerChanges change)
    {
        return change is PlayerChanges.ModManip
            or PlayerChanges.Glamourer
            or PlayerChanges.Customize
            or PlayerChanges.Heels
            or PlayerChanges.Honorific
            or PlayerChanges.Moodles
            or PlayerChanges.PetNames;
    }
}

internal static class PairApplyObjectChangesExtensions
{
    private const PairApplyObjectChanges CustomizationStageMask =
        PairApplyObjectChanges.ModManip
        | PairApplyObjectChanges.Glamourer
        | PairApplyObjectChanges.Customize
        | PairApplyObjectChanges.Heels
        | PairApplyObjectChanges.Honorific
        | PairApplyObjectChanges.Moodles
        | PairApplyObjectChanges.PetNames;

    private const PairApplyObjectChanges FullyLoadedTargetMask =
        CustomizationStageMask;

    private static readonly PlayerChanges[] OrderedPlayerChanges =
    [
        PlayerChanges.ModFiles,
        PlayerChanges.Glamourer,
        PlayerChanges.ModManip,
        PlayerChanges.Customize,
        PlayerChanges.Heels,
        PlayerChanges.Honorific,
        PlayerChanges.Moodles,
        PlayerChanges.PetNames,
    ];

    public static PairApplyObjectChanges ToObjectChanges(this PlayerChanges change)
    {
        return change switch
        {
            PlayerChanges.ModFiles => PairApplyObjectChanges.ModFiles,
            PlayerChanges.ModManip => PairApplyObjectChanges.ModManip,
            PlayerChanges.Glamourer => PairApplyObjectChanges.Glamourer,
            PlayerChanges.Customize => PairApplyObjectChanges.Customize,
            PlayerChanges.Heels => PairApplyObjectChanges.Heels,
            PlayerChanges.Honorific => PairApplyObjectChanges.Honorific,
            PlayerChanges.Moodles => PairApplyObjectChanges.Moodles,
            PlayerChanges.PetNames => PairApplyObjectChanges.PetNames,
            _ => PairApplyObjectChanges.None,
        };
    }

    public static bool Has(this PairApplyObjectChanges changes, PlayerChanges change)
    {
        var target = change.ToObjectChanges();
        return target != PairApplyObjectChanges.None && (changes & target) != 0;
    }

    public static bool RequiresCustomizationStage(this PairApplyObjectChanges changes)
        => (changes & CustomizationStageMask) != 0;

    public static bool RequiresFullyLoadedTarget(this PairApplyObjectChanges changes)
        => (changes & FullyLoadedTargetMask) != 0;

    public static PairApplyChangeKinds DeriveChangeKinds(this PairApplyObjectChanges changes)
    {
        var changeKinds = PairApplyChangeKinds.None;
        foreach (var change in changes.EnumerateInOrder())
        {
            PairApplyChangeSet.AccumulateChangeKinds(ref changeKinds, change);
        }

        return changeKinds;
    }

    public static bool RequiresFullyLoadedTarget(this PairApplyChangeSet changeSet)
    {
        foreach (var entry in changeSet.UpdatedData)
        {
            if (entry.Changes.RequiresFullyLoadedTarget())
            {
                return true;
            }
        }

        return false;
    }

    public static OrderedEnumerable EnumerateInOrder(this PairApplyObjectChanges changes)
    {
        return new OrderedEnumerable(changes);
    }

    public static CustomizationOrderedEnumerable EnumerateCustomizationChangesInOrder(this PairApplyObjectChanges changes)
    {
        return new CustomizationOrderedEnumerable(changes & CustomizationStageMask);
    }

    internal readonly struct OrderedEnumerable
    {
        private readonly PairApplyObjectChanges _changes;

        public OrderedEnumerable(PairApplyObjectChanges changes)
        {
            _changes = changes;
        }

        public Enumerator GetEnumerator() => new(_changes);
    }

    internal readonly struct CustomizationOrderedEnumerable
    {
        private readonly PairApplyObjectChanges _changes;

        public CustomizationOrderedEnumerable(PairApplyObjectChanges changes)
        {
            _changes = changes;
        }

        public Enumerator GetEnumerator() => new(_changes);
    }

    internal struct Enumerator
    {
        private readonly PairApplyObjectChanges _changes;
        private int _index;

        public Enumerator(PairApplyObjectChanges changes)
        {
            _changes = changes;
            _index = 0;
            Current = default;
        }

        public PlayerChanges Current { get; private set; }

        public bool MoveNext()
        {
            while (_index < OrderedPlayerChanges.Length)
            {
                var change = OrderedPlayerChanges[_index++];
                if (!_changes.Has(change))
                {
                    continue;
                }

                Current = change;
                return true;
            }

            return false;
        }
    }
}
