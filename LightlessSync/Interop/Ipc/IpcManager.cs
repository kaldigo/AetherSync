using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed partial class IpcManager : DisposableMediatorSubscriberBase
{
    private bool _wasInitialized;
    private int _nextPeriodicApiStateCheckIndex;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly IIpcService[] _ipcServices;
    private readonly Action[] _periodicApiStateChecks;

    public IpcManager(ILogger<IpcManager> logger, LightlessMediator mediator,
        IpcCallerPenumbra penumbraIpc, IpcCallerGlamourer glamourerIpc, IpcCallerCustomize customizeIpc, IpcCallerHeels heelsIpc,
        IpcCallerHonorific honorificIpc, IpcCallerMoodles moodlesIpc, IpcCallerPetNames ipcCallerPetNames, IpcCallerBrio ipcCallerBrio,
        IpcCallerLifestream ipcCallerLifestream, PerformanceCollectorService performanceCollector) : base(logger, mediator)
    {
        _performanceCollector = performanceCollector;
        CustomizePlus = customizeIpc;
        Heels = heelsIpc;
        Glamourer = glamourerIpc;
        Penumbra = penumbraIpc;
        Honorific = honorificIpc;
        Moodles = moodlesIpc;
        PetNames = ipcCallerPetNames;
        Brio = ipcCallerBrio;
        Lifestream = ipcCallerLifestream;
        _ipcServices =
        [
            Penumbra,
            Glamourer,
            Heels,
            CustomizePlus,
            Honorific,
            Moodles,
            PetNames,
            Brio,
            Lifestream,
        ];
        _periodicApiStateChecks =
        [
            Penumbra.CheckAPI,
            Penumbra.CheckModDirectory,
            Glamourer.CheckAPI,
            Heels.CheckAPI,
            CustomizePlus.CheckAPI,
            Honorific.CheckAPI,
            Moodles.CheckAPI,
            PetNames.CheckAPI,
            Brio.CheckAPI,
            Lifestream.CheckAPI,
        ];

        _wasInitialized = Initialized;
        if (_wasInitialized)
        {
            Mediator.Publish(new PenumbraInitializedMessage());
        }

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
            _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate", PeriodicApiStateCheck));

        try
        {
            RunFullApiStateCheck();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check for some IPC, plugin not installed?");
        }
    }

    public bool Initialized => Penumbra.APIAvailable && Glamourer.APIAvailable;

    public IpcCallerCustomize CustomizePlus { get; init; }
    public IpcCallerHonorific Honorific { get; init; }
    public IpcCallerHeels Heels { get; init; }
    public IpcCallerGlamourer Glamourer { get; }
    public IpcCallerPenumbra Penumbra { get; }
    public IpcCallerMoodles Moodles { get; }
    public IpcCallerPetNames PetNames { get; }
    public IpcCallerBrio Brio { get; }
    public IpcCallerLifestream Lifestream { get; }

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        return new Dictionary<string, object?>
        {
            ["initialized"] = Initialized,
            ["services"] = _ipcServices.Select(s => new Dictionary<string, object?>
            {
                ["name"] = s.Descriptor.DisplayName,
                ["minimumVersion"] = s.Descriptor.MinimumVersion.ToString(),
                ["state"] = s.State.ToString(),
                ["available"] = s.APIAvailable,
            }).ToList(),
        };
    }

    private void PeriodicApiStateCheck()
    {
        var check = _periodicApiStateChecks[_nextPeriodicApiStateCheckIndex];
        _nextPeriodicApiStateCheckIndex = (_nextPeriodicApiStateCheckIndex + 1) % _periodicApiStateChecks.Length;

        check();
        PublishInitializedIfNeeded();
    }

    private void RunFullApiStateCheck()
    {
        foreach (var check in _periodicApiStateChecks)
        {
            check();
        }

        PublishInitializedIfNeeded();
    }

    private void PublishInitializedIfNeeded()
    {
        var initialized = Initialized;
        if (initialized && !_wasInitialized)
        {
            Mediator.Publish(new PenumbraInitializedMessage());
        }

        _wasInitialized = initialized;
    }
}