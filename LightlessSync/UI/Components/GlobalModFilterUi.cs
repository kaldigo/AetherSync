using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI.Components;

/// <summary> draws the global mod filter pop up </summary>
internal sealed class GlobalModFilterUi
{
    private readonly record struct Option(GlobalModFilter Filter, FontAwesomeIcon Icon, string Tooltip);

    private const float ButtonSize = 44f;
    private const float ButtonRounding = 6f;
    private const string Explanation =
        "Global Mod Filter\n\n"
        + "Excludes selected mod types from every synced pair before downloading or when applying them.\n"
        + "This does not change pair permissions or affect what other users receive. Existing cached files are not deleted.\n"
        + "Changing a filter redraws and reapplies currently visible pairs.";

    private static readonly Option[] Options =
    [
        new(GlobalModFilter.Sound, FontAwesomeIcon.VolumeUp, "SFX"),
        new(GlobalModFilter.Animations, FontAwesomeIcon.Running, "Animations"),
        new(GlobalModFilter.Vfx, FontAwesomeIcon.Magic, "VFX"),
        new(GlobalModFilter.Mounts, FontAwesomeIcon.Horse, "Mount mods"),
        new(GlobalModFilter.Minions, FontAwesomeIcon.Paw, "Minion mods"),
        new(GlobalModFilter.FashionAccessories, FontAwesomeIcon.Umbrella, "Fashion accessory mods"),
        new(GlobalModFilter.Pets, FontAwesomeIcon.Dog, "Pet mods"),
    ];

    private readonly UiSharedService        _uiSharedService;
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator      _mediator;

    public GlobalModFilterUi(
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        LightlessMediator mediator)
    {
        _uiSharedService = uiSharedService;
        _configService   = configService;
        _mediator        = mediator;
    }

    public bool IsActive => _configService.Current.GlobalModFilter != GlobalModFilter.None;

    public float GetPopupWindowWidth(float horizontalPadding)
        => ButtonSize * ImGuiHelpers.GlobalScale * 3f
            + ImGui.GetStyle().ItemSpacing.X * 2f
            + horizontalPadding * 2f;

    public void Draw()
    {
        var filters = _configService.Current.GlobalModFilter;
        bool changed = false;
        changed |= DrawRow(ref filters, 0);
        ImGui.Spacing();
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple").WithAlpha(0.55f));
        ImGui.Spacing();
        changed |= DrawRow(ref filters, 3);
        DrawTile(-1, FontAwesomeIcon.InfoCircle, false, Explanation, UIColors.Get("LightlessBlue"));
        ImGui.SameLine();
        changed |= DrawOption(ref filters, Options[6]);

        if (!changed)
            return;

        _configService.Current.GlobalModFilter = filters;
        _configService.Save();
        _mediator.Publish(new GlobalModFilterChangedMessage());
    }

    private bool DrawRow(ref GlobalModFilter filters, int startIndex)
    {
        bool changed = false;
        for (var offset = 0; offset < 3; offset++)
        {
            if (offset != 0)
                ImGui.SameLine();

            changed |= DrawOption(ref filters, Options[startIndex + offset]);
        }

        return changed;
    }

    private bool DrawOption(ref GlobalModFilter filters, Option option)
    {
        bool isActive = filters.HasFlag(option.Filter);
        if (!DrawTile(
                (int)option.Filter,
                option.Icon,
                isActive,
                option.Tooltip + (isActive ? " - filtering" : " - not filtering")))
        {
            return false;
        }

        filters = isActive ? filters & ~option.Filter : filters | option.Filter;
        return true;
    }

    private bool DrawTile(
        int id,
        FontAwesomeIcon icon,
        bool isActive,
        string tooltip,
        Vector4? iconColorOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(ButtonSize * scale);
        var rounding = ButtonRounding * scale;
        var iconText = _uiSharedService.GetIconText(icon);
        var iconSize = _uiSharedService.GetIconSize(icon);

        using var pushId = ImRaii.PushId(id);
        bool clicked = ImGui.InvisibleButton("##global_mod_filter", size);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var drawList = ImGui.GetWindowDrawList();

        var fillColor = isActive
            ? UIColors.Get("LightlessPurpleActive").WithAlpha(hovered ? 0.72f : 0.58f)
            : UIColors.Get("ButtonDefault").WithAlpha(hovered ? 0.42f : 0.22f);
        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);

        if (!isActive)
        {
            drawList.AddRect(
                rectMin,
                rectMax,
                ImGui.GetColorU32(ImGui.GetStyle().Colors[(int)ImGuiCol.Border] with { W = 0.45f }),
                rounding,
                ImDrawFlags.None,
                MathF.Max(1f, scale));
        }

        var iconPosition = rectMin + (size - iconSize) * 0.5f;
        var iconColor = iconColorOverride
            ?? (isActive
                ? new Vector4(1f, 1f, 1f, 1f)
                : ImGui.GetStyle().Colors[(int)ImGuiCol.Text] with { W = 0.62f });
        using (_uiSharedService.IconFont.Push())
            drawList.AddText(iconPosition, ImGui.GetColorU32(iconColor), iconText);

        if (hovered || isActive)
        {
            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
                highlightColorOverride: isActive ? UIColors.Get("LightlessPurpleActive") : UIColors.Get("LightlessPurple"));
        }

        _uiSharedService.AttachLightlessToolTip(tooltip, "global_mod_filter_tile_tooltip");
        return clicked;
    }
}
