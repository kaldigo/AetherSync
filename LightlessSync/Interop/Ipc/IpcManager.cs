using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed partial class IpcManager : DisposableMediatorSubscriberBase
{
    private bool _wasInitialized;
    private readonly PerformanceCollectorService _performanceCollector;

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

        _wasInitialized = Initialized;
        if (_wasInitialized)
        {
            Mediator.Publish(new PenumbraInitializedMessage());
        }

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
            _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate", PeriodicApiStateCheck));

        try
        {
            PeriodicApiStateCheck();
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
        var services = GetType().GetProperties()
            .Where(p => typeof(IIpcService).IsAssignableFrom(p.PropertyType))
            .Select(p => (IIpcService)p.GetValue(this)!)
            .ToList();

        return new Dictionary<string, object?>
        {
            ["initialized"] = Initialized,
            ["services"] = services.Select(s => new Dictionary<string, object?>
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
        Penumbra.CheckAPI();
        Penumbra.CheckModDirectory();
        Glamourer.CheckAPI();
        Heels.CheckAPI();
        CustomizePlus.CheckAPI();
        Honorific.CheckAPI();
        Moodles.CheckAPI();
        PetNames.CheckAPI();
        Brio.CheckAPI();

        var initialized = Initialized;
        if (initialized && !_wasInitialized)
        {
            Mediator.Publish(new PenumbraInitializedMessage());
        }

        _wasInitialized = initialized;
        Lifestream.CheckAPI();
    }
}