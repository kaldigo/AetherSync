using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Data;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;

namespace LightlessSync.PlayerData.Pairs;

public sealed class LocalCharacterDataSnapshotTracker : DisposableMediatorSubscriberBase, ILocalCharacterDataSnapshotProvider
{
    private readonly Lock _snapshotLock = new();

    public LocalCharacterDataSnapshotTracker(ILogger<LocalCharacterDataSnapshotTracker> logger, LightlessMediator mediator)
        : base(logger, mediator)
    {
        Mediator.Subscribe<PairOutboundLiveStateReseedMessage>(this, HandleReseed);
        Mediator.Subscribe<PairOutboundLiveStateDeltaMessage>(this, HandleDelta);
    }

    public ApiCharacterData? CurrentSnapshot
    {
        get
        {
            lock (_snapshotLock)
            {
                return CurrentSnapshotUnsafe?.DeepClone();
            }
        }
    }

    public IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> CurrentLocalFileReplacements
    {
        get
        {
            lock (_snapshotLock)
            {
                return CloneLocalFileReplacements(CurrentLocalFileReplacementsUnsafe);
            }
        }
    }

    private ApiCharacterData? CurrentSnapshotUnsafe { get; set; }
    private Dictionary<ObjectKind, List<LocalFileReplacementData>> CurrentLocalFileReplacementsUnsafe { get; } = [];

    private void HandleReseed(PairOutboundLiveStateReseedMessage message)
    {
        lock (_snapshotLock)
        {
            CurrentSnapshotUnsafe = message.CharacterData.DeepClone();
            ReplaceLocalFileReplacements(CurrentLocalFileReplacementsUnsafe, message.LocalFileReplacements);
        }

        Mediator.Publish(new LocalCharacterDataSnapshotUpdatedMessage(
            message.ChangedObjectKinds,
            VisualStateInvalidated: true,
            FileReplacementsInvalidated: true,
            IsReseed: true));
    }

    private void HandleDelta(PairOutboundLiveStateDeltaMessage message)
    {
        lock (_snapshotLock)
        {
            var snapshot = CurrentSnapshotUnsafe ??= new ApiCharacterData();
            ApplyDelta(snapshot, message.VisualDelta, message.ModDelta);
            ApplyLocalFileReplacementDelta(CurrentLocalFileReplacementsUnsafe, message.LocalFileReplacements);
        }

        var visualStateInvalidated = message.VisualDelta.Types != PairChangeType.None;
        var fileReplacementsInvalidated = message.ModDelta.Types == PairChangeType.ModdedPaths;
        Mediator.Publish(new LocalCharacterDataSnapshotUpdatedMessage(
            GetChangedObjectKinds(message.VisualDelta, message.ModDelta),
            VisualStateInvalidated: visualStateInvalidated,
            FileReplacementsInvalidated: fileReplacementsInvalidated,
            IsReseed: false));
    }

    private static void ApplyDelta(ApiCharacterData snapshot, PairVisualDeltaDto visualDelta, PairModDeltaDto modDelta)
    {
        foreach (var entry in visualDelta.Entries)
        {
            switch (entry.Type)
            {
                case PairChangeType.Glamourer:
                    if (string.IsNullOrEmpty(entry.Data))
                    {
                        snapshot.GlamourerData.Remove(entry.TargetObject);
                    }
                    else
                    {
                        snapshot.GlamourerData[entry.TargetObject] = entry.Data;
                    }
                    break;
                case PairChangeType.CustomizePlus:
                    if (string.IsNullOrEmpty(entry.Data))
                    {
                        snapshot.CustomizePlusData.Remove(entry.TargetObject);
                    }
                    else
                    {
                        snapshot.CustomizePlusData[entry.TargetObject] = entry.Data;
                    }
                    break;
                case PairChangeType.Heels:
                    snapshot.HeelsData = entry.Data;
                    break;
                case PairChangeType.Honorific:
                    snapshot.HonorificData = entry.Data;
                    break;
                case PairChangeType.Moodles:
                    snapshot.MoodlesData = entry.Data;
                    break;
                case PairChangeType.PetNames:
                    snapshot.PetNamesData = entry.Data;
                    break;
                case PairChangeType.Manipulation:
                    snapshot.ManipulationData = entry.Data;
                    break;
            }
        }

        foreach (var (objectKind, replacements) in modDelta.FileReplacements)
        {
            if (replacements.Count == 0)
            {
                snapshot.FileReplacements.Remove(objectKind);
                continue;
            }

            snapshot.FileReplacements[objectKind] = replacements
                .Select(static replacement => new FileReplacementData
                {
                    Hash = replacement.Hash,
                    FileSwapPath = replacement.FileSwapPath,
                    GamePaths = [.. replacement.GamePaths],
                })
                .ToList();
        }
    }

    private static IReadOnlyCollection<ObjectKind> GetChangedObjectKinds(PairVisualDeltaDto visualDelta, PairModDeltaDto modDelta)
    {
        HashSet<ObjectKind> changedObjectKinds = [];

        foreach (var entry in visualDelta.Entries)
        {
            changedObjectKinds.Add(entry.TargetObject);
        }

        foreach (var objectKind in modDelta.FileReplacements.Keys)
        {
            changedObjectKinds.Add(objectKind);
        }

        return changedObjectKinds;
    }

    private static void ReplaceLocalFileReplacements(
        Dictionary<ObjectKind, List<LocalFileReplacementData>> target,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> source)
    {
        target.Clear();
        foreach (var (objectKind, replacements) in source)
        {
            target[objectKind] = CloneLocalFileReplacementList(replacements);
        }
    }

    private static void ApplyLocalFileReplacementDelta(
        Dictionary<ObjectKind, List<LocalFileReplacementData>> target,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> delta)
    {
        foreach (var (objectKind, replacements) in delta)
        {
            if (replacements.Count == 0)
            {
                target.Remove(objectKind);
                continue;
            }

            target[objectKind] = CloneLocalFileReplacementList(replacements);
        }
    }

    private static Dictionary<ObjectKind, List<LocalFileReplacementData>> CloneLocalFileReplacements(
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> source)
    {
        Dictionary<ObjectKind, List<LocalFileReplacementData>> clone = new(source.Count);
        foreach (var (objectKind, replacements) in source)
        {
            clone[objectKind] = CloneLocalFileReplacementList(replacements);
        }

        return clone;
    }

    private static List<LocalFileReplacementData> CloneLocalFileReplacementList(IEnumerable<LocalFileReplacementData> replacements)
        => replacements
            .Select(static replacement => replacement with { GamePaths = [.. replacement.GamePaths] })
            .ToList();
}
