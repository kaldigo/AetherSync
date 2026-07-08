using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Services;

internal readonly record struct LocalOutboundChangeBatch(
    ObjectKind[] CreateCacheKinds,
    ObjectKind[] ClearCacheKinds,
    ObjectKind[] ClassJobKinds,
    nint[] CustomizePlusAddresses,
    bool HasUnknownCustomizePlusAddress,
    nint[] GlamourerAddresses,
    bool HasMoodlesClear,
    nint[] MoodlesAddresses,
    nint[] TransientResourceAddresses,
    bool HeelsChanged,
    bool HonorificChanged,
    string HonorificTitle,
    bool PetNamesChanged,
    string PetNamesData,
    bool HasPenumbraModdedPathChange,
    bool HasPenumbraManipulationChange);

/// <summary> debounces local outbound source changes before cache refresh work runs </summary>
internal sealed class LocalOutboundChangeService : DisposableMediatorSubscriberBase
{
    private readonly CacheCreationService _cacheCreationService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly Lock _pendingLock = new();

    private readonly HashSet<ObjectKind> _createCacheKinds = [];
    private readonly HashSet<ObjectKind> _clearCacheKinds = [];
    private readonly HashSet<ObjectKind> _classJobKinds = [];
    private readonly HashSet<nint> _customizePlusAddresses = [];
    private readonly HashSet<nint> _glamourerAddresses = [];
    private readonly HashSet<nint> _moodlesAddresses = [];
    private readonly HashSet<nint> _transientResourceAddresses = [];

    private PairChangeType _pendingTypes;
    private DateTimeOffset? _debounceUntil;
    private bool _hasUnknownCustomizePlusAddress;
    private bool _heelsChanged;
    private bool _honorificChanged;
    private string _honorificTitle = string.Empty;
    private bool _hasMoodlesClear;
    private bool _petNamesChanged;
    private string _petNamesData = string.Empty;
    private bool _hasPenumbraModdedPathChange;
    private bool _hasPenumbraManipulationChange;
    private bool _isZoning;
    private bool _haltCharaDataCreation;
    private int _frameworkUpdateSubscribed;

