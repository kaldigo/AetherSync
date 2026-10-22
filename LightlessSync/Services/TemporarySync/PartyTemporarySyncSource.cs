using Dalamud.Game.ClientState;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;

namespace LightlessSync.Services.TemporarySync;

internal sealed class PartyTemporarySyncSource : ITemporarySyncSource, IDisposable
{
    private readonly LightlessConfigService       _configService;
    private readonly IPartyRosterReader           _rosterReader;
    private readonly IClientState                 _clientState;
    private readonly ICondition                   _condition;
    private PartyRosterTransitionPolicy? _transitionPolicy;

    private ulong[] _lastContentIds = []; // used to avoid re-hashing CIDs if they haven't changed
    private string[] _lastHashedCids = [];

    public PartyTemporarySyncSource(
        LightlessConfigService configService,
        IPartyRosterReader rosterReader,
        IClientState clientState,
        ICondition condition)
    {
        _configService    = configService;
        _rosterReader     = rosterReader;
        _clientState      = clientState;
        _condition        = condition;
        _clientState.ZoneInit += OnZoneInitialized;
        _clientState.Logout += OnLogout;
    }

    public TemporarySyncSource Source => TemporarySyncSource.Party;

    public TemporarySyncObservation Capture()
    {
        if (!_configService.Current.PartySyncEnabled)
            return TemporarySyncObservation.Disabled;

        var transitionPolicy = _transitionPolicy ??= new(IsInDuty());
        Span<ulong> contentIds = stackalloc ulong[PartyRosterLayout.MaxMemberCapacity];
        if (!_rosterReader.TryCapture(contentIds, out int count, out PartyRosterIdentity identity))
        {
            return TemporarySyncObservation.Unavailable;
        }

        ReadOnlySpan<ulong> peers = contentIds[..count];
        if (!transitionPolicy.Accept(identity, peers))
        {
            return TemporarySyncObservation.Unavailable;
        }

        if (peers.SequenceEqual(_lastContentIds)) // skip re-hashing if they haven't changed
        {
            return TemporarySyncObservation.Ready(_lastHashedCids);
        }

        _lastContentIds = peers.ToArray();
        _lastHashedCids = _lastContentIds
            .Select(static contentId => contentId.ToString().GetHash256())
            .Order(StringComparer.Ordinal)
            .ToArray();

        return TemporarySyncObservation.Ready(_lastHashedCids);
    }

    private void Reset()
    {
        _lastContentIds = [];
        _lastHashedCids = [];
    }

    private void OnZoneInitialized(ZoneInitEventArgs eventArgs)
    {
        bool isInDuty = eventArgs.ContentFinderCondition.RowId != 0;
        _transitionPolicy?.OnZoneChanged(isInDuty);
    }

    private void OnLogout(int _, int __)
    {
        Reset();
        _transitionPolicy = null;
    }

    private bool IsInDuty()
        => _clientState.IsPvPExcludingDen
            || _condition[ConditionFlag.BoundByDuty]
            || _condition[ConditionFlag.BoundByDuty56]
            || _condition[ConditionFlag.BoundByDuty95];

    public void Dispose()
    {
        _clientState.ZoneInit -= OnZoneInitialized;
        _clientState.Logout -= OnLogout;
    }
}
