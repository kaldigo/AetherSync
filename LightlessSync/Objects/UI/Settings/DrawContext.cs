using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Runtime;

namespace LightlessSync.Objects.UI.Settings;

internal sealed class DrawContext
{
    public DrawContext(
        IObjectConfigurationService configurationService,
        IObjectHousingCullingService housingCullingService,
        IObjectHousingModePolicy housingModePolicy)
    {
        ConfigurationService = configurationService;
        HousingCullingService = housingCullingService;
        HousingModePolicy = housingModePolicy;
    }

    public IObjectConfigurationService ConfigurationService { get; }

    public IObjectHousingCullingService HousingCullingService { get; }

    public IObjectHousingModePolicy HousingModePolicy { get; }
}
