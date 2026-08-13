using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private void OpenDescriptionEditor(bool isGroup)
    {
        _descriptionEditorIsGroup = isGroup;
        _descriptionEditorOpen = true;
        _descriptionCursorPos = Math.Clamp(_descriptionSelectionEnd, 0, _descriptionText.Length);
        _pendingDescriptionCursorPos = _descriptionCursorPos;
        _focusDescriptionInputNextFrame = true;
    }

    private void DrawDescriptionEditorLauncher(bool isGroup, float scale)
    {
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Edit, "Open Description Editor"))
            OpenDescriptionEditor(isGroup);
        UiSharedService.AttachToolTip("Open a resizable editor window with macro tools and live preview.");

        ImGui.SameLine(0f, 8f * scale);
        ImGui.TextDisabled("Opens in a new window.");
    }

    private void DrawDescriptionEditorWindow(
        bool isGroup,
        string windowTitle,
        string inputId,
        string previewId,
        bool useGameFont,
        string previewPlaceholder,
        bool canSave,
        string saveTooltip,
        Action onSave,
        string clearTooltip,
        Action onClear,
        float scale)
    {
        if (!_descriptionEditorOpen || _descriptionEditorIsGroup != isGroup)
            return;

        ImGui.SetNextWindowSize(new Vector2(700f, 640f) * scale, ImGuiCond.FirstUseEver);
        if (!ImGui.Begin(windowTitle, ref _descriptionEditorOpen, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            return;
        }

        DrawDescriptionHeader($"Description {_descriptionText.Length}/{MaxDescriptionLength}", disabled: false);
        DrawDescriptionMacroToolbar(scale);

        var style = ImGui.GetStyle();
        var available = ImGui.GetContentRegionAvail();
        var actionHeight = ImGui.GetFrameHeight();
        var previewLabelHeight = ImGui.GetTextLineHeight();
        var dummyHeight = 4f * scale;
        var spacing = style.ItemSpacing.Y * 5f;
        var fixedHeight = actionHeight + previewLabelHeight + (dummyHeight * 2f) + spacing;
        var remaining = MathF.Max(0f, available.Y - fixedHeight);

        var minInputHeight = 160f * scale;
        var minPreviewHeight = 120f * scale;
        var minTotal = minInputHeight + minPreviewHeight;
        if (remaining < minTotal && minTotal > 0f)
        {
            var factor = remaining / minTotal;
            minInputHeight *= factor;
            minPreviewHeight *= factor;
        }

        var inputHeight = MathF.Max(minInputHeight, remaining * 0.55f);
        var previewHeight = MathF.Max(minPreviewHeight, remaining - inputHeight);
        if (inputHeight + previewHeight > remaining)
            previewHeight = MathF.Max(0f, remaining - inputHeight);

        DrawDescriptionInput(
            inputId,
            ref _descriptionText,
            MaxDescriptionLength,
            new Vector2(-1f, inputHeight),
            useGameFont: useGameFont,
            framePadding: useGameFont ? null : new Vector2(6f, 4f) * scale);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Preview");
        DrawDescriptionPreviewCore(
            previewId,
            _descriptionText,
            previewPlaceholder,
            previewHeight,
            scale,
            useGameFont: true);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        DrawDescriptionActions(
            canSave: canSave,
            saveText: "Save Description",
            saveTooltip: saveTooltip,
            onSave: onSave,
            clearText: "Clear Description",
            clearTooltip: clearTooltip,
            onClear: onClear);

        ImGui.End();
    }

    private void DrawDescriptionMacroToolbar(float scale)
    {
        DrawMacroToolbarButton(FontAwesomeIcon.Plus, "Quick inserts", "##descQuickPopup", DrawDescriptionQuickInsertPopup);
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Images, "Insert icon macro", "##descIconPopup", () => DrawDescriptionIconPopup(scale), GetDescriptionIconPopupSize(scale));
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Palette, "Color and edge macros", "##descColorPopup", () => DrawDescriptionColorPopup(scale));
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Edit, "Style toggles", "##descStylePopup", () => DrawDescriptionStylePopup(scale));
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Link, "Insert link macro", "##descLinkPopup", () => DrawDescriptionLinkPopup(scale));
    }

    private void DrawMacroToolbarButton(FontAwesomeIcon icon, string tooltip, string popupId, Action drawPopup, Vector2? popupSize = null)
    {
        var requestedOpen = _uiSharedService.IconButton(icon);
        if (requestedOpen)
            ImGui.OpenPopup(popupId);
        UiSharedService.AttachToolTip(tooltip);

        if (popupSize.HasValue && (requestedOpen || ImGui.IsPopupOpen(popupId)))
            ImGui.SetNextWindowSize(popupSize.Value, ImGuiCond.Appearing);

        if (ImGui.BeginPopup(popupId))
        {
            drawPopup();
            ImGui.EndPopup();
        }
    }

    private void DrawDescriptionQuickInsertPopup()
    {
        if (ImGui.Selectable("Line Break (<br>)"))
        {
            TryInsertDescriptionMacro("<br>");
            ImGui.CloseCurrentPopup();
        }
        if (ImGui.Selectable("Soft Hyphen (<->)"))
        {
            TryInsertDescriptionMacro("<->");
            ImGui.CloseCurrentPopup();
        }
        if (ImGui.Selectable("Reset Color (<color(stackcolor)>)"))
        {
            TryInsertDescriptionMacro("<color(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
        if (ImGui.Selectable("Reset Edge (<edgecolor(stackcolor)>)"))
        {
            TryInsertDescriptionMacro("<edgecolor(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawDescriptionIconPopup(float scale)
    {
        ImGui.TextUnformatted("Icon");
        ImGui.SetNextItemWidth(200f * scale);
        ImGui.InputInt("##descIconId", ref _descriptionMacroIconId);
        if (_descriptionMacroIconId < 0)
            _descriptionMacroIconId = 0;
        ImGui.SameLine();
        ImGui.Checkbox("icon2", ref _descriptionMacroUseIcon2);

        if (_descriptionMacroIconId <= 0)
            ImGui.BeginDisabled();
        if (ImGui.Button("Insert"))
        {
            var macro = _descriptionMacroUseIcon2 ? $"<icon2({_descriptionMacroIconId})>" : $"<icon({_descriptionMacroIconId})>";
            TryInsertDescriptionMacro(macro);
            ImGui.CloseCurrentPopup();
        }
        if (_descriptionMacroIconId <= 0)
            ImGui.EndDisabled();

        ImGui.Separator();
        ImGui.TextUnformatted("Icon Browser");
        ImGui.SetNextItemWidth(220f * scale);
        ImGui.InputTextWithHint("##descIconFilter", "Filter by id or name", ref _descriptionMacroIconFilter, 64);

        var listHeight = 260f * scale;
        using var list = ImRaii.Child("##descIconList", new Vector2(0f, listHeight), true);
        if (list)
        {
            DrawDescriptionIconGrid(scale);
        }
    }

    private void DrawDescriptionIconGrid(float scale)
    {
        var filter = _descriptionMacroIconFilter?.Trim() ?? string.Empty;
        var filterActive = filter.Length > 0;
        var cellEdge = GetDescriptionIconCellEdge(scale);
        var cellSize = new Vector2(cellEdge, cellEdge);
        var columns = Math.Max(1, DescriptionMacroIconColumns);

        const ImGuiTableFlags tableFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoPadInnerX;
        using var table = ImRaii.Table("##descIconTable", columns, tableFlags);
        if (!table)
        {
            return;
        }

        foreach (var entry in DescriptionMacroIconEntries)
        {
            if (filterActive && !DescriptionMacroIconMatchesFilter(entry, filter))
                continue;

            ImGui.TableNextColumn();
            DrawDescriptionIconCell(entry, cellSize);
        }

    }

    private void DrawDescriptionIconCell(DescriptionMacroIconEntry entry, Vector2 cellSize)
    {
        using (ImRaii.PushId(entry.Id))
        {
            var selected = _descriptionMacroIconId == entry.Id;
            if (ImGui.Selectable("##iconCell", selected, ImGuiSelectableFlags.None, cellSize))
                _descriptionMacroIconId = entry.Id;

            var cellMin = ImGui.GetItemRectMin();
            var macro = _descriptionMacroUseIcon2 ? $"<icon2({entry.Id})>" : $"<icon({entry.Id})>";
            var font = ImGui.GetFont();
            var baseFontSize = ImGui.GetFontSize();
            var iconFontSize = MathF.Min(baseFontSize, MathF.Min(cellSize.X, cellSize.Y));
            var iconSize = new Vector2(iconFontSize, iconFontSize);
            var iconPos = cellMin + new Vector2((cellSize.X - iconSize.X) * 0.5f, (cellSize.Y - iconSize.Y) * 0.5f);
            var drawParams = new SeStringDrawParams
            {
                Font = font,
                FontSize = iconFontSize,
                Color = 0xFFFFFFFF,
                WrapWidth = float.MaxValue,
                TargetDrawList = ImGui.GetWindowDrawList(),
                ScreenOffset = iconPos
            };
            ImGuiHelpers.CompileSeStringWrapped(macro, drawParams);

            if (ImGui.IsItemHovered())
            {
                using var tooltip = ImRaii.Tooltip();
                ImGui.TextUnformatted($"{entry.Id}: {entry.Name}");
            }
        }
    }

    private static bool DescriptionMacroIconMatchesFilter(DescriptionMacroIconEntry entry, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        if (int.TryParse(filter, out var id))
            return entry.Id == id;

        return entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.Id.ToString(CultureInfo.InvariantCulture).Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static float GetDescriptionIconCellEdge(float scale)
        => MathF.Max(28f * scale, ImGui.GetTextLineHeight() + 10f * scale);

    private static Vector2 GetDescriptionIconPopupSize(float scale)
    {
        var style = ImGui.GetStyle();
        var cellEdge = GetDescriptionIconCellEdge(scale);
        var columns = Math.Max(1, DescriptionMacroIconColumns);
        var rowWidth = columns * cellEdge + Math.Max(0, columns - 1) * style.ItemSpacing.X + style.ScrollbarSize;
        var paddingX = style.WindowPadding.X;
        var width = rowWidth + paddingX * 4f;
        var height = 360f * scale;
        return new Vector2(width, height);
    }

    private static DescriptionMacroIconEntry[] BuildDescriptionMacroIconEntries()
    {
        var values = (BitmapFontIcon[])Enum.GetValues(typeof(BitmapFontIcon));
        var entries = new List<DescriptionMacroIconEntry>(values.Length);

        foreach (var value in values)
        {
            if (value == BitmapFontIcon.None)
                continue;

            var id = (int)value;
            if (id <= 0)
                continue;

            entries.Add(new DescriptionMacroIconEntry(id, value.ToString()));
        }

        entries.Sort((left, right) => left.Id.CompareTo(right.Id));
        return entries.ToArray();
    }

    private void DrawDescriptionColorPopup(float scale)
    {
        const ImGuiColorEditFlags pickerFlags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha;

        ImGui.TextUnformatted("Color");
        ImGui.SetNextItemWidth(180f * scale);
        if (ImGui.InputText("##descColor", ref _descriptionMacroColor, 16))
        {
            if (TryParseMacroColorString(_descriptionMacroColor, out var parsed))
                _descriptionMacroColorValue = parsed;
        }
        ImGui.SameLine();
        var colorValue = _descriptionMacroColorValue;
        if (ImGui.ColorEdit4("##descColorPicker", ref colorValue, pickerFlags))
        {
            colorValue.W = 1f;
            _descriptionMacroColorValue = colorValue;
            _descriptionMacroColor = FormatRgbHex(colorValue);
        }
        if (ImGui.Button("Wrap Color"))
        {
            TryInsertDescriptionMacro(BuildColorMacro(_descriptionMacroColor), "<color(stackcolor)>", wrapSelection: true);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Wraps the current selection, or inserts open/close tags with the cursor between them.");
        if (ImGui.Button("Stack Color"))
        {
            TryInsertDescriptionMacro("<color(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Reverts to the previous stacked color (like closing a nested color).");

        ImGui.TextUnformatted("Edge Color");
        ImGui.SetNextItemWidth(180f * scale);
        if (ImGui.InputText("##descEdgeColor", ref _descriptionMacroEdgeColor, 16))
        {
            if (TryParseMacroColorString(_descriptionMacroEdgeColor, out var parsed))
                _descriptionMacroEdgeColorValue = parsed;
        }
        ImGui.SameLine();
        var edgeColorValue = _descriptionMacroEdgeColorValue;
        if (ImGui.ColorEdit4("##descEdgeColorPicker", ref edgeColorValue, pickerFlags))
        {
            edgeColorValue.W = 1f;
            _descriptionMacroEdgeColorValue = edgeColorValue;
            _descriptionMacroEdgeColor = FormatRgbHex(edgeColorValue);
        }
        if (ImGui.Button("Wrap Edge"))
        {
            TryInsertDescriptionMacro(BuildEdgeColorMacro(_descriptionMacroEdgeColor), "<edgecolor(stackcolor)>", wrapSelection: true);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Wraps the current selection, or inserts open/close tags with the cursor between them.");
        if (ImGui.Button("Stack Edge"))
        {
            TryInsertDescriptionMacro("<edgecolor(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Reverts to the previous stacked edge color.");

        ImGui.Separator();
        ImGui.TextUnformatted("Palette types");
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Uses the game UI palette indices. 0 resets to default. Indices depend on UI theme.");
        ImGui.SetNextItemWidth(90f * scale);
        ImGui.InputInt("##descColorType", ref _descriptionMacroColorType);
        if (_descriptionMacroColorType < 0)
            _descriptionMacroColorType = 0;
        ImGui.SameLine();
        if (ImGui.Button("colortype"))
        {
            TryInsertDescriptionMacro($"<colortype({_descriptionMacroColorType})>");
            ImGui.CloseCurrentPopup();
        }

        ImGui.SetNextItemWidth(90f * scale);
        ImGui.InputInt("##descEdgeColorType", ref _descriptionMacroEdgeColorType);
        if (_descriptionMacroEdgeColorType < 0)
            _descriptionMacroEdgeColorType = 0;
        ImGui.SameLine();
        if (ImGui.Button("edgecolortype"))
        {
            TryInsertDescriptionMacro($"<edgecolortype({_descriptionMacroEdgeColorType})>");
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawDescriptionStylePopup(float scale)
    {
        ImGui.TextUnformatted("Style");
        ImGui.SetNextItemWidth(140f * scale);
        ImGui.Combo("##descStyle", ref _descriptionMacroStyleIndex, _descriptionStyleOptions, _descriptionStyleOptions.Length);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(90f * scale);
        ImGui.Combo("##descStyleState", ref _descriptionMacroStyleState, _descriptionStyleStateOptions, _descriptionStyleStateOptions.Length);

        if (ImGui.Button("Insert"))
        {
            TryInsertDescriptionMacro(BuildStyleMacro(_descriptionMacroStyleIndex, _descriptionMacroStyleState));
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawDescriptionLinkPopup(float scale)
    {
        ImGui.TextUnformatted("Link");
        ImGui.SetNextItemWidth(260f * scale);
        ImGui.InputText("##descLinkUrl", ref _descriptionMacroLinkUrl, 200);
        ImGui.TextUnformatted("Text (optional)");
        ImGui.SetNextItemWidth(260f * scale);
        ImGui.InputText("##descLinkText", ref _descriptionMacroLinkText, 200);
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("If optional text is added, link will be embedded into the said text.");
        if (string.IsNullOrWhiteSpace(_descriptionMacroLinkUrl))
            ImGui.BeginDisabled();
        if (ImGui.Button("Insert"))
        {
            TryInsertLinkMacro(_descriptionMacroLinkUrl, _descriptionMacroLinkText);
            ImGui.CloseCurrentPopup();
        }
        if (string.IsNullOrWhiteSpace(_descriptionMacroLinkUrl))
            ImGui.EndDisabled();
    }

    private static string BuildColorMacro(string raw)
    {
        var value = NormalizeMacroColorToArgb(raw);
        return $"<color({value})>";
    }

    private static string BuildEdgeColorMacro(string raw)
    {
        var value = NormalizeMacroColorToArgb(raw);
        return $"<edgecolor({value})>";
    }

    private static string NormalizeMacroColorToArgb(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return "0xFFFFFFFF";

        bool startedWith0x = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        bool startedWithHash = trimmed.StartsWith("#", StringComparison.Ordinal);
        var hex = startedWith0x ? trimmed[2..] : (startedWithHash ? trimmed[1..] : trimmed);

        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return "0xFFFFFFFF";

        if (hex.Length == 6)
            return $"0xFF{hex}";

        if (hex.Length == 8)
        {
            if (startedWith0x)
                return $"0x{hex}";

            var argb = $"{hex[6..8]}{hex[..6]}";
            return $"0x{argb}";
        }

        return "0xFFFFFFFF";
    }

    private static string FormatRgbHex(Vector4 color)
    {
        int r = (int)(color.X * 255f);
        int g = (int)(color.Y * 255f);
        int b = (int)(color.Z * 255f);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static bool TryParseMacroColorString(string raw, out Vector4 color)
    {
        color = Vector4.One;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = trimmed[2..];
            if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                return false;

            if (hex.Length <= 6)
            {
                byte r = (byte)(parsed >> 16);
                byte g = (byte)(parsed >> 8);
                byte b = (byte)parsed;
                color = new Vector4(r / 255f, g / 255f, b / 255f, 1f);
                return true;
            }

            byte a = (byte)(parsed >> 24);
            byte rr = (byte)(parsed >> 16);
            byte gg = (byte)(parsed >> 8);
            byte bb = (byte)parsed;
            color = new Vector4(rr / 255f, gg / 255f, bb / 255f, a / 255f);
            return true;
        }

        var hexValue = trimmed.StartsWith("#", StringComparison.Ordinal) ? trimmed[1..] : trimmed;
        if (!uint.TryParse(hexValue, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedHex))
            return false;

        if (hexValue.Length == 6)
        {
            byte r = (byte)(parsedHex >> 16);
            byte g = (byte)(parsedHex >> 8);
            byte b = (byte)parsedHex;
            color = new Vector4(r / 255f, g / 255f, b / 255f, 1f);
            return true;
        }

        if (hexValue.Length == 8)
        {
            byte r = (byte)(parsedHex >> 24);
            byte g = (byte)(parsedHex >> 16);
            byte b = (byte)(parsedHex >> 8);
            byte a = (byte)parsedHex;
            color = new Vector4(r / 255f, g / 255f, b / 255f, a / 255f);
            return true;
        }

        return false;
    }

    private static string BuildStyleMacro(int styleIndex, int stateIndex)
    {
        var token = styleIndex switch
        {
            0 => "bold",
            1 => "italic",
            2 => "shadow",
            _ => "edge"
        };

        var state = stateIndex == 0 ? 1 : 0;
        return $"<{token}({state})>";
    }

    private bool TryInsertDescriptionMacro(string insert, string? close = null, bool wrapSelection = false)
    {
        if (string.IsNullOrEmpty(insert))
            return false;

        var text = _descriptionText ?? string.Empty;
        int cursor = Math.Clamp(_descriptionCursorPos, 0, text.Length);
        int start;
        int end;
        if (wrapSelection)
        {
            start = Math.Clamp(Math.Min(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
            end = Math.Clamp(Math.Max(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
            if (start == end)
            {
                start = cursor;
                end = cursor;
            }
        }
        else
        {
            start = cursor;
            end = cursor;
        }
        bool hasSelection = start != end;

        int removeLength = end - start;
        int required = insert.Length + (wrapSelection && close is not null ? close.Length : 0);

        int available = MaxDescriptionLength - (text.Length - removeLength);
        if (available < required)
            return false;

        string updated;
        int cursorPos;
        if (wrapSelection && close is not null)
        {
            if (hasSelection)
            {
                updated = text[..start] + insert + text[start..end] + close + text[end..];
                cursorPos = start + insert.Length + (end - start) + close.Length;
            }
            else
            {
                updated = text[..start] + insert + close + text[start..];
                cursorPos = start + insert.Length;
            }
        }
        else
        {
            updated = text[..start] + insert + text[end..];
            cursorPos = start + insert.Length;
        }

        _descriptionText = updated;
        _pendingDescriptionCursorPos = cursorPos;
        _descriptionSelectionStart = cursorPos;
        _descriptionSelectionEnd = cursorPos;
        _descriptionCursorPos = cursorPos;
        _focusDescriptionInputNextFrame = true;
        return true;
    }

    private bool TryInsertLinkMacro(string url, string? label)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        var text = _descriptionText ?? string.Empty;
        int cursor = Math.Clamp(_descriptionCursorPos, 0, text.Length);
        int start = Math.Clamp(Math.Min(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
        int end = Math.Clamp(Math.Max(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
        bool hasSelection = start != end;

        string selected = hasSelection ? text[start..end] : string.Empty;
        string visibleText = hasSelection ? selected : (string.IsNullOrWhiteSpace(label) ? url : label);
        string payloadLabel = string.IsNullOrWhiteSpace(label) ? (hasSelection ? selected : url) : label;
        if (string.IsNullOrWhiteSpace(payloadLabel))
            payloadLabel = url;

        string args = BuildLinkArgs(payloadLabel, url);
        string open = $"<link(0x0E,{args})>";
        const string close = "<link(0xCE)>";

        int removeLength = hasSelection ? end - start : 0;
        int required = open.Length + close.Length + visibleText.Length;
        int available = MaxDescriptionLength - (text.Length - removeLength);
        if (available < required)
            return false;

        string updated;
        int cursorPos;
        if (hasSelection)
        {
            updated = text[..start] + open + selected + close + text[end..];
            cursorPos = start + open.Length + selected.Length + close.Length;
        }
        else
        {
            updated = text[..cursor] + open + visibleText + close + text[cursor..];
            cursorPos = cursor + open.Length + visibleText.Length + close.Length;
        }

        _descriptionText = updated;
        _pendingDescriptionCursorPos = cursorPos;
        _descriptionSelectionStart = cursorPos;
        _descriptionSelectionEnd = cursorPos;
        _descriptionCursorPos = cursorPos;
        _focusDescriptionInputNextFrame = true;
        return true;
    }

    private static string BuildLinkArgs(string label, string url)
    {
        var safeLabel = EscapeMacroArgument(label);
        var safeUrl = EscapeMacroArgument(url);
        return $"0,0,0,\\[\"{safeLabel}\"\\, \"{safeUrl}\"\\]";
    }

    private static string EscapeMacroArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("[", "\\[")
            .Replace("]", "\\]")
            .Replace(",", "\\,");
    }

    private unsafe int DescriptionInputCallback(ref ImGuiInputTextCallbackData data)
    {
        _descriptionCursorPos = data.CursorPos;
        _descriptionSelectionStart = data.SelectionStart;
        _descriptionSelectionEnd = data.SelectionEnd;

        if (_pendingDescriptionCursorPos < 0)
            return 0;

        int clampedCursor = Math.Clamp(_pendingDescriptionCursorPos, 0, data.BufTextLen);
        data.CursorPos = clampedCursor;
        data.SelectionStart = clampedCursor;
        data.SelectionEnd = clampedCursor;

        _pendingDescriptionCursorPos = -1;
        return 0;
    }
}
