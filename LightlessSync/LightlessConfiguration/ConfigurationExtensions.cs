using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.LightlessConfiguration;

public static class ConfigurationExtensions
{
    public static bool HasValidSetup(this LightlessConfig configuration)
        => !configuration.SetupPending && configuration.HasValidStorage();

    internal static bool HasConfiguredStorage(this LightlessConfig configuration)
        => configuration.AcceptedAgreement && configuration.InitialScanComplete && !string.IsNullOrEmpty(configuration.CacheFolder);

    public static bool HasValidStorage(this LightlessConfig configuration)
        => configuration.HasConfiguredStorage() && Directory.Exists(configuration.CacheFolder);
}