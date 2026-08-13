using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private async Task SubmitProfileColors()
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        string? backgroundHex = _profileBackgroundEnabled ? UIColors.RgbaToHex(_profileBackgroundColor) : null;
        string? accentHex = _profileAccentEnabled ? UIColors.RgbaToHex(_profileAccentColor) : null;

        await SubmitUserUpdateAsync(
            new ProfileUpdate(Colors: ProfileDtoMapper.ToDto(
                _profileBackgroundEnabled,
                backgroundHex,
                _profileAccentEnabled,
                accentHex)),
            "update profile colors").ConfigureAwait(false);
    }

    private ProfileColorState BuildProfileColorState(bool backgroundEnabled, Vector4 backgroundColor, bool accentEnabled, Vector4 accentColor)
    {
        var normalizedBackground = backgroundEnabled ? backgroundColor : GetDefaultProfileBackgroundColor();
        var normalizedAccent = accentEnabled ? accentColor : DefaultProfileAccentColor;
        return new ProfileColorState(backgroundEnabled, normalizedBackground, accentEnabled, normalizedAccent);
    }

    private ProfileColorState BuildProfileColorState(ProfileColorsInfo? colors)
    {
        bool backgroundEnabled = UIColors.TryHexToRgba(colors?.BackgroundColorHex, out Vector4 backgroundColor);
        bool accentEnabled = UIColors.TryHexToRgba(colors?.AccentColorHex, out Vector4 accentColor);
        return BuildProfileColorState(backgroundEnabled, backgroundColor, accentEnabled, accentColor);
    }

    private Vector4 GetDefaultProfileBackgroundColor()
    {
        if (!_defaultProfileBackgroundCached)
        {
            var styleColor = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
            if (styleColor.W <= 0f)
                styleColor.W = 1f;

            _defaultProfileBackgroundColor = styleColor;
            _defaultProfileBackgroundCached = true;
        }

        return _defaultProfileBackgroundColor;
    }

    private void ApplyProfileColorState(ProfileColorState? state)
    {
        if (state is null)
            return;

        _profileBackgroundEnabled = state.BackgroundEnabled;
        _profileBackgroundColor = state.BackgroundColor;
        _profileAccentEnabled = state.AccentEnabled;
        _profileAccentColor = state.AccentColor;
    }

    private void DrawProfileColorControlsCore(
        string contextSuffix,
        ref bool backgroundEnabled,
        ref Vector4 backgroundColor,
        ref bool accentEnabled,
        ref Vector4 accentColor,
        ref ProfileColorState? savedState,
        Func<Task> submitAction,
        Action<ProfileColorState?> resetAction,
        Action liveUpdateAction,
        float scale)
    {
        _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), "Accent color affects tags, presence badges, and separators.");

        bool hasLiveChanges = false;
        if (DrawCheckboxRow("Enable background color", backgroundEnabled, out var newBackgroundEnabled))
        {
            backgroundEnabled = newBackgroundEnabled;
            if (backgroundEnabled && backgroundColor == default)
                backgroundColor = GetDefaultProfileBackgroundColor();
            hasLiveChanges = true;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!backgroundEnabled);
        if (ImGui.ColorEdit4($"Background Color##{contextSuffix}Background", ref backgroundColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
            hasLiveChanges = true;
        ImGui.EndDisabled();

        if (DrawCheckboxRow("Enable accent color", accentEnabled, out var newAccentEnabled))
        {
            accentEnabled = newAccentEnabled;
            if (accentEnabled && accentColor == default)
                accentColor = DefaultProfileAccentColor;
            hasLiveChanges = true;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!accentEnabled);
        if (ImGui.ColorEdit4($"Accent Color##{contextSuffix}Accent", ref accentColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
            hasLiveChanges = true;
        if (accentEnabled && accentColor != default)
            OverdrawAccentSwatch(accentColor); // make the editor swatch match what gets rendered
        ImGui.EndDisabled();

        if (hasLiveChanges)
            liveUpdateAction();

        var currentState = BuildProfileColorState(backgroundEnabled, backgroundColor, accentEnabled, accentColor);
        bool hasChanges = savedState is null || !savedState.Equals(currentState);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, $"Save Colors##{contextSuffix}Save"))
            _ = submitAction();

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (savedState is null)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, $"Reset Colors##{contextSuffix}Reset"))
        {
            resetAction(savedState);
            liveUpdateAction();
        }

        if (savedState is null)
            ImGui.EndDisabled();

    }

    /// <summary>
    /// Overdraws the ColorEdit4 swatch with the blended accent color so the
    /// preview matches what profile badges actually look like.
    /// </summary>
    private static void OverdrawAccentSwatch(Vector4 accentColor)
    {
        var presenceBase = new Vector4(0.16f, 0.16f, 0.16f, 0.95f);
        var blended = ProfileColorMath.BlendTint(
            presenceBase,
            accentColor,
            ProfileColorMath.BoostBlend(accentColor, 0.35f));

        var swatchMin = ImGui.GetItemRectMin();
        var swatchSize = ImGui.GetFrameHeight();
        var swatchMax = swatchMin + new Vector2(swatchSize, swatchSize);
        ImGui.GetWindowDrawList().AddRectFilled(swatchMin, swatchMax, ImGui.GetColorU32(blended), ImGui.GetStyle().FrameRounding);
    }

    private void DrawTagEditor(
        float scale,
        string contextPrefix,
        string saveTooltip,
        Func<int[], Task> submitAction)
    {
        var tagLibrary = ProfileTagService.GetTagLibrary();
        if (tagLibrary.Count == 0)
        {
            ImGui.TextDisabled("No profile tags are available.");
            return;
        }

        var style = ImGui.GetStyle();
        var defaultTextColor = style.Colors[(int)ImGuiCol.Text];
        var tagContext = new ProfileTagRenderContext(
            scale,
            ImGui.GetWindowDrawList(),
            style,
            _tagBackgroundColor,
            _tagBorderColor,
            defaultTextColor,
            _tagPreviewSegments,
            _uiSharedService.GetIconOrNull,
            _logger);

        var selectedCount = _tagEditorSelection.Count;
        ImGui.TextColored(UIColors.Get("LightlessBlue"), $"Selected Tags ({selectedCount}/{_maxProfileTags})");

        int? tagToRemove = null;
        int? moveUpRequest = null;
        int? moveDownRequest = null;

        if (selectedCount == 0)
        {
            ImGui.TextDisabled("-- No tags selected --");
        }
        else
        {
            var selectedFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchSame;
            var selectedTableId = $"##{contextPrefix}SelectedTagsTable";
            if (ImGui.BeginTable(selectedTableId, 3, selectedFlags))
            {
                ImGui.TableSetupColumn("Preview", ImGuiTableColumnFlags.WidthStretch, 0.55f);
                ImGui.TableSetupColumn("##order", ImGuiTableColumnFlags.WidthStretch, 0.1f);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 90f);
                ImGui.TableHeadersRow();

                for (int i = 0; i < _tagEditorSelection.Count; i++)
                {
                    var tagId = _tagEditorSelection[i];
                    if (!tagLibrary.TryGetValue(tagId, out var definition) || !definition.HasContent)
                        continue;

                    var displayName = GetTagDisplayName(definition, tagId);
                    var idLabel = $"ID {tagId}";
                    var previewSize = ProfileTagRenderer.MeasureTag(definition, tagContext);
                    var textHeight = ImGui.CalcTextSize(displayName).Y + style.ItemSpacing.Y + ImGui.CalcTextSize(idLabel).Y;
                    var rowHeight = MathF.Max(previewSize.Y + style.CellPadding.Y * 2f, textHeight + style.CellPadding.Y * 2f);

                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    ImGui.TableNextColumn();
                    using (ImRaii.PushId($"{contextPrefix}-selected-tag-{tagId}-{i}"))
                        DrawCenteredTagCell(definition, previewSize, rowHeight, tagContext);
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.TextUnformatted(displayName);
                        ImGui.TextDisabled(idLabel);
                        ImGui.EndTooltip();
                    }

                    ImGui.TableNextColumn();
                    DrawReorderCell(contextPrefix, tagId, i, _tagEditorSelection.Count, rowHeight, scale, ref moveUpRequest, ref moveDownRequest);

                    ImGui.TableNextColumn();
                    DrawFullCellButton("Remove", UIColors.Get("DimRed"), ref tagToRemove, tagId, false, scale, rowHeight, $"{contextPrefix}-remove-{tagId}-{i}");
                }

                ImGui.EndTable();
            }
        }

        if (moveUpRequest.HasValue && moveUpRequest.Value > 0)
        {
            var idx = moveUpRequest.Value;
            (_tagEditorSelection[idx - 1], _tagEditorSelection[idx]) = (_tagEditorSelection[idx], _tagEditorSelection[idx - 1]);
        }

        if (moveDownRequest.HasValue && moveDownRequest.Value < _tagEditorSelection.Count - 1)
        {
            var idx = moveDownRequest.Value;
            (_tagEditorSelection[idx], _tagEditorSelection[idx + 1]) = (_tagEditorSelection[idx + 1], _tagEditorSelection[idx]);
        }

        if (tagToRemove.HasValue)
            _tagEditorSelection.Remove(tagToRemove.Value);

        bool limitReached = _tagEditorSelection.Count >= _maxProfileTags;
        if (limitReached)
            UiSharedService.ColorTextWrapped($"You have reached the maximum of {_maxProfileTags} tags. Remove one before adding more.", UIColors.Get("DimRed"));

        ImGui.Dummy(new Vector2(0f, 6f * scale));
        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Available Tags");

        if (!_tagSearchFilters.TryGetValue(contextPrefix, out var tagFilter))
            tagFilter = string.Empty;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(220f * scale);
        if (ImGui.InputTextWithHint($"##{contextPrefix}TagFilter", "Filter tags...", ref tagFilter, 64))
            _availableTagPage = 0;
        _tagSearchFilters[contextPrefix] = tagFilter;

        var trimmedFilter = tagFilter.Trim();
        bool hasFilter = !string.IsNullOrEmpty(trimmedFilter);

        var availableIds = new List<int>(tagLibrary.Count);
        var seenDefinitions = new HashSet<ProfileTagDefinition>();
        foreach (var kvp in tagLibrary)
        {
            var definition = kvp.Value;
            if (!definition.HasContent)
                continue;

            if (!seenDefinitions.Add(definition))
                continue;

            if (_tagEditorSelection.Contains(kvp.Key))
                continue;

            if (hasFilter && !TagMatchesFilter(definition, kvp.Key, trimmedFilter))
                continue;

            availableIds.Add(kvp.Key);
        }

        availableIds.Sort();
        int totalAvailable = availableIds.Count;
        if (totalAvailable == 0)
        {
            ImGui.TextDisabled("-- No additional tags available --");
        }
        else
        {
            int pageCount = Math.Max(1, (totalAvailable + _availableTagsPerPage - 1) / _availableTagsPerPage);
            _availableTagPage = Math.Clamp(_availableTagPage, 0, pageCount - 1);
            int start = _availableTagPage * _availableTagsPerPage;
            int end = Math.Min(totalAvailable, start + _availableTagsPerPage);

            ImGui.TextDisabled($"Page {_availableTagPage + 1}/{pageCount}");
            ImGui.SameLine();
            ImGui.BeginDisabled(_availableTagPage == 0);
            if (ImGui.SmallButton($"<##{contextPrefix}TagPagePrev"))
                _availableTagPage--;
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(_availableTagPage >= pageCount - 1);
            if (ImGui.SmallButton($">##{contextPrefix}TagPageNext"))
                _availableTagPage++;
            ImGui.EndDisabled();

            var availableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchSame;
            int? tagToAdd = null;

            if (ImGui.BeginTable($"##{contextPrefix}AvailableTagsTable", 2, availableFlags))
            {
                ImGui.TableSetupColumn("Preview", ImGuiTableColumnFlags.WidthStretch, 0.75f);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 90f);
                ImGui.TableHeadersRow();

                for (int idx = start; idx < end; idx++)
                {
                    var tagId = availableIds[idx];
                    if (!tagLibrary.TryGetValue(tagId, out var definition) || !definition.HasContent)
                        continue;

                    var previewSize = ProfileTagRenderer.MeasureTag(definition, tagContext);
                    var rowHeight = previewSize.Y + style.CellPadding.Y * 2f;

                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    ImGui.TableNextColumn();
                    using (ImRaii.PushId($"{contextPrefix}-available-tag-{tagId}"))
                        DrawCenteredTagCell(definition, previewSize, rowHeight, tagContext);
                    if (ImGui.IsItemHovered())
                    {
                        var name = GetTagDisplayName(definition, tagId);
                        ImGui.BeginTooltip();
                        ImGui.TextUnformatted(name);
                        ImGui.TextDisabled($"ID {tagId}");
                        ImGui.EndTooltip();
                    }

                    ImGui.TableNextColumn();
                    DrawFullCellButton("Add", UIColors.Get("LightlessGreen"), ref tagToAdd, tagId, limitReached, scale, rowHeight, $"{contextPrefix}-add-{tagId}");
                }

                ImGui.EndTable();
            }

            if (tagToAdd.HasValue)
            {
                _tagEditorSelection.Add(tagToAdd.Value);
                if (_availableTagPage > 0 && (totalAvailable - 1) <= start)
                    _availableTagPage = Math.Max(0, _availableTagPage - 1);
            }
        }

        bool hasChanges = !TagsEqual(_tagEditorSelection, _profileTagIds);
        ImGui.Dummy(new Vector2(0f, 6f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, $"Save Tags##{contextPrefix}"))
        {
            var payload = _tagEditorSelection.Count == 0 ? Array.Empty<int>() : _tagEditorSelection.ToArray();
            _ = submitAction(payload);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        UiSharedService.AttachToolTip(saveTooltip);
    }

    private void DrawProfileVisibilityControls()
    {
        if (!_isNsfwInitialized)
            ImGui.BeginDisabled();

        bool changed = DrawCheckboxRow("Mark profile as NSFW", _isNsfw, out var newValue, "Enable when your profile could be considered NSFW.");

        if (changed)
            _isNsfw = newValue;

        bool visibilityChanged = _isNsfwInitialized && (_isNsfw != _userServerIsNsfw);

        if (!_isNsfwInitialized)
            ImGui.EndDisabled();

        if (!_isNsfwInitialized || !visibilityChanged)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Apply Visibility Changes"))
            _ = SubmitUserVisibilityAsync(_isNsfw);

        UiSharedService.AttachToolTip("Apply the visibility toggles above.");

        if (!_isNsfwInitialized || !visibilityChanged)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset") && _isNsfwInitialized)
            _isNsfw = _userServerIsNsfw;
    }

    private static void DrawCenteredTagCell(
        ProfileTagDefinition tag,
        Vector2 tagSize,
        float rowHeight,
        in ProfileTagRenderContext context)
    {
        ImGuiStylePtr style = context.Style;
        var cellStart = ImGui.GetCursorPos();
        var available = ImGui.GetContentRegionAvail();
        var innerHeight = MathF.Max(0f, rowHeight - style.CellPadding.Y * 2f);
        var offsetX = MathF.Max(0f, (available.X - tagSize.X) * 0.5f);
        var offsetY = MathF.Max(0f, innerHeight - tagSize.Y) * 0.5f;

        ImGui.SetCursorPos(new Vector2(cellStart.X + offsetX, cellStart.Y + style.CellPadding.Y + offsetY));
        ImGui.InvisibleButton("##tagPreview", tagSize);
        var rectMin = ImGui.GetItemRectMin();
        ProfileTagRenderer.RenderTag(tag, rectMin, context);
    }

    private void DrawReorderCell(
        string contextPrefix,
        int tagId,
        int index,
        int count,
        float rowHeight,
        float scale,
        ref int? moveUpTarget,
        ref int? moveDownTarget)
    {
        var style = ImGui.GetStyle();
        var cellStart = ImGui.GetCursorPos();
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var innerHeight = MathF.Max(0f, rowHeight - style.CellPadding.Y * 2f);
        var spacing = MathF.Min(style.ItemSpacing.Y * 0.5f, innerHeight * 0.15f);
        var buttonHeight = MathF.Max(1f, (innerHeight - spacing) * 0.5f);
        var width = MathF.Max(1f, availableWidth);

        var upColor = UIColors.Get("LightlessBlue");
        using (ImRaii.PushId($"{contextPrefix}-order-{tagId}-{index}"))
        {
            ImGui.SetCursorPos(new Vector2(cellStart.X, cellStart.Y + style.CellPadding.Y));
            if (ColoredButton("\u2191##tagMoveUp", upColor, new Vector2(width, buttonHeight), scale, index == 0))
                moveUpTarget = index;

            ImGui.SetCursorPos(new Vector2(cellStart.X, cellStart.Y + style.CellPadding.Y + buttonHeight + spacing));
            if (ColoredButton("\u2193##tagMoveDown", upColor, new Vector2(width, buttonHeight), scale, index >= count - 1))
                moveDownTarget = index;
        }
    }

    private void DrawFullCellButton(string label, Vector4 baseColor, ref int? target, int tagId, bool disabled, float scale, float rowHeight, string idSuffix)
    {
        var style = ImGui.GetStyle();
        var cellStart = ImGui.GetCursorPos();
        var available = ImGui.GetContentRegionAvail();
        var buttonHeight = MathF.Max(1f, rowHeight - style.CellPadding.Y * 2f);

        ImGui.SetCursorPos(new Vector2(cellStart.X, cellStart.Y + style.CellPadding.Y));
        using (ImRaii.PushId(idSuffix))
        {
            if (ColoredButton(label, baseColor, new Vector2(MathF.Max(available.X, 1f), buttonHeight), scale, disabled))
                target = tagId;
        }
    }

    private static bool ColoredButton(string label, Vector4 baseColor, Vector2 size, float scale, bool disabled)
    {
        var style = ImGui.GetStyle();
        var hovered = BlendTowardsWhite(baseColor, 0.15f);
        var active = BlendTowardsWhite(baseColor, 0.3f);

        ImGui.PushStyleColor(ImGuiCol.Button, baseColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hovered);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, active);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, style.FrameRounding);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(MathF.Max(2f, style.FramePadding.X), MathF.Max(1f, style.FramePadding.Y * 0.3f)) * scale);

        ImGui.BeginDisabled(disabled);
        bool clicked = ImGui.Button(label, size);
        ImGui.EndDisabled();

        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(3);

        return clicked;
    }

    private static float Clamp01(float value)
        => value < 0f ? 0f : value > 1f ? 1f : value;

    private static Vector4 BlendTowardsWhite(Vector4 color, float amount)
    {
        var result = Vector4.Lerp(color, Vector4.One, Clamp01(amount));
        result.W = color.W;
        return result;
    }

    private static string GetTagDisplayName(ProfileTagDefinition tag, int tagId)
    {
        if (!string.IsNullOrWhiteSpace(tag.Text))
            return tag.Text!;

        if (!string.IsNullOrWhiteSpace(tag.SeStringPayload))
        {
            var stripped = SeStringUtils.StripMarkup(tag.SeStringPayload!);
            if (!string.IsNullOrWhiteSpace(stripped))
                return stripped;
        }

        return $"Tag {tagId}";
    }

    private static bool TagMatchesFilter(ProfileTagDefinition tag, int tagId, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        if (tagId.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;

        var displayName = GetTagDisplayName(tag, tagId);
        return displayName.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TagsEqual(IReadOnlyList<int>? current, IReadOnlyList<int>? reference)
    {
        if (ReferenceEquals(current, reference))
            return true;
        if (current is null || reference is null)
            return false;
        if (current.Count != reference.Count)
            return false;

        for (int i = 0; i < current.Count; i++)
        {
            if (current[i] != reference[i])
                return false;
        }

        return true;
    }
}
