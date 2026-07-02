using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

public class GameObjectHandlerFactory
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

    public async Task<GameObjectHandler> Create(ObjectKind objectKind, Func<nint> getAddressFunc, bool isPlayerRelated = false, bool initializeImmediately = true)
    {
        var dalamudUtilService = _serviceProvider.GetRequiredService<DalamudUtilService>();
        var actorObjectService = _serviceProvider.GetRequiredService<ActorObjectService>();
        if (!initializeImmediately)
        {
            return new GameObjectHandler(
                _loggerFactory.CreateLogger<GameObjectHandler>(),
                _performanceCollectorService,
                _lightlessMediator,
                dalamudUtilService,
                actorObjectService,
                objectKind,
                getAddressFunc,
                isPlayerRelated,
                initializeImmediately);
        }

        return await dalamudUtilService.RunOnFrameworkThread(() => new GameObjectHandler(
            _loggerFactory.CreateLogger<GameObjectHandler>(),
            _performanceCollectorService,
            _lightlessMediator,
            dalamudUtilService,
            actorObjectService,
            objectKind,
            getAddressFunc,
            isPlayerRelated,
            initializeImmediately)).ConfigureAwait(false);
    }
}