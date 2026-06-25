using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.UI.Components;

namespace LightlessSync.Objects.UI.Settings;

internal sealed class DrawContext
{
    public DrawContext(
        IObjectConfigurationService configurationService,
        IObjectHousingCullingService housingCullingService,
        IObjectHousingModePolicy housingModePolicy,
        IEditorOverlayTarget? overlayTarget = null)
    {
        ConfigurationService = configurationService;
        HousingCullingService = housingCullingService;
        HousingModePolicy = housingModePolicy;
        OverlayTarget = overlayTarget;
    }

    public IObjectConfigurationService ConfigurationService { get; }

    public IObjectHousingCullingService HousingCullingService { get; }

    public IObjectHousingModePolicy HousingModePolicy { get; }

    public IEditorOverlayTarget? OverlayTarget { get; }
}
