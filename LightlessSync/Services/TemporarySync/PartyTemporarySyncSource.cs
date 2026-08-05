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
    private readonly PartyRosterTransitionPolicy _transitionPolicy;

    private ulong[] _lastContentIds = [];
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
        _transitionPolicy = new(IsInDuty());

        _clientState.ZoneInit += OnZoneInitialized;
        _clientState.InstanceChanged += OnInstanceChanged;
        _clientState.Logout += OnLogout;
    }

    public event Action<ITemporarySyncSource>? ObservationChanged;

    public TemporarySyncSource Source => TemporarySyncSource.Party;
    public bool IsEnabled => _configService.Current.PartySyncEnabled;

    public TemporarySyncObservation Capture()
    {
        Span<ulong> contentIds = stackalloc ulong[PartyRosterLayout.MaxMemberCapacity];
        if (!_rosterReader.TryCapture(contentIds, out int count, out PartyRosterIdentity identity))
        {
            return TemporarySyncObservation.Unavailable;
        }

        ReadOnlySpan<ulong> peers = contentIds[..count];
        if (!_transitionPolicy.Accept(identity, peers))
        {
            return TemporarySyncObservation.Unavailable;
        }

        if (!peers.SequenceEqual(_lastContentIds))
        {
            _lastContentIds = peers.ToArray();
            _lastHashedCids = _lastContentIds
                .Select(static contentId => contentId.ToString().GetHash256())
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        return TemporarySyncObservation.Ready(_lastHashedCids);
    }

    public void ResetSession()
    {
        _lastContentIds = [];
        _lastHashedCids = [];
    }

    private void OnZoneInitialized(ZoneInitEventArgs eventArgs)
    {
        bool isInDuty = eventArgs.ContentFinderCondition.RowId != 0;
        _transitionPolicy.OnZoneChanged(isInDuty);
        SignalObservationChanged();
    }

    private void OnInstanceChanged(uint _)
        => SignalObservationChanged();

    private void OnLogout(int _, int __)
    {
        ResetSession();
        _transitionPolicy.Reset();
    }

    private void SignalObservationChanged()
        => ObservationChanged?.Invoke(this);

    private bool IsInDuty()
        => _clientState.IsPvPExcludingDen
            || _condition[ConditionFlag.BoundByDuty]
            || _condition[ConditionFlag.BoundByDuty56]
            || _condition[ConditionFlag.BoundByDuty95];

    public void Dispose()
    {
        _clientState.ZoneInit -= OnZoneInitialized;
        _clientState.InstanceChanged -= OnInstanceChanged;
        _clientState.Logout -= OnLogout;
    }
}
