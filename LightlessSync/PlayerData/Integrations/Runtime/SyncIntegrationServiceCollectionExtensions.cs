using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Services;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.DependencyInjection;

namespace LightlessSync.PlayerData.Integrations;

internal static class SyncIntegrationServiceCollectionExtensions
{
    public static IServiceCollection AddSyncIntegrations(this IServiceCollection services)
    {
        services.AddSingleton<IPulsarFileTransfer, PulsarFileTransferService>();
        services.AddSingleton<IPenumbraCapture, PenumbraCapture>();
        services.AddSingleton<IPenumbraRealization, PenumbraRealization>();

        AddIntegration<GlamourerIntegration, IpcCallerGlamourer, IGlamourerCharacterIpc>(services);
        AddIntegration<CustomizePlusIntegration, IpcCallerCustomize, ICustomizePlusCharacterIpc>(services);
        AddIntegration<SimpleHeelsIntegration, IpcCallerHeels, ISimpleHeelsCharacterIpc>(services);
        AddIntegration<HonorificIntegration, IpcCallerHonorific, IHonorificCharacterIpc>(services);
        AddIntegration<MoodlesIntegration, IpcCallerMoodles, IMoodlesCharacterIpc>(services);
        AddIntegration<PetNamesIntegration, IpcCallerPetNames, IPetNamesCharacterIpc>(services);
        AddIntegration<PulsarIntegration, IpcCallerPulsar, IPulsarCharacterIpc>(services);
        AddIntegration<PenumbraIntegration>(services);

        services.AddSingleton<IntegrationRegistry>();
        services.AddSingleton<PairIntegrationApplyRunner>();
        services.AddSingleton<PairIntegrationCleanupFactory>();
        services.AddSingleton(new CharacterSyncAlgebra(IntegrationRegistry.SchemaFields));
        return services;
    }

    private static void AddIntegration<TIntegration>(IServiceCollection services)
        where TIntegration : CharacterFieldIntegration
    {
        services.AddSingleton<TIntegration>();
    }

    private static void AddIntegration<TIntegration, TCaller, TContract>(IServiceCollection services)
        where TIntegration : CharacterFieldIntegration
        where TCaller : class, IIpcService, TContract
        where TContract : class
    {
        services.AddSingleton<TCaller>();
        // Only the IPC caller is registered with IpcManager. The integration
        // also uses file and cache services, which would create a dependency
        // cycle if IpcManager tried to construct it.
        services.AddSingleton<TContract>(static provider => provider.GetRequiredService<TCaller>());
        services.AddSingleton<IIpcService>(static provider => provider.GetRequiredService<TCaller>());
        AddIntegration<TIntegration>(services);
    }
}
