using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI;
using System.Numerics;

namespace LightlessSync.Objects.UI.Components;

internal static class ObjectEditorCard
{
    public static void DrawCardHeader(
        string id,
        FontAwesomeIcon icon,
        string title,
        string subtitle,
        Vector4 accent,
        Action? drawActions = null,
        float actionWidth = 0f,
        bool alignTitleToFramePadding = false,
        bool wrapSubtitle = false,
        Action? drawAfterTitle = null,
        Action? drawAfterSubtitle = null)
    {
        var columnCount = drawActions is null ? 1 : 2;
        var tableFlags = drawActions is null
            ? ImGuiTableFlags.SizingStretchSame
            : ImGuiTableFlags.SizingStretchProp;
        using var table = ImRaii.Table($"##{id}", columnCount, tableFlags);
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn(drawActions is null ? "Content" : "Info", ImGuiTableColumnFlags.WidthStretch);
        if (drawActions is not null)
        {
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, actionWidth);
        }

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        DrawIconTitleBlock(
            icon,
            title,
            subtitle,
            accent,
            alignTitleToFramePadding,
            wrapSubtitle,
            drawAfterTitle,
            drawAfterSubtitle);

        if (drawActions is not null)
        {
            ImGui.TableNextColumn();
            drawActions();
        }
    }

    public static void DrawIconTitleBlock(
        FontAwesomeIcon icon,
        string title,
        string subtitle,
        Vector4 accent,
        bool alignTitleToFramePadding = false,
        bool wrapSubtitle = false,
        Action? drawAfterTitle = null,
        Action? drawAfterSubtitle = null)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, accent))
        {
            ImGui.TextUnformatted(icon.ToIconString());
        }

        ImGui.SameLine();
        using (ImRaii.Group())
        {
            if (alignTitleToFramePadding)
            {
                ImGui.AlignTextToFramePadding();
            }

            ImGui.TextUnformatted(title);
            drawAfterTitle?.Invoke();

            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                if (wrapSubtitle)
                {
                    using var wrap = ImRaiiScope.TextWrapPos();
                    ImGui.TextDisabled(subtitle);
                }
                else
                {
                    ImGui.TextDisabled(subtitle);
                }
            }

            drawAfterSubtitle?.Invoke();
        }
    }
}
