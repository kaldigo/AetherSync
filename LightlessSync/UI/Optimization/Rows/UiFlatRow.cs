using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace LightlessSync.UI.Optimization.Rows;

internal readonly record struct UiFlatRowOptions(float RowHeight, float RowWidth, float Stride)
{
    public float Indent { get; init; }
    public bool DrawSeparator { get; init; }
    public float SeparatorIndent { get; init; }
    public float SeparatorOffsetY { get; init; }
    public uint? SeparatorColor { get; init; }

    public static UiFlatRowOptions Current(float rowHeight, float stride)
        => new(
            MathF.Max(1f, rowHeight),
            MathF.Max(1f, UiSharedService.GetWindowContentRegionWidth() - ImGui.GetCursorPosX()),
            MathF.Max(1f, stride));
}

internal readonly record struct UiFlatRowFrame(string Id, Vector2 Min, Vector2 Max, Vector2 NextCursor, bool Hovered);

internal static class UiFlatRow
{
    public static UiFlatRowFrame Begin(string id, UiFlatRowOptions options)
        => Begin(id, options, ImGui.IsWindowHovered());

    public static UiFlatRowFrame Begin(string id, UiFlatRowOptions options, bool windowHovered)
    {
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(options.RowWidth, options.RowHeight);
        var frame = new UiFlatRowFrame(
            id,
            min,
            max,
            min with { Y = min.Y + options.Stride },
            windowHovered && ImGui.IsMouseHoveringRect(min, max));

        if (options.DrawSeparator)
        {
            var separatorY = max.Y + options.SeparatorOffsetY;
            ImGui.GetWindowDrawList().AddLine(
                new Vector2(min.X + options.SeparatorIndent, separatorY),
                new Vector2(min.X + options.RowWidth, separatorY),
                options.SeparatorColor ?? ImGui.GetColorU32(ImGuiCol.Separator));
        }

        ImGui.SetCursorScreenPos(new Vector2(min.X + options.Indent, min.Y));
        return frame;
    }

    public static void End(UiFlatRowFrame frame)
        => ImGui.SetCursorScreenPos(frame.NextCursor);

    public static bool IsMiddleClicked(UiFlatRowFrame frame, bool suppressRowClick)
        => frame.Hovered
            && !suppressRowClick
            && !ImGui.IsAnyItemActive()
            && ImGui.IsMouseClicked(ImGuiMouseButton.Middle);

    public static bool LastItemUsesInput(ImGuiHoveredFlags hoverFlags)
        => ImGui.IsItemActive() || ImGui.IsItemHovered(hoverFlags);

    public static void SuppressLastItemInput(ref bool suppressRowClick, ImGuiHoveredFlags hoverFlags)
        => suppressRowClick |= LastItemUsesInput(hoverFlags);

    public static void AttachTooltip(
        UiSharedService uiSharedService,
        string id,
        UiFlatRowFrame frame,
        bool suppressRowClick,
        string text)
        => uiSharedService.AttachLightlessTextTooltip(
            id,
            frame.Hovered && !suppressRowClick,
            text,
            delaySeconds: 0.1f);
}

internal sealed class UiFlatRowClickState
{
    private string? _armedId;

    public void ResetIfIdle()
    {
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            _armedId = null;
        }
    }

    public bool End(UiFlatRowFrame frame, bool suppressRowClick)
    {
        if (frame.Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _armedId = !suppressRowClick && !ImGui.IsAnyItemActive()
                ? frame.Id
                : null;
        }

        var clicked = frame.Hovered
            && !suppressRowClick
            && string.Equals(_armedId, frame.Id, StringComparison.Ordinal)
            && ImGui.IsMouseReleased(ImGuiMouseButton.Left);
        if (clicked || (suppressRowClick && ImGui.IsMouseReleased(ImGuiMouseButton.Left)))
        {
            _armedId = null;
        }

        UiFlatRow.End(frame);
        return clicked;
    }
}
