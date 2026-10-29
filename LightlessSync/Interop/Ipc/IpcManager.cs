using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed partial class IpcManager : DisposableMediatorSubscriberBase
{
    private static readonly TimeSpan ApiStateCheckInterval = TimeSpan.FromSeconds(10);

    private int _nextPeriodicApiStateCheckIndex;
    private bool _criticalPluginsReady;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly IIpcService[] _ipcServices;
    private readonly PeriodicIpcCheck[] _periodicApiStateChecks;
    private int _isIntonerInstalled;
    private int _intonerInstalledRefreshPending;

    public IpcManager(
        ILogger<IpcManager> logger,
        LightlessMediator mediator,
        IpcCallerPenumbra penumbraIpc,
        IpcCallerGlamourer glamourerIpc,
        IpcCallerCustomize customizeIpc,
        IpcCallerHeels heelsIpc,
        IpcCallerLivePose livePoseIpc,
        IpcCallerHonorific honorificIpc,
        IpcCallerMoodles moodlesIpc,
        IpcCallerPetNames ipcCallerPetNames,
        IpcCallerPulsar pulsarIpc,
        IpcCallerBrio ipcCallerBrio, IpcCallerLifestream ipcCallerLifestream, IEnumerable<IIpcService> ipcServices,
        IDalamudPluginInterface pluginInterface, PerformanceCollectorService performanceCollector) : base(logger, mediator)
    {
        _pluginInterface = pluginInterface;
        _performanceCollector = performanceCollector;
        CustomizePlus = customizeIpc;
        Heels = heelsIpc;
        LivePose = livePoseIpc;
        Glamourer = glamourerIpc;
        Penumbra = penumbraIpc;
        Honorific = honorificIpc;
        Moodles = moodlesIpc;
        PetNames = ipcCallerPetNames;
        Pulsar = pulsarIpc;
        Brio = ipcCallerBrio;
        Lifestream = ipcCallerLifestream;
        _ipcServices = ipcServices.ToArray();
        _periodicApiStateChecks = _ipcServices.Select(static service => new PeriodicIpcCheck(service)).ToArray();
        _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        RefreshIntonerInstalledState();

        PublishCriticalReadyIfNeeded();

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this,
            (_) => _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate", PeriodicApiStateCheck));

        ScheduleInitialPeriodicChecks();
    }

    public bool Initialized => Penumbra.APIAvailable && Glamourer.APIAvailable;

    public IpcCallerCustomize CustomizePlus { get; init; }
    public IpcCallerHonorific Honorific { get; init; }
    public IpcCallerHeels Heels { get; init; }
    public IpcCallerLivePose LivePose { get; }
    public IpcCallerGlamourer Glamourer { get; }
    public IpcCallerPenumbra Penumbra { get; }
    public IpcCallerMoodles Moodles { get; }
    public IpcCallerPetNames PetNames { get; }
    public IpcCallerPulsar Pulsar { get; }
    public IpcCallerBrio Brio { get; }
    public IpcCallerLifestream Lifestream { get; }

    internal IIpcService? FindService(string internalName)
        => _ipcServices.FirstOrDefault(service => string.Equals(
            service.Descriptor.InternalName,
            internalName,
            StringComparison.OrdinalIgnoreCase));

    internal bool IsIntonerInstalled => Volatile.Read(ref _isIntonerInstalled) != 0;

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
                    ["available"] = s.APIAvailable
                })
                .ToList()
        };
    }

    private void PeriodicApiStateCheck()
    {
        if (Interlocked.Exchange(ref _intonerInstalledRefreshPending, 0) != 0)
            RefreshIntonerInstalledState();

        var now = Environment.TickCount64;
        var check = GetNextDueApiStateCheck(now);
        if (check == null)
        {
            return;
        }

        _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate>{check.Name}", check.Check);
        check.ScheduleNext(now);
        PublishCriticalReadyIfNeeded();
    }

    private void ScheduleInitialPeriodicChecks()
    {
        var now = Environment.TickCount64;
        var staggerMs = (long)(ApiStateCheckInterval.TotalMilliseconds / _periodicApiStateChecks.Length);
        for (var i = 0; i < _periodicApiStateChecks.Length; i++)
        {
            var check = _periodicApiStateChecks[i];
            check.ScheduleNextAt(now + (long)ApiStateCheckInterval.TotalMilliseconds + (staggerMs * i));
        }
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        var affectedNames = args.AffectedInternalNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (affectedNames.Count == 0 || affectedNames.Contains("Intoner"))
            Interlocked.Exchange(ref _intonerInstalledRefreshPending, 1);

        foreach (var check in _periodicApiStateChecks)
        {
            if (affectedNames.Count == 0 || affectedNames.Contains(check.InternalName))
            {
                check.ScheduleFullCheckNow();
            }
        }
    }

    private void RefreshIntonerInstalledState()
    {
        var installed = _pluginInterface.InstalledPlugins.Any(plugin => string.Equals(
            plugin.InternalName,
            "Intoner",
            StringComparison.OrdinalIgnoreCase));
        Volatile.Write(ref _isIntonerInstalled, installed ? 1 : 0);
    }

    private PeriodicIpcCheck? GetNextDueApiStateCheck(long now)
    {
        for (var i = 0; i < _periodicApiStateChecks.Length; i++)
        {
            var index = (_nextPeriodicApiStateCheckIndex + i) % _periodicApiStateChecks.Length;
            var check = _periodicApiStateChecks[index];
            if (!check.IsDue(now))
            {
                continue;
            }

            _nextPeriodicApiStateCheckIndex = (index + 1) % _periodicApiStateChecks.Length;
            return check;
        }

        return null;
    }

    private void PublishCriticalReadyIfNeeded()
    {
        var ready = Initialized;
        if (ready && !_criticalPluginsReady)
        {
            Mediator.Publish(new CriticalPluginsReadyMessage());
        }

        _criticalPluginsReady = ready;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        }
    }

    private sealed class PeriodicIpcCheck(IIpcService service)
    {
        private long _nextDueTick;
        private int _forceFullCheck;

        public string InternalName => service.Descriptor.InternalName;
        public string Name { get; } = $"{service.Descriptor.DisplayName} API";

        public bool IsDue(long now)
        {
            return Volatile.Read(ref _forceFullCheck) != 0 || now >= _nextDueTick;
        }

        public void Check()
        {
            if (Interlocked.Exchange(ref _forceFullCheck, 0) != 0)
            {
                service.CheckAPI();
                return;
            }

            service.CheckPluginState();
        }

        public void ScheduleNext(long now)
        {
            _nextDueTick = now + (long)ApiStateCheckInterval.TotalMilliseconds;
        }

        public void ScheduleNextAt(long tick)
        {
            _nextDueTick = tick;
        }

        public void ScheduleFullCheckNow()
        {
            Interlocked.Exchange(ref _forceFullCheck, 1);
        }
    }
}
