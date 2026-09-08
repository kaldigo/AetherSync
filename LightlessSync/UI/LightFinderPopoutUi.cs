using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

public sealed class LightFinderPopoutUi : WindowMediatorSubscriberBase
{
    private readonly LightFinderPanel _lightFinderPanel;
    private readonly LightlessConfigService _configService;

    public LightFinderPopoutUi(
        ILogger<LightFinderPopoutUi> logger,
        LightlessMediator mediator,
        LightFinderPanel lightFinderPanel,
        LightlessConfigService configService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Lightfinder###LightlessSyncLightfinderPopout", performanceCollectorService)
    {
        _lightFinderPanel = lightFinderPanel;
        _configService = configService;

        Size = new Vector2(380, 520) * ImGuiHelpers.GlobalScale;
        SizeCondition = ImGuiCond.FirstUseEver;

        WindowBuilder.For(this)
            .AllowPinning(allow: true)
            .AllowClickthrough(allow: false)
            .SetSizeConstraints(
                new Vector2(300f, 300f) * ImGuiHelpers.GlobalScale,
                new Vector2(700f, 1400f) * ImGuiHelpers.GlobalScale)
            .AddTitleBarButton(
                FontAwesomeIcon.ArrowRightToBracket,
                "Dock Lightfinder back into the main window",
                DockIntoCompactUi)
            .Apply();
    }

    public override void OnOpen()
        => _lightFinderPanel.Open();

    protected override void DrawInternal()
        => _lightFinderPanel.Draw();

    private void DockIntoCompactUi()
    {
        _configService.Current.LightfinderPoppedOut = false;
        _configService.Save();
        IsOpen = false;
        Mediator.Publish(new OpenCompactLightfinderPanelMessage());
    }
}
