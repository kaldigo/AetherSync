using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

public sealed class GameObjectHandlerFactory
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly LightlessMediator _lightlessMediator;
    private readonly PerformanceCollectorService _performanceCollectorService;

    public GameObjectHandlerFactory(
        ILoggerFactory loggerFactory,
        PerformanceCollectorService performanceCollectorService,
        LightlessMediator lightlessMediator,
        IServiceProvider serviceProvider)
    {
        _loggerFactory = loggerFactory;
        _performanceCollectorService = performanceCollectorService;
        _lightlessMediator = lightlessMediator;
        _serviceProvider = serviceProvider;
    }

    public GameObjectHandler CreateDeferred(ObjectKind objectKind, Func<nint> getAddressFunc, bool isPlayerRelated = false)
    {
        var dalamudUtilService = _serviceProvider.GetRequiredService<DalamudUtilService>();
        return Create(objectKind, getAddressFunc, isPlayerRelated, dalamudUtilService, initializeImmediately: false);
    }

    public Task<GameObjectHandler> CreateAsync(
        ObjectKind objectKind,
        Func<nint> getAddressFunc,
        bool isPlayerRelated = false,
        CancellationToken cancellationToken = default)
    {
        var dalamudUtilService = _serviceProvider.GetRequiredService<DalamudUtilService>();
        return dalamudUtilService.RunOnFrameworkThread(
            () => CreateOnFramework(objectKind, getAddressFunc, isPlayerRelated),
            cancellationToken);
    }

    public GameObjectHandler CreateOnFramework(ObjectKind objectKind, Func<nint> getAddressFunc, bool isPlayerRelated = false)
    {
        var dalamudUtilService = _serviceProvider.GetRequiredService<DalamudUtilService>();
        dalamudUtilService.EnsureIsOnFramework();

        return Create(objectKind, getAddressFunc, isPlayerRelated, dalamudUtilService, initializeImmediately: true);
    }

    private GameObjectHandler Create(
        ObjectKind objectKind,
        Func<nint> getAddressFunc,
        bool isPlayerRelated,
        DalamudUtilService dalamudUtilService,
        bool initializeImmediately)
    {
        return new GameObjectHandler(
            _loggerFactory.CreateLogger<GameObjectHandler>(),
            _performanceCollectorService,
            _lightlessMediator,
            dalamudUtilService,
            _serviceProvider.GetRequiredService<ActorObjectService>(),
            objectKind,
            getAddressFunc,
            isPlayerRelated,
            initializeImmediately);
    }
}
