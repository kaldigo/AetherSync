using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;
using System.Collections.Immutable;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using LocalFileReplacementData = LightlessSync.PlayerData.Data.LocalFileReplacementData;

namespace LightlessSync.PlayerData.Pairs;

internal sealed record PairOutboundDesiredObservation(
    CharacterSyncSnapshot Snapshot,
    ImmutableHashSet<ObjectKind> RecapturedObjectKinds);

/// <summary>
/// Stores the most recent local character capture and notifies
/// <see cref="PairOutboundDistributionCoordinator"/> when it changes.
/// <c>CacheCreationService</c> is the only writer.
/// </summary>
internal sealed class LocalCharacterDataSnapshotStore(CharacterSyncAlgebra syncAlgebra)
    : ILocalCharacterDataSnapshotProvider
{
    private readonly Lock _stateLock = new();
    private readonly Dictionary<ObjectKind, List<LocalFileReplacementData>> _observedLocalFileReplacements = [];
    private CharacterSyncSnapshot _observed = CharacterSyncAlgebra.Empty;
    private bool _hasObserved;

    internal event Action<PairOutboundDesiredObservation?>? ObservationChanged;

    public ApiCharacterData? CurrentSnapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _hasObserved ? syncAlgebra.ExportFull(_observed) : null;
            }
        }
    }

    public IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> CurrentLocalFileReplacements
    {
        get
        {
            lock (_stateLock)
            {
                return CloneLocalFileReplacements(_observedLocalFileReplacements);
            }
        }
    }

    public bool HasObserved
    {
        get
        {
            lock (_stateLock)
            {
                return _hasObserved;
            }
        }
    }

    internal CharacterSyncSnapshot CaptureObserved()
    {
        lock (_stateLock)
        {
            return _observed;
        }
    }

    internal PairOutboundDesiredObservation? CaptureObservation()
    {
        lock (_stateLock)
        {
            return _hasObserved
                ? new PairOutboundDesiredObservation(_observed, ImmutableHashSet<ObjectKind>.Empty)
                : null;
        }
    }

    internal void CommitObserved(CharacterSyncSnapshot observed,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> localFileReplacements,
        IReadOnlyCollection<ObjectKind>? recapturedObjectKinds = null)
    {
        CommitObservedCore(observed, localFileReplacements, recapturedObjectKinds);
    }

    internal void CommitObserved(CharacterSyncSnapshot observed)
    {
        CommitObservedCore(observed, null, null);
    }

    private void CommitObservedCore(CharacterSyncSnapshot observed,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>>? localFileReplacements,
        IReadOnlyCollection<ObjectKind>? recapturedObjectKinds)
    {
        PairOutboundDesiredObservation observation;
        lock (_stateLock)
        {
            _observed = observed;
            _hasObserved = true;
            if (localFileReplacements is not null)
            {
                _observedLocalFileReplacements.Clear();
                foreach (var (objectKind, replacements) in localFileReplacements)
                {
                    _observedLocalFileReplacements[objectKind] = CloneLocalFileReplacementList(replacements);
                }
            }

            observation = new PairOutboundDesiredObservation(observed,
                recapturedObjectKinds?.ToImmutableHashSet() ?? ImmutableHashSet<ObjectKind>.Empty);
        }

        ObservationChanged?.Invoke(observation);
    }

    internal void ResetRuntime()
    {
        lock (_stateLock)
        {
            _observed = CharacterSyncAlgebra.Empty;
            _hasObserved = false;
            _observedLocalFileReplacements.Clear();
        }

        ObservationChanged?.Invoke(null);
    }

    private static Dictionary<ObjectKind, List<LocalFileReplacementData>> CloneLocalFileReplacements(
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> source)
    {
        return source.ToDictionary(static entry => entry.Key,
            static entry => CloneLocalFileReplacementList(entry.Value));
    }

    private static List<LocalFileReplacementData> CloneLocalFileReplacementList(
        IEnumerable<LocalFileReplacementData> replacements)
    {
        return replacements.Select(static replacement => replacement with { GamePaths = [.. replacement.GamePaths] })
            .ToList();
    }
}
