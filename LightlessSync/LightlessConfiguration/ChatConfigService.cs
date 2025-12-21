using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.LightlessConfiguration;

public sealed class ChatConfigService : ConfigurationServiceBase<ChatConfig>
{
    public const string ConfigName = "chatconfig.json";

    public ChatConfigService(string configDir) : base(configDir)
    {
    }

    public override string ConfigurationName => ConfigName;
}
