using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Objects.Collections;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal sealed partial class EditorWindow
{
    private bool DrawObjectCollectionModSettingsPanel(ObjectCollectionSnapshot collection, ObjectCollectionModSettings entry, int index)
    {
        ObjectCollectionModSettingsView settingsView = _objectModDataSource.GetModSettings(entry);
        var lineAccent = entry.Enabled ? EditorColors.LightlessPurple : EditorColors.LightlessGrey;
        var lineColor = lineAccent with { W = entry.Enabled ? 0.58f : 0.32f };
        var lineX = ImGui.GetCursorScreenPos().X + Scaled(18f);
        var drawList = ImGui.GetWindowDrawList();
        float? lineStartY = null;
        var lineEndY = 0f;

        var childInset = Scaled(30f);
        var rightInset = Scaled(5f);
        using var indent = ImRaii.PushStyle(ImGuiStyleVar.IndentSpacing, childInset);
        ImGui.Indent(childInset);

        try
        {
            if (settingsView.ResolveState != ObjectCollectionResolveState.Ready)
            {
                DrawObjectCollectionMutedText(settingsView.StatusText, topSpacing: 1f);
                return false;
            }

            if (settingsView.Groups.Count == 0)
            {
                DrawObjectCollectionMutedText("No editable settings for this mod.", topSpacing: 1f);
                return false;
            }

            for (var groupIndex = 0; groupIndex < settingsView.Groups.Count; ++groupIndex)
            {
                ObjectCollectionModSettingsGroup group = settingsView.Groups[groupIndex];
                var groupStart = ImGui.GetCursorScreenPos();
                if (DrawObjectCollectionModSettingsGroup(collection, index, group, entry.Enabled, rightInset))
                {
                    return true;
                }

                var groupEnd = ImGui.GetCursorScreenPos();
                var centerY = groupStart.Y + ((groupEnd.Y - groupStart.Y) * 0.5f);
                lineStartY ??= groupStart.Y;
                lineEndY = centerY;
                drawList.AddLine(
                    new Vector2(lineX, centerY),
                    new Vector2(lineX + Scaled(8f), centerY),
                    ImGui.GetColorU32(lineColor),
                    Scaled(1f));

                if (groupIndex + 1 < settingsView.Groups.Count)
                {
                    ImGui.Dummy(new Vector2(0f, Scaled(5f)));
                }
            }
        }
        finally
        {
            ImGui.Unindent(childInset);
        }

        if (lineStartY.HasValue)
        {
            drawList.AddLine(
                new Vector2(lineX, lineStartY.Value),
                new Vector2(lineX, lineEndY),
                ImGui.GetColorU32(lineColor),
                Scaled(1f));
        }

        return false;
    }

    private bool DrawObjectCollectionModSettingsGroup(
        ObjectCollectionSnapshot collection,
        int entryIndex,
        ObjectCollectionModSettingsGroup group,
        bool modEnabled,
        float rightInset)
    {
        using var id = ImRaii.PushId($"objectCollectionModSettingsGroup:{collection.Record.CollectionId}:{entryIndex}:{group.Name}");

        var start = ImGui.GetCursorScreenPos();
        var width = Positive(ImGui.GetContentRegionAvail().X - rightInset);
        var padding = ScaledVector(9f, 5f);
        var resetButtonSize = ResolveActionIconButtonEdge(FontAwesomeIcon.Undo);
        var rowHeight = MathF.Max(resetButtonSize, ImGui.GetFrameHeight()) + (padding.Y * 2f);
        var accent = ResolveObjectCollectionModSettingAccent(group.HasOverride, modEnabled);
        var labelColor = modEnabled
            ? EditorColors.Text
            : EditorColors.TextDisabled with { W = 0.78f };
        var drawList = ImGui.GetWindowDrawList();

        var rowMin = start;
        var rowMax = new Vector2(start.X + width, start.Y + rowHeight);
        drawList.AddRectFilled(
            rowMin,
            rowMax,
            ImGui.GetColorU32(EditorColors.ButtonDefault with { W = modEnabled ? 0.18f : 0.12f }),
            Scaled(6f));
        drawList.AddRect(
            rowMin,
            rowMax,
            ImGui.GetColorU32(accent with { W = ResolveObjectCollectionModSettingBorderAlpha(group.HasOverride, modEnabled) }),
            Scaled(6f));

        var resetPos = new Vector2(rowMax.X - padding.X - resetButtonSize, rowMin.Y + ((rowHeight - resetButtonSize) * 0.5f));
        var labelX = rowMin.X + padding.X;
        var controlRight = resetPos.X - Scaled(7f);
        var availableBeforeReset = MathF.Max(ResolveMinimumCardTextWidth(), controlRight - labelX);
        var labelWidth = MathF.Min(Scaled(190f), MathF.Max(Scaled(90f), availableBeforeReset * 0.34f));
        var controlX = labelX + labelWidth + Scaled(10f);
        var controlWidth = MathF.Max(Scaled(120f), controlRight - controlX);
        var labelY = rowMin.Y + ((rowHeight - ImGui.GetTextLineHeight()) * 0.5f);
        string clippedGroupName = ClipTextToWidth(group.Name, labelWidth);
        drawList.AddText(
            new Vector2(labelX, labelY),
            ImGui.GetColorU32(labelColor),
            clippedGroupName);
        if (!string.Equals(clippedGroupName, group.Name, StringComparison.Ordinal)
         && ImGui.IsMouseHoveringRect(new Vector2(labelX, rowMin.Y), new Vector2(labelX + labelWidth, rowMax.Y)))
        {
            ImGui.SetTooltip(group.Name);
        }

        ImGui.SetCursorScreenPos(new Vector2(controlX, rowMin.Y + ((rowHeight - ImGui.GetFrameHeight()) * 0.5f)));
        bool changed;
        using var controlText = ImRaii.PushColor(
            ImGuiCol.Text,
            modEnabled ? EditorColors.Text : EditorColors.TextDisabled with { W = 0.82f });
        using var checkMark = ImRaii.PushColor(
            ImGuiCol.CheckMark,
            modEnabled ? EditorColors.LightlessPurple : EditorColors.LightlessGrey);
        using var frameBg = ImRaii.PushColor(
            ImGuiCol.FrameBg,
            EditorColors.ButtonDefault with { W = modEnabled ? 0.48f : 0.24f });
        using var frameBgHovered = ImRaii.PushColor(
            ImGuiCol.FrameBgHovered,
            modEnabled ? EditorColors.ButtonDefault with { W = 0.58f } : EditorColors.LightlessGrey with { W = 0.18f });
        using var frameBgActive = ImRaii.PushColor(
            ImGuiCol.FrameBgActive,
            modEnabled ? EditorColors.ButtonDefault with { W = 0.50f } : EditorColors.LightlessGrey with { W = 0.14f });
        changed = group.Kind == ObjectCollectionModSettingsGroupKind.Single
            ? DrawObjectCollectionSingleModGroup(collection, entryIndex, group, controlWidth)
            : DrawObjectCollectionMultiModGroup(collection, entryIndex, group, controlWidth);

        if (changed)
        {
            ImGui.SetCursorScreenPos(new Vector2(start.X, rowMax.Y));
            return true;
        }

        ImGui.SetCursorScreenPos(resetPos);
        using (ImRaii.Disabled(!group.HasOverride))
        {
            if (DrawAccentIconButton(
                    "resetGroup",
                    FontAwesomeIcon.Undo,
                    group.HasOverride ? "Use default for this group" : "Using default",
                    modEnabled ? EditorColors.LightlessPurple : EditorColors.LightlessGrey,
                    resetButtonSize))
            {
                ClearObjectCollectionModGroupSelection(collection, entryIndex, group.Name);
                ImGui.SetCursorScreenPos(new Vector2(start.X, rowMax.Y));
                return true;
            }
        }

        ImGui.SetCursorScreenPos(new Vector2(start.X, rowMax.Y));
        return false;
    }

    private static Vector4 ResolveObjectCollectionModSettingAccent(bool hasOverride, bool modEnabled)
        => modEnabled
            ? hasOverride
                ? EditorColors.LightlessPurple
                : EditorColors.TextDisabled
            : EditorColors.LightlessGrey;

    private static float ResolveObjectCollectionModSettingBorderAlpha(bool hasOverride, bool modEnabled)
        => modEnabled
            ? hasOverride ? 0.46f : 0.20f
            : hasOverride ? 0.30f : 0.16f;

    private bool DrawObjectCollectionSingleModGroup(
        ObjectCollectionSnapshot collection,
        int entryIndex,
        ObjectCollectionModSettingsGroup group,
        float width)
    {
        string preview = group.Options.FirstOrDefault(static option => option.Selected).Name ?? string.Empty;
        if (preview.Length == 0)
        {
            preview = "Select option";
        }

        ImGui.SetNextItemWidth(width);
        using var combo = ImRaii.Combo("##singleOption", preview);
        if (!combo)
        {
            if (ImGui.IsItemHovered() && ImGui.CalcTextSize(preview).X > width)
            {
                ImGui.SetTooltip(preview);
            }

            return false;
        }

        for (var optionIndex = 0; optionIndex < group.Options.Count; ++optionIndex)
        {
            ObjectCollectionModSettingsOption option = group.Options[optionIndex];
            bool selected = option.Selected;
            using var optionId = ImRaii.PushId(optionIndex);
            if (ImGui.Selectable(option.Name, selected))
            {
                UpdateObjectCollectionModGroupSelection(collection, entryIndex, group.Name, [option.Name]);
                return true;
            }

            if (selected)
            {
                ImGui.SetItemDefaultFocus();
            }

            DrawObjectCollectionModOptionTooltip(option);
        }

        return false;
    }

    private bool DrawObjectCollectionMultiModGroup(
        ObjectCollectionSnapshot collection,
        int entryIndex,
        ObjectCollectionModSettingsGroup group,
        float width)
    {
        string preview = BuildObjectCollectionMultiModGroupPreview(group);
        ImGui.SetNextItemWidth(width);
        using var combo = ImRaii.Combo("##multiOptions", preview);
        if (!combo)
        {
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(BuildObjectCollectionMultiModGroupTooltip(group));
            }

            return false;
        }

        for (var optionIndex = 0; optionIndex < group.Options.Count; ++optionIndex)
        {
            ObjectCollectionModSettingsOption option = group.Options[optionIndex];
            bool selected = option.Selected;
            using var optionId = ImRaii.PushId(optionIndex);
            if (ImGui.Checkbox(option.Name, ref selected))
            {
                List<string> selectedOptions = BuildToggledObjectCollectionModOptionSelection(group, optionIndex, selected);
                UpdateObjectCollectionModGroupSelection(collection, entryIndex, group.Name, selectedOptions);
                return true;
            }

            DrawObjectCollectionModOptionTooltip(option);
        }

        return false;
    }

    private static List<string> BuildToggledObjectCollectionModOptionSelection(
        ObjectCollectionModSettingsGroup group,
        int toggledOptionIndex,
        bool toggledSelected)
    {
        List<string> selectedOptions = [];
        for (var optionIndex = 0; optionIndex < group.Options.Count; ++optionIndex)
        {
            ObjectCollectionModSettingsOption option = group.Options[optionIndex];
            bool selected = optionIndex == toggledOptionIndex
                ? toggledSelected
                : option.Selected;
            if (selected)
            {
                selectedOptions.Add(option.Name);
            }
        }

        return selectedOptions;
    }

    private static void DrawObjectCollectionModOptionTooltip(ObjectCollectionModSettingsOption option)
    {
        if (option.DefaultSelected && ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Default");
        }
    }

    private static string BuildObjectCollectionMultiModGroupPreview(ObjectCollectionModSettingsGroup group)
    {
        List<string> selectedOptions = CollectSelectedObjectCollectionModOptionNames(group);
        return selectedOptions.Count switch
        {
            0 => "None selected",
            1 => "1 selected",
            _ => $"{selectedOptions.Count} selected",
        };
    }

    private static string BuildObjectCollectionMultiModGroupTooltip(ObjectCollectionModSettingsGroup group)
    {
        List<string> selectedOptions = CollectSelectedObjectCollectionModOptionNames(group);
        if (selectedOptions.Count == 0)
        {
            return "No options selected";
        }

        return selectedOptions.Count == 1
            ? $"Selected: {selectedOptions[0]}"
            : $"Selected:\n- {string.Join("\n- ", selectedOptions)}";
    }

    private static List<string> CollectSelectedObjectCollectionModOptionNames(ObjectCollectionModSettingsGroup group)
        => group.Options
            .Where(static option => option.Selected)
            .Select(static option => option.Name)
            .ToList();

    private static string BuildObjectCollectionModOverrideLabel(int overrideCount)
        => overrideCount == 0
            ? "default settings"
            : overrideCount == 1
                ? "1 override"
                : $"{overrideCount} overrides";

    private bool IsObjectCollectionModRowExpanded(string collectionId, ObjectCollectionModSettings entry)
        => _expandedCollectionModRows.Contains(BuildObjectCollectionModRowKey(collectionId, entry));

    private void ToggleObjectCollectionModRowExpanded(string collectionId, ObjectCollectionModSettings entry)
    {
        string key = BuildObjectCollectionModRowKey(collectionId, entry);
        if (!_expandedCollectionModRows.Add(key))
        {
            _expandedCollectionModRows.Remove(key);
        }
    }

    private static string BuildObjectCollectionModRowKey(string collectionId, ObjectCollectionModSettings entry)
        => $"{ObjectCollectionKeyUtility.NormalizeCollectionId(collectionId)}:{ObjectCollectionKeyUtility.NormalizeModDirectory(entry.ModDirectory)}";

    private static bool MouseInAnyObjectCollectionModRowControl(
        Vector2 priorityMin,
        Vector2 priorityMax,
        Vector2 enabledPos,
        Vector2 removePos,
        float buttonSize)
    {
        Vector2 mousePos = ImGui.GetMousePos();
        return IsPointInsideRect(mousePos, priorityMin, priorityMax)
            || IsPointInsideRect(mousePos, enabledPos, enabledPos + new Vector2(buttonSize, buttonSize))
            || IsPointInsideRect(mousePos, removePos, removePos + new Vector2(buttonSize, buttonSize));
    }

    private static bool IsPointInsideRect(Vector2 point, Vector2 min, Vector2 max)
        => point.X >= min.X
            && point.X <= max.X
            && point.Y >= min.Y
            && point.Y <= max.Y;
}
