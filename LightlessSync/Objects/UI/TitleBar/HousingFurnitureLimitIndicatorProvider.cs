using Dalamud.Interface;
using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Runtime;
using LightlessSync.UI;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.Objects.UI.TitleBar;

internal sealed class HousingFurnitureLimitIndicatorProvider(IObjectHousingModePolicy housingModePolicy) : IEditorTitleBarIndicatorProvider
{
    public bool TryCreate(TitleBarIndicatorContext context, out TitleBarIndicator indicator)
    {
        ObjectHousingModeState state = housingModePolicy.GetState();
        if (!state.IsHousingMode)
        {
            indicator = default;
            return false;
        }

        int count = context.FurnitureCount;
        int limit = state.FurnitureLimit;
        string countText = count.ToString(CultureInfo.InvariantCulture);
        string limitText = limit.ToString(CultureInfo.InvariantCulture);
        string limitLabel = $"{countText} / {limitText}";
        indicator = new TitleBarIndicator(
            FontAwesomeIcon.Home,
            limitLabel,
            limitLabel,
            BuildTooltip(state, limitLabel),
            ResolveAccent(count, limit));
        return true;
    }

    private static string BuildTooltip(ObjectHousingModeState state, string limitLabel)
        => $"Housing Mode Furniture Limit: {limitLabel}"
           + $"{UiSharedService.TooltipSeparator}"
           + $"Mode: {FormatHousingSize(state.Size)} {FormatHousingArea(state)}";

    private static string FormatHousingSize(ObjectHousingSize size)
        => size switch
        {
            ObjectHousingSize.Apartment => "Apartment",
            ObjectHousingSize.Small     => "Small",
            ObjectHousingSize.Medium    => "Medium",
            ObjectHousingSize.Large     => "Large",
            _                           => size.ToString(),
        };

    private static string FormatHousingArea(ObjectHousingModeState state)
        => state.Size == ObjectHousingSize.Apartment
            ? "Interior"
            : state.Area switch
            {
                ObjectHousingArea.Indoor  => "Interior",
                ObjectHousingArea.Outdoor => "Exterior",
                _                         => state.Area.ToString(),
            };

    private static Vector4 ResolveAccent(int count, int limit)
    {
        if (limit <= 0 || count > limit)
        {
            return EditorColors.DimRed;
        }

        float ratio = count / (float)limit;
        if (ratio >= 1f)
        {
            return EditorColors.DimRed;
        }

        if (ratio >= 0.90f)
        {
            return EditorColors.LightlessYellow;
        }

        return EditorColors.LightlessBlue;
    }
}
