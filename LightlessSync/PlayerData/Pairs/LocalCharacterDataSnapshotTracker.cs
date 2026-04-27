using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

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

    public CharacterData? CurrentSnapshot
    {
        get
        {
            lock (_snapshotLock)
            {
                return CurrentSnapshotUnsafe?.DeepClone();
            }
        }
        private set
        {
            lock (_snapshotLock)
            {
                CurrentSnapshotUnsafe = value;
            }
        }
    }

    private CharacterData? CurrentSnapshotUnsafe { get; set; }

    private void HandleReseed(PairOutboundLiveStateReseedMessage message)
    {
        CurrentSnapshot = message.CharacterData.DeepClone();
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
            var snapshot = CurrentSnapshotUnsafe ??= new CharacterData();
            ApplyDelta(snapshot, message.VisualDelta, message.ModDelta);
        }

        var visualStateInvalidated = message.VisualDelta.Types != PairChangeType.None;
        var fileReplacementsInvalidated = message.ModDelta.Types == PairChangeType.ModdedPaths;
        Mediator.Publish(new LocalCharacterDataSnapshotUpdatedMessage(
            GetChangedObjectKinds(message.VisualDelta, message.ModDelta),
            VisualStateInvalidated: visualStateInvalidated,
            FileReplacementsInvalidated: fileReplacementsInvalidated,
            IsReseed: false));
    }

    private static void ApplyDelta(CharacterData snapshot, PairVisualDeltaDto visualDelta, PairModDeltaDto modDelta)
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
}
