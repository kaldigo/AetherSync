using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.LightlessConfiguration;

public class PairTagConfigService : ConfigurationServiceBase<PairTagStorage>
{
    public const string ConfigName = "servertags.json";

    public PairTagConfigService(string configDir) : base(configDir)
    {
    }

    public override string ConfigurationName => ConfigName;
}