using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed partial class IpcManager : DisposableMediatorSubscriberBase
{
    private static readonly TimeSpan ApiStateCheckInterval = TimeSpan.FromSeconds(10);

    private bool _wasInitialized;
    private int _nextPeriodicApiStateCheckIndex;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly IIpcService[] _ipcServices;
    private readonly PeriodicIpcCheck[] _periodicApiStateChecks;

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
        IpcCallerBrio ipcCallerBrio,
        IpcCallerLifestream ipcCallerLifestream,
        IDalamudPluginInterface pluginInterface,
        PerformanceCollectorService performanceCollector) : base(logger, mediator)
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
        Brio = ipcCallerBrio;
        Lifestream = ipcCallerLifestream;
        _ipcServices =
        [
            Penumbra,
            Glamourer,
            Heels,
            LivePose,
            CustomizePlus,
            Honorific,
            Moodles,
            PetNames,
            Brio,
            Lifestream,
        ];
        _periodicApiStateChecks = _ipcServices.Select(static service => new PeriodicIpcCheck(service)).ToArray();
        _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;

        _wasInitialized = Initialized;
        if (_wasInitialized)
        {
            Mediator.Publish(new PenumbraInitializedMessage());
        }

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
            _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate", PeriodicApiStateCheck));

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
        var now = Environment.TickCount64;
        var check = GetNextDueApiStateCheck(now);
        if (check == null)
        {
            return;
        }

        _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate>{check.Name}", check.Check);
        check.ScheduleNext(now);
        PublishInitializedIfNeeded();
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
        foreach (var check in _periodicApiStateChecks)
        {
            if (affectedNames.Count == 0 || affectedNames.Contains(check.InternalName))
            {
                check.ScheduleFullCheckNow();
            }
        }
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

    private void PublishInitializedIfNeeded()
    {
        var initialized = Initialized;
        if (initialized && !_wasInitialized)
        {
            Mediator.Publish(new PenumbraInitializedMessage());
        }

        _wasInitialized = initialized;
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
        private bool _forceFullCheck;

        public string InternalName => service.Descriptor.InternalName;
        public string Name { get; } = $"{service.Descriptor.DisplayName} API";

        public bool IsDue(long now)
            => now >= _nextDueTick;

        public void Check()
        {
            if (_forceFullCheck)
            {
                _forceFullCheck = false;
                service.CheckAPI();
                return;
            }

            service.CheckPluginState();
        }

        public void ScheduleNext(long now)
            => _nextDueTick = now + (long)ApiStateCheckInterval.TotalMilliseconds;

        public void ScheduleNextAt(long tick)
            => _nextDueTick = tick;

        public void ScheduleFullCheckNow()
        {
            _forceFullCheck = true;
            _nextDueTick = Environment.TickCount64;
        }

    }
}
