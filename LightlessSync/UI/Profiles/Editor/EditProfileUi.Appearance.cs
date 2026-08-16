using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private static readonly UiSharedService.TabOption<ProfileLayoutMode>[] ProfileLayoutOptions =
    [
        new("Standard", ProfileLayoutMode.Standard),
        new("Portrait", ProfileLayoutMode.Portrait)
    ];

    private static readonly UiSharedService.TabOption<ProfileLayoutMode>[] ProfileLayoutOptionsWithoutPortrait =
    [
        new("Standard", ProfileLayoutMode.Standard),
        new("Portrait", ProfileLayoutMode.Portrait, enabled: false)
    ];

    private static readonly UiSharedService.TabOption<ProfileSide>[] ProfileSideOptions =
    [
        new("Left", ProfileSide.Left),
        new("Right", ProfileSide.Right)
    ];

    private ProfileEditorColors CreateEditorColors(bool backgroundEnabled, Vector4 backgroundColor, bool accentEnabled, Vector4 accentColor)
    {
        var normalizedBackground = backgroundEnabled ? backgroundColor : GetDefaultProfileBackgroundColor();
        var normalizedAccent = accentEnabled ? accentColor : DefaultProfileAccentColor;
        return new ProfileEditorColors(backgroundEnabled, normalizedBackground, accentEnabled, normalizedAccent);
    }

    private ProfileEditorColors CreateEditorColors(ProfileColorsInfo? colors)
    {
        bool backgroundEnabled = UIColors.TryHexToRgba(colors?.BackgroundColorHex, out Vector4 backgroundColor);
        bool accentEnabled = UIColors.TryHexToRgba(colors?.AccentColorHex, out Vector4 accentColor);
        return CreateEditorColors(backgroundEnabled, backgroundColor, accentEnabled, accentColor);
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

    private void ApplyUserEditorColors(ProfileEditorColors? state)
    {
        if (state is not { } colors)
            return;

        _profileBackgroundEnabled = colors.BackgroundEnabled;
        _profileBackgroundColor = colors.BackgroundColor;
        _profileAccentEnabled = colors.AccentEnabled;
        _profileAccentColor = colors.AccentColor;
    }

    private void DrawProfileColorControlsCore(
        string contextSuffix,
        ref bool backgroundEnabled,
        ref Vector4 backgroundColor,
        ref bool accentEnabled,
        ref Vector4 accentColor,
        Action liveUpdateAction,
        float scale)
    {
        bool hasLiveChanges = false;
        var tableFlags = ImGuiTableFlags.RowBg
            | ImGuiTableFlags.BordersInnerH
            | ImGuiTableFlags.SizingStretchProp
            | ImGuiTableFlags.PadOuterX;
        using (var table = ImRaii.Table($"##{contextSuffix}ProfileColors", 2, tableFlags))
        {
            if (table)
            {
                ImGui.TableSetupColumn("##colorPurpose", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##colorControl", ImGuiTableColumnFlags.WidthFixed, 128f * scale);

                hasLiveChanges |= DrawProfileColorRow(
                    "Background",
                    "Color of the background of the profile.",
                    $"{contextSuffix}Background",
                    ref backgroundEnabled,
                    ref backgroundColor,
                    GetDefaultProfileBackgroundColor(),
                    previewAccent: false);
                hasLiveChanges |= DrawProfileColorRow(
                    "Accent",
                    "Color of badges, separators, and profile borders.",
                    $"{contextSuffix}Accent",
                    ref accentEnabled,
                    ref accentColor,
                    DefaultProfileAccentColor,
                    previewAccent: true);
            }
        }

        if (hasLiveChanges)
            liveUpdateAction();
    }

    private static bool DrawProfileColorRow(
        string label,
        string description,
        string id,
        ref bool enabled,
        ref Vector4 color,
        Vector4 fallback,
        bool previewAccent)
    {
        bool changed = false;
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TextDisabled(description);

        ImGui.TableNextColumn();
        bool newEnabled = enabled;
        using (ImRaii.Disabled(!enabled))
        {
            ImGui.SetNextItemWidth(ImGui.GetFrameHeight());
            if (ImGui.ColorEdit4($"##{id}Color", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
                changed = true;
            if (previewAccent && enabled && color != default)
                OverdrawAccentSwatch(color);
        }

        ImGui.SameLine();
        if (ImGui.Checkbox($"Use##{id}Enabled", ref newEnabled))
        {
            enabled = newEnabled;
            if (enabled && color == default)
                color = fallback;
            changed = true;
        }

        return changed;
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
        string contextPrefix)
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

        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Selected tags");
        ImGui.SameLine();
        ImGui.TextDisabled($"{_tagEditorSelection.Count}/{_maxProfileTags}");

        DrawSelectedTags(contextPrefix, tagLibrary, tagContext, scale);

        bool limitReached = _tagEditorSelection.Count >= _maxProfileTags;
        if (limitReached)
            UiSharedService.ColorTextWrapped($"Maximum of {_maxProfileTags} tags reached.", UIColors.Get("DimRed"));

        ImGui.Dummy(new Vector2(0f, 6f * scale));
        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Browse tags");

        if (!_tagSearchFilters.TryGetValue(contextPrefix, out var tagFilter))
            tagFilter = string.Empty;

        ImGui.SetNextItemWidth(-1f);
        if (ImGui.InputTextWithHint($"##{contextPrefix}TagFilter", "Search available tags...", ref tagFilter, 64))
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
            ImGui.TextDisabled(hasFilter ? "No matching tags." : "No additional tags available.");
        }
        else
        {
            int pageCount = Math.Max(1, (totalAvailable + _availableTagsPerPage - 1) / _availableTagsPerPage);
            _availableTagPage = Math.Clamp(_availableTagPage, 0, pageCount - 1);
            int start = _availableTagPage * _availableTagsPerPage;
            int end = Math.Min(totalAvailable, start + _availableTagsPerPage);

            DrawTagPageControls(contextPrefix, pageCount);

            var availableFlags = ImGuiTableFlags.RowBg
                | ImGuiTableFlags.BordersInnerH
                | ImGuiTableFlags.SizingStretchProp
                | ImGuiTableFlags.PadOuterX;
            int? tagToAdd = null;

            using var availableTable = ImRaii.Table($"##{contextPrefix}AvailableTagsTable", 2, availableFlags);
            if (availableTable)
            {
                ImGui.TableSetupColumn("##tagPreview", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##tagAdd", ImGuiTableColumnFlags.WidthFixed, 34f * scale);

                for (int idx = start; idx < end; idx++)
                {
                    var tagId = availableIds[idx];
                    if (!tagLibrary.TryGetValue(tagId, out var definition) || !definition.HasContent)
                        continue;

                    var previewSize = ProfileTagRenderer.MeasureTag(definition, tagContext);
                    var rowHeight = previewSize.Y + style.CellPadding.Y * 2f;

                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    ImGui.TableNextColumn();
                    bool previewClicked;
                    using (ImRaii.PushId($"{contextPrefix}-available-tag-{tagId}"))
                    using (ImRaii.Disabled(limitReached))
                        previewClicked = DrawCenteredTagCell(definition, previewSize, rowHeight, tagContext);
                    DrawTagTooltip(definition, tagId, "Click to add");
                    if (previewClicked)
                        tagToAdd = tagId;

                    ImGui.TableNextColumn();
                    using (ImRaii.PushId($"{contextPrefix}-add-{tagId}"))
                    using (ImRaii.Disabled(limitReached))
                    using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessGreen")))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.Plus, RowActionHeight(rowHeight, style)))
                            tagToAdd = tagId;
                        UiSharedService.AttachToolTip($"Add {GetTagDisplayName(definition, tagId)}");
                    }
                }
            }

            if (tagToAdd.HasValue)
            {
                _tagEditorSelection.Add(tagToAdd.Value);
                if (_availableTagPage > 0 && (totalAvailable - 1) <= start)
                    _availableTagPage = Math.Max(0, _availableTagPage - 1);
            }
        }

    }

    private void DrawSelectedTags(
        string contextPrefix,
        IReadOnlyDictionary<int, ProfileTagDefinition> tagLibrary,
        in ProfileTagRenderContext tagContext,
        float scale)
    {
        if (_tagEditorSelection.Count == 0)
        {
            ImGui.TextDisabled("No tags selected.");
            return;
        }

        ImGuiStylePtr style = tagContext.Style;
        int? moveIndex = null;
        int moveOffset = 0;
        int? removeIndex = null;
        var flags = ImGuiTableFlags.RowBg
            | ImGuiTableFlags.BordersInnerH
            | ImGuiTableFlags.SizingStretchProp
            | ImGuiTableFlags.PadOuterX;
        using var table = ImRaii.Table($"##{contextPrefix}SelectedTagsTable", 3, flags);
        if (table)
        {
            ImGui.TableSetupColumn("##tagOrder", ImGuiTableColumnFlags.WidthFixed, 28f * scale);
            ImGui.TableSetupColumn("##tagPreview", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("##tagActions", ImGuiTableColumnFlags.WidthFixed, 96f * scale);

            for (int index = 0; index < _tagEditorSelection.Count; index++)
            {
                int tagId = _tagEditorSelection[index];
                if (!tagLibrary.TryGetValue(tagId, out ProfileTagDefinition definition) || !definition.HasContent)
                    continue;

                Vector2 previewSize = ProfileTagRenderer.MeasureTag(definition, tagContext);
                float rowHeight = MathF.Max(
                    previewSize.Y + style.CellPadding.Y * 2f,
                    ImGui.GetFrameHeight() + style.CellPadding.Y * 2f);

                ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                ImGui.TableNextColumn();
                ImGui.TextDisabled($"{index + 1}");

                ImGui.TableNextColumn();
                using (ImRaii.PushId($"{contextPrefix}-selected-tag-{tagId}-{index}"))
                    DrawCenteredTagCell(definition, previewSize, rowHeight, tagContext);
                DrawTagTooltip(definition, tagId);

                ImGui.TableNextColumn();
                using (ImRaii.PushId($"{contextPrefix}-tag-actions-{tagId}-{index}"))
                {
                    float actionHeight = RowActionHeight(rowHeight, style);
                    using (ImRaii.Disabled(index == 0))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.ArrowUp, actionHeight))
                        {
                            moveIndex = index;
                            moveOffset = -1;
                        }
                        UiSharedService.AttachToolTip("Move up");
                    }

                    ImGui.SameLine();
                    using (ImRaii.Disabled(index == _tagEditorSelection.Count - 1))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.ArrowDown, actionHeight))
                        {
                            moveIndex = index;
                            moveOffset = 1;
                        }
                        UiSharedService.AttachToolTip("Move down");
                    }

                    ImGui.SameLine();
                    using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("DimRed")))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.TrashAlt, actionHeight))
                            removeIndex = index;
                        UiSharedService.AttachToolTip("Remove tag");
                    }
                }
            }
        }

        if (moveIndex is { } source)
        {
            int destination = source + moveOffset;
            (_tagEditorSelection[source], _tagEditorSelection[destination]) =
                (_tagEditorSelection[destination], _tagEditorSelection[source]);
        }
        else if (removeIndex is { } index)
        {
            _tagEditorSelection.RemoveAt(index);
        }
    }

    private void DrawTagPageControls(string contextPrefix, int pageCount)
    {
        using (ImRaii.PushId($"{contextPrefix}-tag-pages"))
        using (ImRaii.Disabled(_availableTagPage == 0))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.ChevronLeft))
                _availableTagPage--;
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"Page {_availableTagPage + 1} of {pageCount}");
        ImGui.SameLine();

        using (ImRaii.PushId($"{contextPrefix}-tag-pages-next"))
        using (ImRaii.Disabled(_availableTagPage >= pageCount - 1))
        {
            if (_uiSharedService.IconButton(FontAwesomeIcon.ChevronRight))
                _availableTagPage++;
        }
    }

    private static void DrawTagTooltip(ProfileTagDefinition tag, int tagId, string? action = null)
    {
        if (!ImGui.IsItemHovered())
            return;

        using var tooltip = ImRaii.Tooltip();
        ImGui.TextUnformatted(GetTagDisplayName(tag, tagId));
        if (action is not null)
            ImGui.TextDisabled(action);
    }

    private static float RowActionHeight(float rowHeight, ImGuiStylePtr style)
        => MathF.Max(1f, rowHeight - style.CellPadding.Y * 2f);

    private void DrawProfileVisibilityControls()
    {
        if (!_isNsfwInitialized)
            ImGui.BeginDisabled();

        bool changed = DrawCheckboxRow("Mark profile as NSFW", _isNsfw, out var newValue, "Enable when your profile could be considered NSFW.");

        if (changed)
            _isNsfw = newValue;

        if (!_isNsfwInitialized)
            ImGui.EndDisabled();
    }

    private static bool DrawCenteredTagCell(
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
        bool clicked = ImGui.InvisibleButton("##tagPreview", tagSize);
        var rectMin = ImGui.GetItemRectMin();
        ProfileTagRenderer.RenderTag(tag, rectMin, context);
        return clicked;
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