    internal LocalOutboundChangeService(
        ILogger<LocalOutboundChangeService> logger,
        LightlessMediator mediator,
        CacheCreationService cacheCreationService,
        DalamudUtilService dalamudUtil) : base(logger, mediator)
    {
        _cacheCreationService = cacheCreationService;
        _dalamudUtil = dalamudUtil;

        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => HandleZoneSwitchStart());
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => HandleZoneSwitchEnd());
        Mediator.Subscribe<HaltCharaDataCreation>(this, msg => HandleHaltCharaDataCreation(msg.Resume));
        Mediator.Subscribe<CreateCacheForObjectMessage>(this, msg => QueueCreateCache(msg.ObjectToCreateFor.ObjectKind));
        Mediator.Subscribe<ClassJobChangedMessage>(this, msg => QueueClassJobChanged(msg.GameObjectHandler.ObjectKind));
        Mediator.Subscribe<ClearCacheForObjectMessage>(this, msg => QueueClearCache(msg.ObjectToCreateFor.ObjectKind));
        Mediator.Subscribe<CustomizePlusMessage>(this, msg => QueueCustomizePlus(msg.Address));
        Mediator.Subscribe<HeelsOffsetMessage>(this, _ => QueueHeelsChanged());
        Mediator.Subscribe<GlamourerChangedMessage>(this, msg => QueueGlamourer(msg.Address));
        Mediator.Subscribe<HonorificMessage>(this, msg => QueueHonorific(msg.NewHonorificTitle));
        Mediator.Subscribe<MoodlesMessage>(this, msg => QueueMoodles(msg.Address));
        Mediator.Subscribe<MoodlesClearMessage>(this, _ => QueueMoodlesClear());
        Mediator.Subscribe<MoodlesReadyMessage>(this, _ => QueueMoodlesReadyRefresh());
        Mediator.Subscribe<PetNamesMessage>(this, msg => QueuePetNames(msg.PetNicknamesData));
        Mediator.Subscribe<TransientResourceChangedMessage>(this, msg => QueueTransientResource(msg.Address));
        Mediator.Subscribe<PenumbraModSettingChangedMessage>(this, msg => QueuePenumbraModSettingChange(msg.Change));
        Mediator.Subscribe<LocalModdedPathRefreshRequestedMessage>(this, _ => QueuePenumbraModdedPathRefresh());
    }

    internal bool HasPendingSourceChanges
    {
        get
        {
            lock (_pendingLock)
            {
                return _pendingTypes != PairChangeType.None;
            }
        }
    }

    private void HandleZoneSwitchStart()
    {
        _isZoning = true;
        StopFrameworkUpdateProcessing();
        _cacheCreationService.HandleZoneSwitchStart();
    }

    private void HandleZoneSwitchEnd()
    {
        _isZoning = false;
        _cacheCreationService.HandleZoneSwitchEnd();
        if (HasPendingChanges())
        {
            RequestFrameworkUpdateProcessing();
        }
    }

    private void HandleHaltCharaDataCreation(bool resume)
    {
        _haltCharaDataCreation = !resume;
        _cacheCreationService.HandleHaltCharaDataCreation(resume);
        if (_haltCharaDataCreation)
        {
            StopFrameworkUpdateProcessing();
        }
        else if (HasPendingChanges())
        {
            RequestFrameworkUpdateProcessing();
        }
    }

    private void QueueCreateCache(ObjectKind objectKind)
        => QueueObjectKindChange(_createCacheKinds, objectKind, PairChangeType.ModdedPaths);

    private void QueueClassJobChanged(ObjectKind objectKind)
        => QueueObjectKindChange(_classJobKinds, objectKind, PairChangeType.ModdedPaths);

    private void QueueClearCache(ObjectKind objectKind)
        => QueueObjectKindChange(_clearCacheKinds, objectKind, PairChangeType.ModdedPaths);

    private void QueueCustomizePlus(nint? address)
    {
        lock (_pendingLock)
        {
            if (address is null)
            {
                _hasUnknownCustomizePlusAddress = true;
                _customizePlusAddresses.Clear();
            }
            else if (!_hasUnknownCustomizePlusAddress)
            {
                _customizePlusAddresses.Add(address.Value);
            }

            RefreshDebounceLocked(PairChangeType.CustomizePlus);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueHeelsChanged()
        => QueueSharedFlagChange(ref _heelsChanged, PairChangeType.Heels);

    private void QueueGlamourer(nint address)
        => QueueAddressChange(_glamourerAddresses, address, PairChangeType.Glamourer);

    private void QueueHonorific(string newHonorificTitle)
    {
        lock (_pendingLock)
        {
            _honorificChanged = true;
            _honorificTitle = newHonorificTitle;
            RefreshDebounceLocked(PairChangeType.Honorific);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueMoodles(nint address)
    {
        lock (_pendingLock)
        {
            if (!_hasMoodlesClear)
            {
                _moodlesAddresses.Add(address);
            }

            RefreshDebounceLocked(PairChangeType.Moodles);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueMoodlesClear()
    {
        lock (_pendingLock)
        {
            _hasMoodlesClear = true;
            _moodlesAddresses.Clear();
            RefreshDebounceLocked(PairChangeType.Moodles);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueMoodlesReadyRefresh()
    {
        lock (_pendingLock)
        {
            _hasMoodlesClear = false;
            _moodlesAddresses.Clear();
            _moodlesAddresses.Add(nint.Zero);
            RefreshDebounceLocked(PairChangeType.Moodles);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueuePetNames(string petNamesData)
    {
        lock (_pendingLock)
        {
            _petNamesChanged = true;
            _petNamesData = petNamesData;
            RefreshDebounceLocked(PairChangeType.PetNames);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueTransientResource(nint address)
        => QueueAddressChange(_transientResourceAddresses, address, PairChangeType.ModdedPaths);

    private void QueuePenumbraModSettingChange(ModSettingChange change)
    {
        if (!PenumbraModSettingRules.RequiresOutboundFragmentRefresh(change))
        {
            return;
        }

        lock (_pendingLock)
        {
            if (PenumbraModSettingRules.RequiresOutboundModdedPathRefresh(change))
            {
                QueuePenumbraModdedPathRefreshLocked();
            }

            if (PenumbraModSettingRules.RequiresOutboundManipulationRefresh(change))
            {
                _hasPenumbraManipulationChange = true;
                RefreshDebounceLocked(PairChangeType.Manipulation);
            }
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueuePenumbraModdedPathRefresh()
    {
        lock (_pendingLock)
        {
            QueuePenumbraModdedPathRefreshLocked();
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueuePenumbraModdedPathRefreshLocked()
    {
        _hasPenumbraModdedPathChange = true;
        RefreshDebounceLocked(PairChangeType.ModdedPaths);
    }

    private void HandleFrameworkUpdate()
    {
        if (!_isZoning && !_haltCharaDataCreation && _dalamudUtil.GetIsPlayerPresent())
        {
            if (!TryFlushPendingChanges())
            {
                StopFrameworkUpdateProcessing();
            }
        }
        else if (!HasPendingChanges())
        {
            StopFrameworkUpdateProcessing();
        }
    }

    private bool TryFlushPendingChanges()
    {
        LocalOutboundChangeBatch? pendingChanges = null;
        var now = DateTimeOffset.UtcNow;
        lock (_pendingLock)
        {
            if (_pendingTypes == PairChangeType.None || _debounceUntil is not { } debounceUntil || debounceUntil > now)
            {
                return _pendingTypes != PairChangeType.None;
            }

            pendingChanges = new LocalOutboundChangeBatch(
                [.. _createCacheKinds],
                [.. _clearCacheKinds],
                [.. _classJobKinds],
                [.. _customizePlusAddresses],
                _hasUnknownCustomizePlusAddress,
                [.. _glamourerAddresses],
                _hasMoodlesClear,
                [.. _moodlesAddresses],
                [.. _transientResourceAddresses],
                _heelsChanged,
                _honorificChanged,
                _honorificTitle,
                _petNamesChanged,
                _petNamesData,
                _hasPenumbraModdedPathChange,
                _hasPenumbraManipulationChange);

            ClearPendingChangesLocked();
        }

        _cacheCreationService.HandleLocalOutboundChangeBatch(pendingChanges.Value);
        return HasPendingChanges();
    }

    private void QueueObjectKindChange(HashSet<ObjectKind> kinds, ObjectKind objectKind, PairChangeType pendingType)
    {
        lock (_pendingLock)
        {
            kinds.Add(objectKind);
            RefreshDebounceLocked(pendingType);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueAddressChange(HashSet<nint> addresses, nint address, PairChangeType pendingType)
    {
        lock (_pendingLock)
        {
            addresses.Add(address);
            RefreshDebounceLocked(pendingType);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void QueueSharedFlagChange(ref bool flag, PairChangeType pendingType)
    {
        lock (_pendingLock)
        {
            flag = true;
            RefreshDebounceLocked(pendingType);
        }

        RequestFrameworkUpdateProcessing();
    }

    private void RefreshDebounceLocked(PairChangeType pendingType)
    {
        _pendingTypes |= pendingType;
        _debounceUntil = DateTimeOffset.UtcNow.Add(PairChangeDebounceRules.ResolveLocalOutboundRefreshDelay(_pendingTypes));
    }

    private void ClearPendingChangesLocked()
    {
        _createCacheKinds.Clear();
        _clearCacheKinds.Clear();
        _classJobKinds.Clear();
        _customizePlusAddresses.Clear();
        _glamourerAddresses.Clear();
        _moodlesAddresses.Clear();
        _transientResourceAddresses.Clear();
        _pendingTypes = PairChangeType.None;
        _debounceUntil = null;
        _hasUnknownCustomizePlusAddress = false;
        _heelsChanged = false;
        _honorificChanged = false;
        _honorificTitle = string.Empty;
        _hasMoodlesClear = false;
        _petNamesChanged = false;
        _petNamesData = string.Empty;
        _hasPenumbraModdedPathChange = false;
        _hasPenumbraManipulationChange = false;
    }

    private bool HasPendingChanges()
        => HasPendingSourceChanges;

    private void RequestFrameworkUpdateProcessing()
    {
        if (_isZoning || _haltCharaDataCreation || !HasPendingChanges() || Interlocked.Exchange(ref _frameworkUpdateSubscribed, 1) != 0)
        {
            return;
        }

        Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => HandleFrameworkUpdate());
    }

    private void StopFrameworkUpdateProcessing()
    {
        if (Interlocked.Exchange(ref _frameworkUpdateSubscribed, 0) == 0)
        {
            return;
        }

        Mediator.Unsubscribe<FrameworkUpdateMessage>(this);
    }
}
