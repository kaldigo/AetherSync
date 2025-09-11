using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.LightlessConfiguration;

public class SyncshellTagConfigService : ConfigurationServiceBase<SyncshellTagStorage>
{
    public const string ConfigName = "syncshelltags.json";

    public SyncshellTagConfigService(string configDir) : base(configDir)
    {
    }

    public override string ConfigurationName => ConfigName;
}