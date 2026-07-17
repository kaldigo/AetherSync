using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.RuntimeCompatibility;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

public sealed class PairFactory
{
    private readonly PairHandlerFactory _cachedPlayerFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly LightlessMediator _lightlessMediator;
    private readonly PairRuntimeDisposalService _runtimeDisposalService;
    private readonly RuntimeCompatibilityService _runtimeCompatibility;
    private readonly ServerConfigurationManager _serverConfigurationManager;

    public PairFactory(
        ILoggerFactory loggerFactory,
        PairHandlerFactory cachedPlayerFactory,
        LightlessMediator lightlessMediator,
        PairRuntimeDisposalService runtimeDisposalService,
        RuntimeCompatibilityService runtimeCompatibility,
        ServerConfigurationManager serverConfigurationManager)
    {
        _loggerFactory = loggerFactory;
        _cachedPlayerFactory = cachedPlayerFactory;
        _lightlessMediator = lightlessMediator;
        _runtimeDisposalService = runtimeDisposalService;
        _runtimeCompatibility = runtimeCompatibility;
        _serverConfigurationManager = serverConfigurationManager;
    }

    public Pair Create(UserFullPairDto userPairDto)
    {
        return new Pair(
            _loggerFactory.CreateLogger<Pair>(),
            _loggerFactory,
            userPairDto,
            _cachedPlayerFactory,
            _lightlessMediator,
            _runtimeDisposalService,
            _runtimeCompatibility,
            _serverConfigurationManager);
    }

    public Pair Create(UserPairDto userPairDto)
    {
        return new Pair(
            _loggerFactory.CreateLogger<Pair>(),
            _loggerFactory,
            new UserFullPairDto(userPairDto.User, userPairDto.IndividualPairStatus, [], userPairDto.OwnPermissions, userPairDto.OtherPermissions),
            _cachedPlayerFactory,
            _lightlessMediator,
            _runtimeDisposalService,
            _runtimeCompatibility,
            _serverConfigurationManager);
    }
}
