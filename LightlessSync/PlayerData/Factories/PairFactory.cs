using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

public sealed class PairFactory
{
    private readonly PairHandlerFactory _cachedPlayerFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly LightlessMediator _lightlessMediator;
    private readonly PairRuntimeDisposalService _runtimeDisposalService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly CharacterSyncAlgebra _characterSyncAlgebra;

    internal PairFactory(
        ILoggerFactory loggerFactory,
        PairHandlerFactory cachedPlayerFactory,
        LightlessMediator lightlessMediator, PairRuntimeDisposalService runtimeDisposalService,
        ServerConfigurationManager serverConfigurationManager, CharacterSyncAlgebra characterSyncAlgebra)
    {
        _loggerFactory = loggerFactory;
        _cachedPlayerFactory = cachedPlayerFactory;
        _lightlessMediator = lightlessMediator;
        _runtimeDisposalService = runtimeDisposalService;
        _serverConfigurationManager = serverConfigurationManager;
        _characterSyncAlgebra = characterSyncAlgebra;
    }

    public Pair Create(UserFullPairDto userPairDto)
    {
        return new Pair(_loggerFactory.CreateLogger<Pair>(), userPairDto, _cachedPlayerFactory, _lightlessMediator,
            _runtimeDisposalService, _serverConfigurationManager, _characterSyncAlgebra);
    }

    public Pair Create(UserPairDto userPairDto)
    {
        return Create(new UserFullPairDto(userPairDto.User, userPairDto.IndividualPairStatus, [], userPairDto.OwnPermissions,
            userPairDto.OtherPermissions));
    }
}
