using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Components;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.Optimization.Rows;
using LightlessSync.UI.PairList;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace LightlessSync.UI;

public partial class CompactUi
{
    private const string CompactFlyoutPopupId = "flyout";
    private const string CompactFolderCountTooltipId = "folder_count_tooltip";
    private const string CompactFolderIconTooltipId = "folder_icon_tooltip";
    private const string CompactFolderRoleTooltipId = "folder_role_tooltip";
    private const string CompactFolderSortTooltipId = "folder_sort_tooltip";
    private const string CompactFolderGroupPermissionTooltipId = "folder_group_permission_tooltip";
    private const string CompactFolderPauseTooltipId = "folder_pause_tooltip";
    private const string CompactPairStateTooltipId = "pair_state_tooltip";
    private const string CompactPairStaffTooltipId = "pair_staff_tooltip";
    private const string CompactPairPauseTooltipId = "pair_pause_tooltip";
    private const string CompactPairGroupRoleTooltipId = "pair_group_role_tooltip";
    private const string CompactPairPermissionTooltipId = "pair_permission_tooltip";
    private const string AllSyncshellsFolderId = "__folder_syncshells";
    private static readonly string[] DefaultFolderOrderPrefix =
    [
        PairListFolderOrderKey.PairTag(TagHandler.CustomVisibleTag),
        PairListFolderOrderKey.LightfinderPlayers,
        PairListFolderOrderKey.LightfinderSyncshells,
        PairListFolderOrderKey.AllSyncshells,
    ];
    private const ImGuiHoveredFlags CompactRowInputHoverFlags =
        ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenDisabled;

    private bool IsCompactPairListInputEnabled
        => _compactPairListDrawState.InputEnabled;

    private ImGuiHoveredFlags CompactPairListInputHoverFlags
        => IsCompactPairListInputEnabled ? CompactRowInputHoverFlags : ImGuiHoveredFlags.None;

    private bool IsCompactPairListItemHovered(ImGuiHoveredFlags flags = ImGuiHoveredFlags.None)
        => IsCompactPairListInputEnabled && ImGui.IsItemHovered(flags);

    private enum CompactFolderKind
    {
        Tag,
        LightfinderPlayers,
        LightfinderSyncshells,
        SyncshellBundle,
        SyncshellGroup,
    }

    private enum CompactSortButtonKind
    {
        None,
        Visible,
        Online,
        Offline,
    }

    private sealed class CompactPairList
    {
        public static CompactPairList Empty { get; } = new(Array.Empty<CompactPairListRow>(), Array.Empty<string>());

        private readonly UiVariableListLayout _layout = new();
        private float _rowStride;
        private float _syncshellCardStride;

        public CompactPairList(IReadOnlyList<CompactPairListRow> rows, IReadOnlyList<string> folderOrderKeys)
        {
            Rows = rows;
            FolderOrderKeys = folderOrderKeys;
            for (var index = 0; index < rows.Count; ++index)
            {
                if (rows[index] is CompactLightfinderSyncshellRow)
                {
                    HasVariableRows = true;
                    break;
                }
            }
        }

        public IReadOnlyList<CompactPairListRow> Rows { get; }
        public IReadOnlyList<string> FolderOrderKeys { get; }
        public bool HasVariableRows { get; }

        public UiVariableListLayout GetLayout(float rowStride, float syncshellCardStride)
        {
            if (_layout.Count == Rows.Count
                && MathF.Abs(_rowStride - rowStride) <= 0.001f
                && MathF.Abs(_syncshellCardStride - syncshellCardStride) <= 0.001f)
            {
                return _layout;
            }

            _rowStride = rowStride;
            _syncshellCardStride = syncshellCardStride;
            _layout.Rebuild(
                Rows.Count,
                index => Rows[index] is CompactLightfinderSyncshellRow ? syncshellCardStride : rowStride);
            return _layout;
        }
    }

    private abstract record CompactPairListRow(string Id, int Depth);

    private sealed record CompactLightfinderFolderContent(
        IReadOnlyList<LightFinderPlayer> Players,
        IReadOnlyList<LightFinderNearbySyncshell> Syncshells);

    private sealed record CompactFolderRow(
        string Id,
        int Depth,
        CompactFolderKind Kind,
        string Label,
        bool LabelUsesMonoFont,
        FontAwesomeIcon CaretIcon,
        FontAwesomeIcon Icon,
        bool CanPause,
        bool AllPaused,
        bool CanMenu,
        bool AllowRowToggle,
        CompactSortButtonKind SortButton,
        string? CountText,
        string? CountTooltip,
        string? IconTooltip,
        FontAwesomeIcon RoleIcon,
        string? RoleTooltip,
        IReadOnlyList<PairUiEntry> DrawEntries,
        IReadOnlyList<PairUiEntry> AllEntries,
        GroupFullInfoDto? Group = null,
        IReadOnlyList<CompactSyncshellGroup>? Groups = null,
        CompactLightfinderFolderContent? Lightfinder = null,
        uint? FolderColor = null,
        IntonerLayoutUiState? IntonerLayout = null) : CompactPairListRow(Id, Depth);

    private sealed record CompactPairRow(
        string Id,
        int Depth,
        PairUiEntry Entry,
        GroupFullInfoDto? CurrentGroup) : CompactPairListRow(Id, Depth);

    private sealed record CompactLightfinderRow(
        string Id,
        int Depth,
        LightFinderPlayer Entry) : CompactPairListRow(Id, Depth);

    private sealed record CompactLightfinderSyncshellRow(
        string Id,
        int Depth,
        LightFinderNearbySyncshell Entry) : CompactPairListRow(Id, Depth);

    private sealed record CompactSyncshellGroup(
        string Id,
        GroupFullInfoDto Group,
        IReadOnlyList<PairUiEntry> DrawEntries,
        IReadOnlyList<PairUiEntry> AllEntries);

    private readonly record struct CompactPairListDrawState(
        bool InputEnabled,
        bool ShowRecentSoundActivity,
        DateTimeOffset Now,
        bool WindowHovered,
        float RowHeight,
        float RowStride,
        float SyncshellCardHeight,
        float SyncshellCardStride,
        float SeparatorOffsetY,
        float RowWidth,
        float RightSide,
        float SpacingX,
        Vector2 FramePadding,
        uint TextColor,
        Vector4 Yellow,
        Vector4 Red,
        Vector4 PairBlue,
        Vector4 Visible,
        Vector4 Green);

    private float _compactPairMenuWidth;
    private float _compactGroupMenuWidth;
    private float _compactTagMenuWidth;
    private bool _compactRowRightClickHandledThisFrame;
    private readonly UiFlatRowClickState _compactRowClickState = new();
    private readonly UiTextClipCache _compactFolderLabelClipCache = new();
    private Action<CompactPairListRow, int>? _drawCompactPairListRow;
    private CompactPairListDrawState _compactPairListDrawState;
    private bool _compactLightfinderPlayersFolderOpen;
    private bool _compactLightfinderSyncshellsFolderOpen;

    private static string GetFolderOrderKey(CompactFolderRow row) => row.Kind switch
    {
        CompactFolderKind.Tag => PairListFolderOrderKey.PairTag(row.Id),
        CompactFolderKind.SyncshellGroup => PairListFolderOrderKey.Syncshell(row.Group?.GID ?? row.Id),
        CompactFolderKind.SyncshellBundle => IsAllSyncshellsFolder(row)
            ? PairListFolderOrderKey.AllSyncshells
            : PairListFolderOrderKey.SyncshellTag(row.Label),
        _ => row.Id,
    };

    private static bool IsAllSyncshellsFolder(CompactFolderRow row)
        => string.Equals(row.Id, AllSyncshellsFolderId, StringComparison.Ordinal);

    private static string GetSyncshellBundleStyleKey(string id, string tag)
        => string.Equals(id, AllSyncshellsFolderId, StringComparison.Ordinal) ? TagHandler.CustomAllSyncshellsTag : tag;

    private static int GetDefaultFolderOrderPriority(string key)
    {
        for (var index = 0; index < DefaultFolderOrderPrefix.Length; ++index)
        {
            if (string.Equals(DefaultFolderOrderPrefix[index], key, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return int.MaxValue;
    }

    private CompactPairList ApplyFolderOrder(List<CompactPairListRow> rows)
    {
        if (rows.Count == 0)
        {
            return CompactPairList.Empty;
        }

        var blocks = new List<(string Key, List<CompactPairListRow> Rows)>();
        List<CompactPairListRow>? current = null;
        foreach (var row in rows)
        {
            if (row.Depth == 0 && row is CompactFolderRow folder)
            {
                current = new List<CompactPairListRow> { row };
                blocks.Add((GetFolderOrderKey(folder), current));
            }
            else
            {
                current?.Add(row);
            }
        }

        var defaultOrderKeys = blocks
            .OrderBy(block => GetDefaultFolderOrderPriority(block.Key))
            .Select(block => block.Key)
            .ToList();
        var visibleOrderKeys = _tagHandler.ResolveFolderOrder(defaultOrderKeys, DefaultFolderOrderPrefix);

        var ordered = new List<CompactPairListRow>(rows.Count);
        foreach (var key in visibleOrderKeys)
        {
            foreach (var block in blocks)
            {
                if (string.Equals(block.Key, key, StringComparison.Ordinal))
                {
                    ordered.AddRange(block.Rows);
                }
            }
        }

        return new CompactPairList(ordered, visibleOrderKeys);
    }

    private void AddTagFolder(
        List<CompactPairListRow> rows,
        string id,
        IReadOnlyList<PairUiEntry> drawEntries,
        IReadOnlyList<PairUiEntry> allEntries,
        int depth)
    {
        var isUserTag = IsUserPairTag(id);
        var onlineCount = isUserTag ? CountOnline(drawEntries) : 0;
        var isOpen = _tagHandler.IsTagOpen(id);
        var caretIcon = GetFolderCaretIcon(isOpen);
        var icon = GetTagFolderIcon(id);
        uint? folderColor = null;
        if (isUserTag)
        {
            icon = _tagHandler.GetPairTagIcon(id) ?? icon;
            folderColor = _tagHandler.GetPairTagColor(id);
        }
        var canPause = isUserTag && allEntries.Count != 0;
        var row = new CompactFolderRow(
            id,
            depth,
            CompactFolderKind.Tag,
            GetTagFolderLabel(id),
            false,
            caretIcon,
            icon,
            canPause,
            canPause && AreAllPairsPaused(allEntries),
            true,
            true,
            GetTagSortButton(id),
            isUserTag ? FormatFolderCount(onlineCount) : null,
            isUserTag ? FormatFolderCountTooltip(onlineCount, allEntries.Count) : null,
            null,
            FontAwesomeIcon.None,
            null,
            drawEntries,
            allEntries,
            FolderColor: folderColor);

        rows.Add(row);
        if (isOpen)
        {
            AddPairRows(rows, id, drawEntries, null, depth + 1);
        }
    }

    private void AddLightfinderPlayerFolder(
        List<CompactPairListRow> rows,
        IReadOnlyList<LightFinderPlayer> entries,
        int count)
        => AddLightfinderFolder(
            rows,
            PairListFolderOrderKey.LightfinderPlayers,
            CompactFolderKind.LightfinderPlayers,
            "Lightfinder Players",
            FontAwesomeIcon.User,
            count,
            FormatLightfinderCountTooltip(count, "player"),
            _compactLightfinderPlayersFolderOpen,
            new CompactLightfinderFolderContent(entries, []));

    private void AddLightfinderSyncshellFolder(
        List<CompactPairListRow> rows,
        IReadOnlyList<LightFinderNearbySyncshell> entries,
        int count)
        => AddLightfinderFolder(
            rows,
            PairListFolderOrderKey.LightfinderSyncshells,
            CompactFolderKind.LightfinderSyncshells,
            "Lightfinder Syncshells",
            FontAwesomeIcon.UsersRectangle,
            count,
            FormatLightfinderCountTooltip(count, "Syncshell"),
            _compactLightfinderSyncshellsFolderOpen,
            new CompactLightfinderFolderContent([], entries));

    private void AddLightfinderFolder(
        List<CompactPairListRow> rows,
        string id,
        CompactFolderKind kind,
        string label,
        FontAwesomeIcon icon,
        int count,
        string countTooltip,
        bool isOpen,
        CompactLightfinderFolderContent content)
    {
        rows.Add(new CompactFolderRow(
            id,
            0,
            kind,
            label,
            false,
            GetFolderCaretIcon(isOpen),
            icon,
            false,
            false,
            true,
            true,
            CompactSortButtonKind.None,
            FormatFolderCount(count),
            countTooltip,
            null,
            FontAwesomeIcon.None,
            null,
            Array.Empty<PairUiEntry>(),
            Array.Empty<PairUiEntry>(),
            Lightfinder: content));

        if (isOpen)
        {
            AddLightfinderRows(rows, content.Players, content.Syncshells, 1);
        }
    }

    private static string FormatLightfinderCountTooltip(int count, string label)
        => $"{count} nearby {label}{(count == 1 ? string.Empty : "s")}";

    private static void AddLightfinderRows(
        List<CompactPairListRow> rows,
        IReadOnlyList<LightFinderPlayer> playerEntries,
        IReadOnlyList<LightFinderNearbySyncshell> syncshellEntries,
        int depth)
    {
        foreach (LightFinderPlayer entry in playerEntries)
        {
            rows.Add(new CompactLightfinderRow($"lightfinder:{entry.HashedCid}", depth, entry));
        }

        foreach (LightFinderNearbySyncshell entry in syncshellEntries)
        {
            rows.Add(new CompactLightfinderSyncshellRow($"lightfinder:syncshell:{entry.Shell.Group.GID}", depth, entry));
        }
    }

    private void AddSyncshellBundle(
        List<CompactPairListRow> rows,
        string id,
        string tag,
        IReadOnlyList<CompactSyncshellGroup> groups,
        int depth)
    {
        var isOpen = _tagHandler.IsTagOpen(id);
        var caretIcon = GetFolderCaretIcon(isOpen);
        var styleKey = GetSyncshellBundleStyleKey(id, tag);
        var icon = string.IsNullOrEmpty(tag) ? FontAwesomeIcon.UsersRectangle : FontAwesomeIcon.FolderPlus;
        icon = _tagHandler.GetSyncshellTagIcon(styleKey) ?? icon;
        var folderColor = _tagHandler.GetSyncshellTagColor(styleKey);
        var onlineCount = CountOnlineDistinct(groups);
        var canPause = groups.Count > 0;
        var row = new CompactFolderRow(
            id,
            depth,
            CompactFolderKind.SyncshellBundle,
            string.IsNullOrEmpty(tag) ? "All Syncshells" : tag,
            false,
            caretIcon,
            icon,
            canPause,
            canPause && AreAllGroupsPaused(groups),
            true,
            string.IsNullOrEmpty(tag),
            CompactSortButtonKind.None,
            FormatFolderCount(onlineCount),
            FormatSyncshellBundleCountTooltip(onlineCount, CountSyncshellBundlePairs(groups)),
            null,
            FontAwesomeIcon.None,
            null,
            Array.Empty<PairUiEntry>(),
            Array.Empty<PairUiEntry>(),
            Groups: groups,
            FolderColor: folderColor);

        rows.Add(row);
        if (isOpen)
        {
            foreach (var group in groups)
            {
                AddSyncshellGroup(rows, group, depth + 1);
            }
        }
    }

    private void AddSyncshellGroup(List<CompactPairListRow> rows, CompactSyncshellGroup group, int depth)
    {
        var isOpen = _tagHandler.IsTagOpen(group.Id);
        var (labelUsesMonoFont, label) = _idDisplayHandler.GetGroupText(group.Group);
        var caretIcon = GetFolderCaretIcon(isOpen);
        var icon = group.Group.GroupPermissions.IsDisableInvites() ? FontAwesomeIcon.Lock : FontAwesomeIcon.Users;
        icon = _tagHandler.GetSyncshellIcon(group.Group.GID) ?? icon;
        var folderColor = _tagHandler.GetSyncshellColor(group.Group.GID);
        var iconTooltip = group.Group.GroupPermissions.IsDisableInvites()
            ? "Syncshell " + group.Group.GroupAliasOrGID + " is closed for invites"
            : null;
        var onlineCount = CountOnline(group.DrawEntries);
        var (roleIcon, roleTooltip) = GetSyncshellRoleIndicator(group.Group);
        var row = new CompactFolderRow(
            group.Id,
            depth,
            CompactFolderKind.SyncshellGroup,
            label,
            labelUsesMonoFont,
            caretIcon,
            icon,
            true,
            group.Group.GroupUserPermissions.IsPaused(),
            true,
            true,
            CompactSortButtonKind.None,
            FormatFolderCount(onlineCount),
            FormatFolderCountTooltip(onlineCount, group.AllEntries.Count),
            iconTooltip,
            roleIcon,
            roleTooltip,
            group.DrawEntries,
            group.AllEntries,
            group.Group,
            FolderColor: folderColor,
            IntonerLayout: _intonerLayouts.GetSyncshell(group.Group.GID));

        rows.Add(row);
        if (isOpen)
        {
            AddPairRows(rows, group.Id, group.DrawEntries, group.Group, depth + 1);
        }
    }

    private static void AddPairRows(
        List<CompactPairListRow> rows,
        string parentId,
        IReadOnlyList<PairUiEntry> entries,
        GroupFullInfoDto? group,
        int depth)
    {
        foreach (var entry in entries)
        {
            rows.Add(new CompactPairRow($"{parentId}:{entry.DisplayEntry.Ident.UserId}", depth, entry, group));
        }
    }

    private void DrawCompactPairList(CompactPairList pairList, bool inputEnabled)
    {
        if (pairList.Rows.Count == 0)
        {
            return;
        }

        CaptureCompactPairListDrawSettings(inputEnabled);
        _compactRowClickState.ResetIfIdle();
        Action<CompactPairListRow, int> drawRow = _drawCompactPairListRow ??= DrawCompactPairListRow;
        if (pairList.HasVariableRows)
        {
            UiVirtualList.DrawVariable(
                pairList.Rows,
                pairList.GetLayout(
                    _compactPairListDrawState.RowStride,
                    _compactPairListDrawState.SyncshellCardStride),
                drawRow);
        }
        else
        {
            UiVirtualList.Draw(pairList.Rows, UiVirtualListOptions.Rows(_compactPairListDrawState.RowStride), drawRow);
        }
    }

    private void CaptureCompactPairListDrawSettings(bool inputEnabled)
    {
        var config = _configService.Current;
        var style = ImGui.GetStyle();
        var rowHeight = ImGui.GetFrameHeight();
        var visibleColor = UIColors.Get(config.ShowVisiblePairsGreenEye ? "LightlessGreen" : "LightlessBlue");
        _compactPairListDrawState = new CompactPairListDrawState(
            inputEnabled,
            config.ShowRecentSoundActivityInPairList,
            DateTimeOffset.UtcNow,
            inputEnabled && ImGui.IsWindowHovered(),
            rowHeight,
            ImGui.GetFrameHeightWithSpacing() + MathF.Max(1f, ImGuiHelpers.GlobalScale),
            LightFinderSyncshellCardRenderer.GetHeight(),
            LightFinderSyncshellCardRenderer.GetStride(),
            style.ItemSpacing.Y * 0.5f,
            MathF.Max(1f, UiSharedService.GetWindowContentRegionWidth() - ImGui.GetCursorPosX()),
            ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth(),
            style.ItemSpacing.X,
            style.FramePadding,
            ImGui.GetColorU32(ImGuiCol.Text),
            UIColors.Get("LightlessYellow"),
            UIColors.Get("DimRed"),
            UIColors.Get("PairBlue"),
            visibleColor,
            UIColors.Get("LightlessGreen"));
    }

    private void DrawCompactPairListRow(CompactPairListRow row, int index)
    {
        using var id = ImRaii.PushId(row.Id);
        var frame = BeginCompactPairListRow(row, ShouldDrawCompactRowSeparator(row, index));
        var suppressRowClick = false;
        var suppressRowMenu = false;

        switch (row)
        {
            case CompactFolderRow folder:
                suppressRowMenu = DrawCompactFolderRow(folder, ref suppressRowClick);
                OpenFlyoutOnRowRightClick(frame, folder.CanMenu, suppressRowMenu);
                if (EndCompactPairListRow(frame, suppressRowClick) && folder.AllowRowToggle)
                {
                    ToggleCompactFolder(folder);
                }
                return;

            case CompactPairRow pair:
                suppressRowMenu = DrawCompactPairRow(pair, ref suppressRowClick);
                OpenFlyoutOnRowRightClick(frame, hasMenu: true, suppressRowMenu: suppressRowMenu);
                break;

            case CompactLightfinderRow lightfinder:
                DrawCompactLightfinderRow(lightfinder, frame, ref suppressRowClick);
                if (EndCompactPairListRow(frame, suppressRowClick))
                {
                    _ = _lightFinderPlayerService.OpenProfileAsync(lightfinder.Entry);
                }
                return;

            case CompactLightfinderSyncshellRow syncshell:
                DrawCompactLightfinderSyncshellRow(syncshell, frame, ref suppressRowClick);
                if (EndCompactPairListRow(frame, suppressRowClick))
                {
                    _lightFinderSyncshellRowRenderer.OpenProfile(syncshell.Entry);
                }
                return;
        }

        EndCompactPairListRow(frame, suppressRowClick);
    }
    
    private void OpenFlyoutOnRowRightClick(UiFlatRowFrame frame, bool hasMenu, bool suppressRowMenu)
    {
        if (!hasMenu || !frame.Hovered || !ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            return;
        }

        _compactRowRightClickHandledThisFrame = true;
        if (!suppressRowMenu)
        {
            ImGui.OpenPopup("flyout");
        }
    }

    private UiFlatRowFrame BeginCompactPairListRow(CompactPairListRow row, bool drawSeparator)
    {
        var indent = GetCompactRowIndent(row.Depth);
        var syncshellCard = row is CompactLightfinderSyncshellRow;
        var state = _compactPairListDrawState;
        var frame = UiFlatRow.Begin(
            row.Id,
            new UiFlatRowOptions(
                syncshellCard ? state.SyncshellCardHeight : state.RowHeight,
                state.RowWidth,
                syncshellCard ? state.SyncshellCardStride : state.RowStride) with
            {
                Indent = indent,
                DrawSeparator = drawSeparator && !syncshellCard,
                SeparatorIndent = indent,
                SeparatorOffsetY = state.SeparatorOffsetY,
            },
            state.WindowHovered);

        if (frame.Hovered && !syncshellCard)
        {
            Selune.RegisterHighlight(frame.Min, frame.Max, spanFullWidth: true);
        }

        return frame;
    }

    private bool ShouldDrawCompactRowSeparator(CompactPairListRow row, int index)
    {
        if (row is CompactFolderRow)
        {
            return true;
        }

        return index + 1 >= _pairList.Rows.Count
            || _pairList.Rows[index + 1] is CompactFolderRow
            || _pairList.Rows[index + 1].Depth != row.Depth;
    }

    private bool EndCompactPairListRow(UiFlatRowFrame frame, bool suppressRowClick)
        => _compactRowClickState.End(frame, suppressRowClick);

    private static float GetCompactRowIndent(int depth)
        => depth <= 0 ? 0f : depth * 20f;

    private bool DrawCompactFolderRow(CompactFolderRow row, ref bool suppressRowClick)
    {
        DrawCompactFolderLeft(row, ref suppressRowClick);

        var labelStart = ImGui.GetCursorPosX();
        var rightSide = DrawCompactFolderRight(row, ref suppressRowClick);
        return DrawCompactFolderLabel(row, labelStart, rightSide, ref suppressRowClick);
    }

    private void DrawCompactFolderLeft(CompactFolderRow row, ref bool suppressRowClick)
    {
        if (DrawCompactFolderIcons(row, ref suppressRowClick))
        {
            ToggleCompactFolder(row);
            suppressRowClick = true;
        }

        if (row.CountText is not null)
        {
            ImGui.SameLine(0f, _compactPairListDrawState.SpacingX * 0.5f);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(row.CountText);
            DrawCompactFolderCountTooltip(row);
        }

        DrawCompactFolderRoleIcon(row);
        ImGui.SameLine();
    }

    private void DrawCompactFolderCountTooltip(CompactFolderRow row)
    {
        if (string.IsNullOrEmpty(row.CountTooltip))
        {
            return;
        }

        var hovered = IsCompactPairListItemHovered(CompactRowInputHoverFlags);
        _uiSharedService.AttachLightlessTextTooltip(CompactFolderCountTooltipId, hovered, row.CountTooltip, delaySeconds: 0.15f, wrapEms: 40f);
    }

    private bool DrawCompactFolderIcons(CompactFolderRow row, ref bool suppressRowClick)
    {
        var state = _compactPairListDrawState;
        var start = ImGui.GetCursorScreenPos();
        var iconY = start.Y + state.FramePadding.Y;
        var caretIcon = UiInlineIcon.Resolve(_uiSharedService, row.CaretIcon);
        var icon = UiInlineIcon.Resolve(_uiSharedService, row.Icon);
        var iconX = start.X + caretIcon.Size.X + state.SpacingX;
        var drawList = ImGui.GetWindowDrawList();
        var color = row.FolderColor ?? state.TextColor;

        UiInlineIcon.DrawPair(
            _uiSharedService.IconFont,
            drawList,
            new Vector2(start.X, iconY),
            caretIcon.Text,
            new Vector2(iconX, iconY),
            icon.Text,
            color);

        var frameHeight = state.RowHeight;
        var clicked = ImGui.InvisibleButton("##folder_caret", new Vector2(caretIcon.Size.X, frameHeight), ImGuiButtonFlags.MouseButtonLeft);
        SuppressCompactRowClickForLastItem(ref suppressRowClick);
        ImGui.SameLine(0f, state.SpacingX);
        ImGui.Dummy(new Vector2(icon.Size.X, frameHeight));
        DrawCompactFolderIconTooltip(row);
        return clicked;
    }

    private void DrawCompactFolderIconTooltip(CompactFolderRow row)
    {
        if (string.IsNullOrEmpty(row.IconTooltip))
        {
            return;
        }

        var hovered = IsCompactPairListItemHovered(CompactRowInputHoverFlags);
        _uiSharedService.AttachLightlessTextTooltip(CompactFolderIconTooltipId, hovered, row.IconTooltip, delaySeconds: 0.15f, wrapEms: 60f);
    }

    private void DrawCompactFolderRoleIcon(CompactFolderRow row)
    {
        if (row.RoleIcon == FontAwesomeIcon.None || string.IsNullOrEmpty(row.RoleTooltip))
        {
            return;
        }

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(row.RoleIcon);

        var hovered = IsCompactPairListItemHovered(CompactRowInputHoverFlags);
        _uiSharedService.AttachLightlessTextTooltip(CompactFolderRoleTooltipId, hovered, row.RoleTooltip, delaySeconds: 0.15f, wrapEms: 60f);
    }

    private float DrawCompactFolderRight(CompactFolderRow row, ref bool suppressRowClick)
    {
        var spacingX = _compactPairListDrawState.SpacingX;
        var currentRightSide = _compactPairListDrawState.RightSide;

        if (row.CanMenu)
        {
            currentRightSide = DrawCompactMenuButton(currentRightSide, ref suppressRowClick);
            using var popup = ImRaii.Popup(CompactFlyoutPopupId);
            if (popup)
            {
                if (IsCompactPairListInputEnabled)
                {
                    DrawCompactFolderMenu(row);
                }
                else
                {
                    ImGui.CloseCurrentPopup();
                }
            }
        }

        if (row.SortButton != CompactSortButtonKind.None)
        {
            return DrawCompactSortButton(row, currentRightSide, ref suppressRowClick) - spacingX;
        }

        if (row.CanPause)
        {
            currentRightSide = DrawCompactPauseButton(row, currentRightSide, ref suppressRowClick);
            currentRightSide -= spacingX;
        }

        if (row.Kind is CompactFolderKind.SyncshellGroup && row.Group is not null)
        {
            currentRightSide = DrawCompactIntonerLayoutIcon(
                row.IntonerLayout,
                IntonerLayoutActivationKind.Syncshell,
                row.Group.GID,
                currentRightSide,
                ref suppressRowClick);
            currentRightSide = DrawCompactGroupPermissionIcon(row, currentRightSide);
        }

        return currentRightSide - spacingX;
    }

    private float DrawCompactMenuButton(float currentRightSide, ref bool suppressRowClick)
    {
        var spacingX = _compactPairListDrawState.SpacingX;
        var buttonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.EllipsisV);
        var buttonX = currentRightSide - buttonSize.X;
        if (DrawCompactRowIconButton(FontAwesomeIcon.EllipsisV, buttonX, ref suppressRowClick, out _))
        {
            ImGui.OpenPopup(CompactFlyoutPopupId);
        }

        return buttonX - spacingX;
    }

    private void DrawCompactFolderMenu(CompactFolderRow row)
    {
        if (row.Kind is CompactFolderKind.SyncshellGroup && row.Group is not null)
        {
            _compactGroupMenuWidth = _pairListMenus.DrawSyncshellGroupMenu(row.Group, row.DrawEntries, row.AllEntries, _compactGroupMenuWidth, _pairList.FolderOrderKeys);
            return;
        }

        if (row.Kind is CompactFolderKind.Tag)
        {
            _compactTagMenuWidth = IsUserPairTag(row.Id)
                ? _pairListMenus.DrawPairTagMenu(row.Id, _compactTagMenuWidth, _pairList.FolderOrderKeys)
                : _pairListMenus.DrawFolderOrderMenu(row.Label, GetFolderOrderKey(row), _compactTagMenuWidth, _pairList.FolderOrderKeys);
            return;
        }

        if (row.Kind is CompactFolderKind.LightfinderPlayers or CompactFolderKind.LightfinderSyncshells)
        {
            _compactTagMenuWidth = _pairListMenus.DrawFolderOrderMenu(row.Label, GetFolderOrderKey(row), _compactTagMenuWidth, _pairList.FolderOrderKeys);
            return;
        }

        if (row.Kind is CompactFolderKind.SyncshellBundle && row.CanMenu)
        {
            _compactGroupMenuWidth = IsAllSyncshellsFolder(row)
                ? _pairListMenus.DrawAllSyncshellsFolderMenu(_compactGroupMenuWidth, _pairList.FolderOrderKeys)
                : _pairListMenus.DrawSyncshellTagMenu(row.Label, _compactGroupMenuWidth, _pairList.FolderOrderKeys);
        }
    }

    private float DrawCompactSortButton(CompactFolderRow row, float currentRightSide, ref bool suppressRowClick)
    {
        var buttonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Filter);
        var spacingX = _compactPairListDrawState.SpacingX;
        var buttonX = currentRightSide - buttonSize.X - spacingX + 3f;
        if (DrawCompactRowIconButton(FontAwesomeIcon.Filter, buttonX, ref suppressRowClick, out var buttonOwnsInput))
        {
            ImGui.OpenPopup("sort");
        }

        var label = row.SortButton switch
        {
            CompactSortButtonKind.Visible => "Adjust how visible pairs are ordered.",
            CompactSortButtonKind.Online => "Adjust how online pairs are ordered.",
            CompactSortButtonKind.Offline => "Adjust how offline pairs are ordered.",
            _ => string.Empty,
        };

        _uiSharedService.AttachLightlessTextTooltip(CompactFolderSortTooltipId, buttonOwnsInput, label);

        if (ImGui.BeginPopup("sort"))
        {
            if (IsCompactPairListInputEnabled)
            {
                DrawCompactSortPopup(row.SortButton);
            }
            else
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        return buttonX;
    }

    private void DrawCompactSortPopup(CompactSortButtonKind kind)
    {
        var showRecentSoundActivity = _configService.Current.ShowRecentSoundActivityInPairList;
        switch (kind)
        {
            case CompactSortButtonKind.Visible:
                DrawCompactSortPopup(
                    "Visible Pair Ordering",
                    _configService.Current.VisiblePairSortMode,
                    mode => PairSortUi.CanSelect(mode, showRecentSoundActivity),
                    mode => _configService.Current.VisiblePairSortMode = mode,
                    mode => PairSortUi.Label(mode));
                break;
            case CompactSortButtonKind.Online:
                DrawCompactSortPopup(
                    "Online Pair Ordering",
                    _configService.Current.OnlinePairSortMode,
                    mode => PairSortUi.CanSelect(mode, showRecentSoundActivity),
                    mode => _configService.Current.OnlinePairSortMode = mode,
                    mode => PairSortUi.Label(mode));
                break;
            case CompactSortButtonKind.Offline:
                DrawCompactSortPopup(
                    "Offline Pair Ordering",
                    _configService.Current.OfflinePairSortMode,
                    _ => true,
                    mode => _configService.Current.OfflinePairSortMode = mode,
                    mode => PairSortUi.Label(mode));
                break;
        }
    }

    private void DrawCompactSortPopup<TMode>(
        string title,
        TMode currentMode,
        Func<TMode, bool> canSelect,
        Action<TMode> applySelection,
        Func<TMode, string> label)
        where TMode : struct, Enum
    {
        ImGui.TextUnformatted(title);
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        foreach (var mode in Enum.GetValues<TMode>())
        {
            if (!canSelect(mode))
            {
                continue;
            }

            var selected = EqualityComparer<TMode>.Default.Equals(currentMode, mode);
            if (ImGui.MenuItem(label(mode), string.Empty, selected) && !selected)
            {
                applySelection(mode);
                _configService.Save();
                Mediator.Publish(new RefreshUiMessage());
                ImGui.CloseCurrentPopup();
            }
        }
    }

    private float DrawCompactGroupPermissionIcon(CompactFolderRow row, float currentRightSide)
    {
        if (row.Group is null)
        {
            return currentRightSide;
        }

        var spacingX = _compactPairListDrawState.SpacingX;
        var iconSize = _uiSharedService.GetIconSize(FontAwesomeIcon.UsersCog);
        var iconX = currentRightSide - iconSize.X;
        var permissions = row.Group.GroupUserPermissions;
        var suggested = row.Group.GroupPermissions;
        var soundsDisabled = permissions.IsDisableSounds();
        var animDisabled = permissions.IsDisableAnimations();
        var vfxDisabled = permissions.IsDisableVFX();
        var mismatched = suggested.IsPreferDisableAnimations() != animDisabled
            || suggested.IsPreferDisableSounds() != soundsDisabled
            || suggested.IsPreferDisableVFX() != vfxDisabled;

        ImGui.SameLine(iconX);
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(FontAwesomeIcon.UsersCog, mismatched ? _compactPairListDrawState.Yellow : null);

        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (_uiSharedService.LightlessTooltipReady(CompactFolderGroupPermissionTooltipId, hovered))
        {
            UiSharedService.DrawLightlessTooltip(() =>
            {
                ImGui.TextUnformatted("Syncshell Permissions");
                ImGuiHelpers.ScaledDummy(2f);
                DrawCompactPermissionTooltipLine(!soundsDisabled, "Sound Sync");
                DrawCompactPermissionTooltipLine(!animDisabled, "Animation Sync");
                DrawCompactPermissionTooltipLine(!vfxDisabled, "VFX Sync");
                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                ImGuiHelpers.ScaledDummy(2f);
                ImGui.TextUnformatted("Suggested Permissions");
                ImGuiHelpers.ScaledDummy(2f);
                DrawCompactPermissionTooltipLine(!suggested.IsPreferDisableSounds(), "Sound Sync");
                DrawCompactPermissionTooltipLine(!suggested.IsPreferDisableAnimations(), "Animation Sync");
                DrawCompactPermissionTooltipLine(!suggested.IsPreferDisableVFX(), "VFX Sync");
            });
        }

        return iconX - spacingX;
    }

    private void DrawCompactPermissionTooltipLine(bool enabled, string label)
    {
        _uiSharedService.BooleanToColoredIcon(enabled, inline: false);
        ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
    }

    private float DrawCompactPauseButton(CompactFolderRow row, float currentRightSide, ref bool suppressRowClick)
    {
        var allPaused = row.AllPaused;
        var pauseIcon = allPaused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var buttonSize = _uiSharedService.GetIconButtonSize(pauseIcon);
        var buttonX = currentRightSide - buttonSize.X;
        if (DrawCompactRowIconButton(pauseIcon, buttonX, ref suppressRowClick, out var buttonOwnsInput))
        {
            ToggleFolderPause(row, allPaused);
        }

        _uiSharedService.AttachLightlessTextTooltip(CompactFolderPauseTooltipId, buttonOwnsInput, allPaused ? "Resume" : "Pause", delaySeconds: 0.08f, wrapEms: 28f);
        return buttonX;
    }

    private void ToggleFolderPause(CompactFolderRow row, bool allPaused)
    {
        if (row.Kind is CompactFolderKind.SyncshellGroup && row.Group is not null)
        {
            var permissions = row.Group.GroupUserPermissions;
            permissions.SetPaused(!permissions.IsPaused());
            _ = _apiController.GroupChangeIndividualPermissionState(new GroupPairUserPermissionDto(row.Group.Group, new(_apiController.UID), permissions));
            return;
        }

        if (row.Kind is CompactFolderKind.SyncshellBundle)
        {
            var affectedGroups = new Dictionary<string, GroupUserPreferredPermissions>(StringComparer.Ordinal);
            foreach (var group in row.Groups ?? Array.Empty<CompactSyncshellGroup>())
            {
                var permissions = group.Group.GroupUserPermissions;
                permissions.SetPaused(!allPaused);
                affectedGroups[group.Group.GID] = permissions;
            }

            if (affectedGroups.Count > 0)
            {
                _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), affectedGroups)).ConfigureAwait(false);
            }

            return;
        }

        var affectedUsers = new Dictionary<string, UserPermissions>(StringComparer.Ordinal);
        foreach (var entry in row.AllEntries)
        {
            var permissions = entry.SelfPermissions;
            permissions.SetPaused(!allPaused);
            affectedUsers[entry.DisplayEntry.User.UID] = permissions;
        }

        if (affectedUsers.Count > 0)
        {
            _ = _apiController.SetBulkPermissions(new(affectedUsers, new(StringComparer.Ordinal))).ConfigureAwait(false);
        }
    }

    private static bool AreAllGroupsPaused(IReadOnlyList<CompactSyncshellGroup> groups)
    {
        if (groups.Count == 0)
        {
            return false;
        }

        foreach (var group in groups)
        {
            if (!group.Group.GroupUserPermissions.IsPaused())
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreAllPairsPaused(IReadOnlyList<PairUiEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (!entry.IsPaused)
            {
                return false;
            }
        }

        return entries.Count > 0;
    }

    private bool DrawCompactFolderLabel(
        CompactFolderRow row,
        float labelStart,
        float rightSide,
        ref bool suppressRowClick)
    {
        Vector4? folderColor = row.FolderColor is { } packed ? ImGui.ColorConvertU32ToFloat4(packed) : null;

        if (row.Kind is CompactFolderKind.SyncshellGroup && row.Group is not null)
        {
            var rightClickHandled = _idDisplayHandler.DrawGroupText(
                row.Group,
                row.LabelUsesMonoFont,
                row.Label,
                labelStart,
                MathF.Max(rightSide - labelStart, 0f),
                out var labelOwnsInput,
                folderColor,
                allowInput: IsCompactPairListInputEnabled);
            suppressRowClick |= labelOwnsInput;
            return rightClickHandled;
        }

        ImGui.SameLine(labelStart);
        ImGui.AlignTextToFramePadding();
        var text = _compactFolderLabelClipCache.ClipToWidth(row.Label, MathF.Max(rightSide - labelStart, 0f));
        if (folderColor is { } labelColor)
        {
            ImGui.TextColored(labelColor, text);
        }
        else
        {
            ImGui.TextUnformatted(text);
        }

        return false;
    }

    private bool DrawCompactPairRow(CompactPairRow row, ref bool suppressRowClick)
    {
        var pair = row.Entry.DisplayEntry.Pair;
        DrawCompactPairLeft(row.Entry, pair, ref suppressRowClick);

        ImGui.SameLine();
        var labelStart = ImGui.GetCursorPosX();
        var rightSide = DrawCompactPairRight(row, ref suppressRowClick);
        return _idDisplayHandler.DrawPairText(
            row.Id,
            row.Entry,
            labelStart,
            MathF.Max(rightSide - labelStart, 0f),
            allowInput: IsCompactPairListInputEnabled);
    }

    private void DrawCompactLightfinderRow(CompactLightfinderRow row, UiFlatRowFrame frame, ref bool suppressRowClick)
    {
        _lightFinderPlayerRowRenderer.Draw(row.Entry, CompactPairListInputHoverFlags, ref suppressRowClick);

        UiFlatRow.AttachTooltip(
            _uiSharedService,
            "compact_lightfinder_profile",
            frame,
            suppressRowClick,
            "Click to open the player's profile.",
            32f);
    }

    private void DrawCompactLightfinderSyncshellRow(
        CompactLightfinderSyncshellRow row,
        UiFlatRowFrame frame,
        ref bool suppressRowClick)
    {
        _lightFinderSyncshellRowRenderer.DrawCard(row.Entry, frame, CompactPairListInputHoverFlags, ref suppressRowClick);

        UiFlatRow.AttachTooltip(
            _uiSharedService,
            "compact_lightfinder_syncshell_profile",
            frame,
            suppressRowClick,
            _lightFinderSyncshellRowRenderer.GetProfileTooltip(row.Entry),
            36f);
    }

    private void DrawCompactPairLeft(PairUiEntry entry, Pair pair, ref bool suppressRowClick)
    {
        ImGui.AlignTextToFramePadding();
        if (entry.IsPaused)
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, _compactPairListDrawState.Yellow);
            _uiSharedService.IconText(FontAwesomeIcon.PauseCircle);
        }
        else if (!entry.IsOnline)
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, _compactPairListDrawState.Red);
            _uiSharedService.IconText(entry.PairStatus switch
            {
                IndividualPairStatus.OneSided => FontAwesomeIcon.ArrowsLeftRight,
                IndividualPairStatus.Bidirectional => FontAwesomeIcon.User,
                _ => FontAwesomeIcon.Users,
            });
        }
        else if (entry.IsVisible)
        {
            _uiSharedService.IconText(FontAwesomeIcon.Eye, _compactPairListDrawState.Visible);
            if (IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenOverlapped | ImGuiHoveredFlags.AllowWhenDisabled))
            {
                Mediator.Publish(new PairFocusCharacterMessage(pair));
            }
            if (IsCompactPairListInputEnabled && ImGui.IsItemClicked())
            {
                Mediator.Publish(new TargetPairMessage(pair));
            }
        }
        else
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, _compactPairListDrawState.PairBlue);
            _uiSharedService.IconText(entry.PairStatus == IndividualPairStatus.Bidirectional ? FontAwesomeIcon.User : FontAwesomeIcon.Users);
        }

        var stateHovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (_uiSharedService.LightlessTooltipReady(CompactPairStateTooltipId, stateHovered, 0.10f))
        {
            _uiSharedService.DrawLightlessTextTooltip(BuildCompactPairTooltip(entry), wrapEms: 58f);
        }

        DrawCompactPairWarningIcon(entry);
        DrawCompactIntonerLayoutIcon(
            entry.IntonerLayout,
            IntonerLayoutActivationKind.Pair,
            pair.UserData.UID,
            ref suppressRowClick);
        DrawCompactPairStaffIcon(pair);
    }

    private void DrawCompactIntonerLayoutIcon(
        IntonerLayoutUiState? state,
        IntonerLayoutActivationKind kind,
        string id,
        ref bool suppressRowClick)
    {
        if (state is null || state.Summary is null && !state.ReceiveIntent)
            return;

        ImGui.SameLine();
        DrawCompactIntonerLayoutIconControl(state, kind, id, ref suppressRowClick);
    }

    private float DrawCompactIntonerLayoutIcon(
        IntonerLayoutUiState? state,
        IntonerLayoutActivationKind kind,
        string id,
        float currentRightSide,
        ref bool suppressRowClick)
    {
        if (state is null || state.Summary is null && !state.ReceiveIntent)
            return currentRightSide;

        var spacingX = _compactPairListDrawState.SpacingX;
        var iconSize = _uiSharedService.GetIconSize(FontAwesomeIcon.Cubes);
        var iconX = currentRightSide - iconSize.X;
        ImGui.SameLine(iconX);
        ImGui.AlignTextToFramePadding();
        DrawCompactIntonerLayoutIconControl(state, kind, id, ref suppressRowClick);
        return iconX - spacingX;
    }

    private void DrawCompactIntonerLayoutIconControl(
        IntonerLayoutUiState state,
        IntonerLayoutActivationKind kind,
        string id,
        ref bool suppressRowClick)
    {
        var color = state.IsDegraded
            ? _compactPairListDrawState.Yellow
            : !state.ReceiveIntent
                ? _compactPairListDrawState.PairBlue
                : state.AffectsCurrentLocation == true
                    ? _compactPairListDrawState.Green
                    : UIColors.Get("LightlessGrey");
        var inputEnabled = IsCompactPairListInputEnabled;
        var canInteract = inputEnabled && IntonerLayoutReceiveIntentUi.CanToggle(state);
        using (ImRaii.Disabled(!canInteract))
        {
            _uiSharedService.IconText(FontAwesomeIcon.Cubes, color);
        }

        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        suppressRowClick |= hovered;
        if (hovered && canInteract)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                _ = _intonerLayouts.SetReceiveIntentAsync(new(kind, id), !state.ReceiveIntent);
            }
        }

        if (_uiSharedService.LightlessTooltipReady(
                "intoner_layout_toggle_tooltip",
                hovered,
                delaySeconds: 0.10f))
        {
            var action = IntonerLayoutReceiveIntentUi.FormatToggleAction(state, inputEnabled);
            UiSharedService.DrawLightlessTooltip(
                () => IntonerLayoutUiText.DrawTooltip(_uiSharedService, state, action));
        }
    }

    private void DrawCompactPairWarningIcon(PairUiEntry entry)
    {
        if (entry.ThresholdWarning is not { } warning)
        {
            return;
        }

        ImGui.SameLine();
        _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, _compactPairListDrawState.Yellow);
        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (_uiSharedService.LightlessTooltipReady(warning.TooltipId, hovered, 0.10f))
        {
            _uiSharedService.DrawLightlessTextTooltip(warning.Text, wrapEms: 64f);
        }
    }

    private void DrawCompactPairStaffIcon(Pair pair)
    {
        if (!pair.UserData.IsAdmin && !pair.UserData.IsModerator)
        {
            return;
        }

        ImGui.SameLine();
        var iconId = pair.UserData.IsAdmin ? 67 : 68;
        var roleColor = UIColors.Get(pair.UserData.IsAdmin ? "LightlessAdminText" : "LightlessModeratorText");
        var iconPos = ImGui.GetCursorScreenPos();
        SeStringUtils.RenderIconWithHitbox(iconId, iconPos);
        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (_uiSharedService.LightlessTooltipReady(CompactPairStaffTooltipId, hovered, 0.05f))
        {
            UiSharedService.DrawLightlessTooltip(() =>
            {
                using (ImRaii.PushColor(ImGuiCol.Text, roleColor))
                {
                    ImGui.TextUnformatted(pair.UserData.IsAdmin ? "Official Lightless Developer" : "Official Lightless Moderator");
                }
            });
        }
    }

    private float DrawCompactPairRight(CompactPairRow row, ref bool suppressRowClick)
    {
        var pair = row.Entry.DisplayEntry.Pair;
        var spacingX = _compactPairListDrawState.SpacingX;
        var currentRightSide = _compactPairListDrawState.RightSide;

        currentRightSide = DrawCompactMenuButton(currentRightSide, ref suppressRowClick);
        using (var popup = ImRaii.Popup(CompactFlyoutPopupId))
        {
            if (popup)
            {
                if (IsCompactPairListInputEnabled)
                {
                    _compactPairMenuWidth = _pairListMenus.DrawPairMenu(row.Entry, _compactPairMenuWidth);
                }
                else
                {
                    ImGui.CloseCurrentPopup();
                }
            }
        }

        var pauseIcon = pair.UserPair.OwnPermissions.IsPaused() ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var pauseButtonSize = _uiSharedService.GetIconButtonSize(pauseIcon);
        currentRightSide -= pauseButtonSize.X;
        if (DrawCompactRowIconButton(pauseIcon, currentRightSide, ref suppressRowClick, out var buttonOwnsInput))
        {
            var permissions = pair.UserPair.OwnPermissions;
            if (UiSharedService.CtrlPressed() && !permissions.IsPaused())
            {
                permissions.SetSticky(true);
            }

            permissions.SetPaused(!permissions.IsPaused());
            _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(pair.UserData, permissions));
        }

        if (_uiSharedService.LightlessTooltipReady(CompactPairPauseTooltipId, buttonOwnsInput, 0.08f))
        {
            _uiSharedService.DrawLightlessTextTooltip(GetCompactPairPauseTooltip(pair), wrapEms: 64f);
        }

        currentRightSide -= spacingX;
        currentRightSide = _pairLocationIndicator.Draw(row.Entry, currentRightSide, _compactPairListDrawState.Now, out var locationOwnsInput);
        suppressRowClick |= locationOwnsInput;
        currentRightSide = DrawCompactPairSoundIcon(row.Entry, pair, currentRightSide);
        currentRightSide = DrawCompactPairPermissionIcon(pair, currentRightSide);
        currentRightSide = DrawCompactPairGroupRoleIcon(row, currentRightSide);
        return currentRightSide - spacingX;
    }

    private float DrawCompactPairGroupRoleIcon(CompactPairRow row, float currentRightSide)
    {
        if (row.CurrentGroup is null)
        {
            return currentRightSide;
        }

        var pair = row.Entry.DisplayEntry.Pair;
        var icon = FontAwesomeIcon.None;
        var text = string.Empty;
        if (string.Equals(row.CurrentGroup.OwnerUID, pair.UserData.UID, StringComparison.Ordinal))
        {
            icon = FontAwesomeIcon.Crown;
            text = "User is owner of this syncshell";
        }
        else if (row.CurrentGroup.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var info))
        {
            if (info.IsModerator())
            {
                icon = FontAwesomeIcon.UserShield;
                text = "User is moderator in this syncshell";
            }
            else if (info.IsPinned())
            {
                icon = FontAwesomeIcon.Thumbtack;
                text = "User is pinned in this syncshell";
            }
        }

        if (icon == FontAwesomeIcon.None)
        {
            return currentRightSide;
        }

        var spacingX = _compactPairListDrawState.SpacingX;
        currentRightSide -= _uiSharedService.GetIconSize(icon).X;
        ImGui.SameLine(currentRightSide);
        _uiSharedService.IconText(icon);
        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        _uiSharedService.AttachLightlessTextTooltip(CompactPairGroupRoleTooltipId, hovered, text, delaySeconds: 0.06f, wrapEms: 52f);
        return currentRightSide - spacingX;
    }

    private float DrawCompactPairPermissionIcon(Pair pair, float currentRightSide)
    {
        var permissions = pair.UserPair.OwnPermissions;
        var otherPermissions = pair.UserPair.OtherPermissions;
        var soundsDisabled = permissions.IsDisableSounds() || otherPermissions.IsDisableSounds();
        var animDisabled = permissions.IsDisableAnimations() || otherPermissions.IsDisableAnimations();
        var vfxDisabled = permissions.IsDisableVFX() || otherPermissions.IsDisableVFX();
        var sticky = permissions.IsSticky();
        if (!soundsDisabled && !animDisabled && !vfxDisabled && !sticky)
        {
            return currentRightSide;
        }

        var spacingX = _compactPairListDrawState.SpacingX;
        var icon = sticky ? FontAwesomeIcon.ArrowCircleUp : FontAwesomeIcon.InfoCircle;
        currentRightSide -= _uiSharedService.GetIconSize(icon).X;
        ImGui.SameLine(currentRightSide);
        using (ImRaii.PushColor(ImGuiCol.Text, _compactPairListDrawState.Yellow, soundsDisabled || animDisabled || vfxDisabled))
            _uiSharedService.IconText(icon);

        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (_uiSharedService.LightlessTooltipReady(CompactPairPermissionTooltipId, hovered, 0.08f))
        {
            UiSharedService.DrawLightlessTooltip(() =>
            {
                ImGui.TextUnformatted("Individual User permissions");
                UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
                if (sticky)
                {
                    _uiSharedService.IconText(icon);
                    ImGui.SameLine(40 * ImGuiHelpers.GlobalScale);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Preferred permissions enabled");
                }

                if (soundsDisabled) DrawCompactPermissionTooltipLine(!permissions.IsDisableSounds(), "Sound sync");
                if (animDisabled) DrawCompactPermissionTooltipLine(!permissions.IsDisableAnimations(), "Animation sync");
                if (vfxDisabled) DrawCompactPermissionTooltipLine(!permissions.IsDisableVFX(), "VFX sync");
            });
        }

        return currentRightSide - spacingX;
    }

    private float DrawCompactPairSoundIcon(PairUiEntry entry, Pair pair, float currentRightSide)
    {
        if (!_compactPairListDrawState.ShowRecentSoundActivity || entry.RecentSoundActivity is not { } recentSoundActivity)
        {
            return currentRightSide;
        }

        var spacingX = _compactPairListDrawState.SpacingX;
        currentRightSide -= _uiSharedService.GetIconSize(FontAwesomeIcon.VolumeUp).X;
        ImGui.SameLine(currentRightSide);
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, recentSoundActivity.IsCurrentlyPlaying ? 1.0f : 0.85f))
            _uiSharedService.IconText(FontAwesomeIcon.VolumeUp, _compactPairListDrawState.Green);

        var hovered = IsCompactPairListItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        if (_uiSharedService.LightlessTooltipReady(recentSoundActivity.TooltipId, hovered, 0.08f))
        {
            UiSharedService.DrawLightlessTooltip(() => DrawRecentSoundTooltip(recentSoundActivity));
        }

        if (IsCompactPairListInputEnabled && ImGui.IsItemClicked(ImGuiMouseButton.Left) && UiSharedService.CtrlPressed())
        {
            DisableSoundSyncForPair(pair);
        }

        return currentRightSide - spacingX;
    }

    private static void DrawRecentSoundTooltip(PairUiSoundActivity activity)
    {
        if (activity.IsCurrentlyPlaying)
        {
            ImGui.TextUnformatted("Currently playing");
        }
        else
        {
            ImGui.TextUnformatted($"Played {FormatRecentSoundAge(activity.LastObservedAtUtc)}");
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (activity.SoundLine.Length > 0)
        {
            ImGui.TextUnformatted(activity.SoundLine);
        }

        ImGui.TextUnformatted(activity.SourceLine);
        ImGui.TextUnformatted(activity.PlayCountLine);

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
        ImGui.TextUnformatted(activity.DisableHintLine);
    }

    private void DisableSoundSyncForPair(Pair pair)
    {
        var permissions = pair.UserPair.OwnPermissions;
        permissions.SetSticky(true);
        permissions.SetDisableSounds(true);
        _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(pair.UserData, permissions));
        pair.ClearRecentSoundActivity();
    }

    private static string FormatRecentSoundAge(DateTime observedAtUtc)
    {
        var delta = DateTime.UtcNow - observedAtUtc;
        if (delta <= TimeSpan.FromSeconds(2))
        {
            return "just now";
        }

        if (delta.TotalHours >= 1)
        {
            return $"{Math.Floor(delta.TotalHours).ToString(CultureInfo.InvariantCulture)}h {delta.Minutes:D2}m ago";
        }

        if (delta.TotalMinutes >= 1)
        {
            return $"{Math.Floor(delta.TotalMinutes).ToString(CultureInfo.InvariantCulture)}m {delta.Seconds:D2}s ago";
        }

        return $"{Math.Max(delta.Seconds, 1).ToString(CultureInfo.InvariantCulture)}s ago";
    }

    private static string GetCompactPairPauseTooltip(Pair pair)
    {
        var permissions = pair.UserPair.OwnPermissions;
        if (permissions.IsPaused())
        {
            return "Resume pairing with " + pair.UserData.AliasOrUID;
        }

        if (permissions.IsSticky())
        {
            return "Pause pairing with " + pair.UserData.AliasOrUID;
        }

        return "Pause pairing with " + pair.UserData.AliasOrUID
            + UiSharedService.TooltipSeparator
            + "Hold CTRL to enable preferred permissions while pausing."
            + Environment.NewLine
            + "This will leave this pair paused even if unpausing syncshells including this pair.";
    }

    private string BuildCompactPairTooltip(PairUiEntry entry)
    {
        var builder = new StringBuilder(256);
        var pair = entry.DisplayEntry.Pair;
        var ownPaused = pair.UserPair.OwnPermissions.IsPaused();
        var otherPaused = pair.UserPair.OtherPermissions.IsPaused();
        var maskAsOffline = otherPaused && !ownPaused;
        var displayOnline = pair.IsOnline && !maskAsOffline;
        var displayVisible = pair.IsVisible && !maskAsOffline;
        var aliasOrUid = pair.UserData.AliasOrUID;

        if (ownPaused)
        {
            builder.Append(aliasOrUid);
            builder.Append(" is paused");
        }
        else if (!displayOnline)
        {
            builder.Append(aliasOrUid);
            builder.Append(" is offline");
        }
        else if (displayVisible)
        {
            builder.Append(aliasOrUid);
            builder.Append(" is visible: ");
            builder.Append(pair.PlayerName ?? string.Empty);
            builder.Append(Environment.NewLine);
            builder.Append("Click to target this player");
        }
        else
        {
            builder.Append(aliasOrUid);
            builder.Append(" is online");
        }

        if (pair.IndividualPairStatus == IndividualPairStatus.OneSided)
        {
            builder.Append(UiSharedService.TooltipSeparator);
            builder.Append("User has not added you back");
        }
        else if (pair.IndividualPairStatus == IndividualPairStatus.Bidirectional)
        {
            builder.Append(UiSharedService.TooltipSeparator);
            builder.Append("You are directly Paired");
        }

        AppendCompactPairModInfo(builder, pair.IsPaired,
            pair.GetDisplayRuntimeState(includePerformanceMetrics: true, includeSoundActivity: false));

        var wroteGroupLine = false;
        foreach (var group in entry.Groups)
        {
            var groupNote = _serverManager.GetNoteForGid(group.GID);
            builder.Append(wroteGroupLine ? Environment.NewLine : UiSharedService.TooltipSeparator);
            builder.Append("Paired through ");
            builder.Append(string.IsNullOrEmpty(groupNote) ? group.GroupAliasOrGID : $"{groupNote} ({group.GroupAliasOrGID})");
            wroteGroupLine = true;
        }

        return builder.ToString();
    }

    internal static void AppendCompactPairModInfo(StringBuilder builder, bool isPaired, PairDisplayRuntimeState metrics)
    {
        if (metrics.LastAppliedDataBytes < 0
            && metrics.LastAppliedApproximateVramBytes < 0 && metrics.LastAppliedApproximateEffectiveVramBytes < 0
            && metrics.LastAppliedDataTris < 0 && metrics.LastAppliedApproximateEffectiveTris < 0)
        {
            return;
        }

        builder.Append(UiSharedService.TooltipSeparator);
        if (!isPaired)
        {
            builder.Append("(Last) ");
        }

        builder.Append("Mods Info");
        if (metrics.LastAppliedDataBytes >= 0)
        {
            AppendCompactPairTooltipMetric(builder, "Files Size", UiSharedService.ByteToString(metrics.LastAppliedDataBytes, true));
        }

        if (metrics.LastAppliedApproximateVramBytes >= 0 || metrics.LastAppliedApproximateEffectiveVramBytes >= 0)
        {
            AppendCompactPairTooltipMetric(
                builder,
                "Approx. VRAM Usage",
                metrics.LastAppliedApproximateVramBytes >= 0 ? UiSharedService.ByteToString(metrics.LastAppliedApproximateVramBytes, true) : "n/a",
                metrics.LastAppliedApproximateEffectiveVramBytes >= 0 ? UiSharedService.ByteToString(metrics.LastAppliedApproximateEffectiveVramBytes, true) : null);
        }

        if (metrics.LastAppliedDataTris >= 0 || metrics.LastAppliedApproximateEffectiveTris >= 0)
        {
            AppendCompactPairTooltipMetric(
                builder,
                "Approx. Triangle Count (excl. Vanilla)",
                metrics.LastAppliedDataTris >= 0 ? FormatCompactPairTooltipTriangles(metrics.LastAppliedDataTris) : "n/a",
                metrics.LastAppliedApproximateEffectiveTris >= 0 ? FormatCompactPairTooltipTriangles(metrics.LastAppliedApproximateEffectiveTris) : null);
        }
    }

    private static string FormatCompactPairTooltipTriangles(long count)
        => count > 1000
            ? FormattableString.Invariant($"{count / 1000d:0.0}k")
            : FormattableString.Invariant($"{count}");

    private static void AppendCompactPairTooltipMetric(StringBuilder builder, string label, string value, string? effectiveValue = null)
    {
        builder.Append(Environment.NewLine);
        builder.Append(label);
        builder.Append(": ");
        builder.Append(value);

        if (effectiveValue is null)
        {
            return;
        }

        builder.Append(" (Effective: ");
        builder.Append(effectiveValue);
        builder.Append(')');
    }

    private void SuppressCompactRowClickForLastItem(ref bool suppressRowClick)
        => UiFlatRow.SuppressLastItemInput(ref suppressRowClick, CompactPairListInputHoverFlags);

    private bool DrawCompactRowIconButton(FontAwesomeIcon icon, float cursorX, ref bool suppressRowClick, out bool ownsInput)
    {
        var clicked = UiRowActionButton.DrawHighlightedIcon(_uiSharedService, icon, cursorX, CompactPairListInputHoverFlags, out ownsInput);
        suppressRowClick |= clicked || ownsInput;
        return clicked;
    }

    private void ToggleCompactFolder(CompactFolderRow folder)
    {
        bool open;
        switch (folder.Kind)
        {
            case CompactFolderKind.LightfinderPlayers:
                open = _compactLightfinderPlayersFolderOpen = !_compactLightfinderPlayersFolderOpen;
                break;
            case CompactFolderKind.LightfinderSyncshells:
                open = _compactLightfinderSyncshellsFolderOpen = !_compactLightfinderSyncshellsFolderOpen;
                break;
            default:
                open = !_tagHandler.IsTagOpen(folder.Id);
                _tagHandler.SetTagOpen(folder.Id, open);
                break;
        }

        if (!TryApplyCompactFolderToggle(folder.Id, open))
        {
            InvalidatePairList(immediate: true);
        }
    }

    private bool TryApplyCompactFolderToggle(string id, bool open)
    {
        var source = _pairList.Rows;
        for (var i = 0; i < source.Count; i++)
        {
            if (source[i] is not CompactFolderRow folder || !string.Equals(folder.Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            var next = FindAfterCompactFolder(source, i, folder.Depth);
            int childCapacity = folder.Lightfinder is { } lightfinder
                ? lightfinder.Players.Count + lightfinder.Syncshells.Count
                : folder.DrawEntries.Count + (folder.Groups?.Count ?? 0);
            var rows = new List<CompactPairListRow>(source.Count + (open ? childCapacity : 0));
            AddRows(rows, source, 0, i);
            rows.Add(UpdateCompactFolderCaret(folder, open));
            if (open)
            {
                AddCompactFolderChildren(rows, folder);
            }

            AddRows(rows, source, next, source.Count);
            _pairList = new CompactPairList(rows, _pairList.FolderOrderKeys);
            return true;
        }

        return false;
    }

    private void AddCompactFolderChildren(List<CompactPairListRow> rows, CompactFolderRow folder)
    {
        switch (folder.Kind)
        {
            case CompactFolderKind.Tag:
                AddPairRows(rows, folder.Id, folder.DrawEntries, null, folder.Depth + 1);
                break;
            case CompactFolderKind.LightfinderPlayers or CompactFolderKind.LightfinderSyncshells
                when folder.Lightfinder is { } lightfinder:
                AddLightfinderRows(
                    rows,
                    lightfinder.Players,
                    lightfinder.Syncshells,
                    folder.Depth + 1);
                break;
            case CompactFolderKind.SyncshellBundle:
                foreach (var group in folder.Groups ?? Array.Empty<CompactSyncshellGroup>())
                {
                    AddSyncshellGroup(rows, group, folder.Depth + 1);
                }

                break;
            case CompactFolderKind.SyncshellGroup when folder.Group is not null:
                AddPairRows(rows, folder.Id, folder.DrawEntries, folder.Group, folder.Depth + 1);
                break;
        }
    }

    private CompactFolderRow UpdateCompactFolderCaret(CompactFolderRow row, bool open)
    {
        var icon = GetFolderCaretIcon(open);
        return row with
        {
            CaretIcon = icon,
        };
    }

    private static int FindAfterCompactFolder(IReadOnlyList<CompactPairListRow> rows, int index, int depth)
    {
        var next = index + 1;
        while (next < rows.Count && rows[next].Depth > depth)
        {
            next++;
        }

        return next;
    }

    private static void AddRows(List<CompactPairListRow> target, IReadOnlyList<CompactPairListRow> source, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            target.Add(source[i]);
        }
    }

    private static int CountOnline(IReadOnlyList<PairUiEntry> entries)
    {
        var count = 0;
        foreach (var entry in entries)
        {
            if (entry.IsOnline)
            {
                count++;
            }
        }

        return count;
    }

    private static int CountOnlineDistinct(IReadOnlyList<CompactSyncshellGroup> groups)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var entry in group.DrawEntries)
            {
                if (entry.IsOnline)
                {
                    seen.Add(entry.Ident.UserId);
                }
            }
        }

        return seen.Count;
    }

    private static int CountSyncshellBundlePairs(IReadOnlyList<CompactSyncshellGroup> groups)
    {
        var count = 0;
        foreach (var group in groups)
        {
            count += group.AllEntries.Count;
        }

        return count;
    }

    private static string FormatFolderCount(int count)
        => "[" + count.ToString() + "]";

    private static string FormatFolderCountTooltip(int onlineCount, int totalCount)
        => onlineCount.ToString() + " online"
            + UiSharedService.TooltipSeparator
            + totalCount.ToString() + " total";

    private static string FormatSyncshellBundleCountTooltip(int onlineCount, int totalCount)
        => onlineCount.ToString() + " online in all of your joined syncshells"
            + UiSharedService.TooltipSeparator
            + totalCount.ToString() + " pairs combined in all of your joined syncshells";

    private (FontAwesomeIcon Icon, string? Tooltip) GetSyncshellRoleIndicator(GroupFullInfoDto group)
    {
        if (string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal))
        {
            return (FontAwesomeIcon.Crown, "You are the owner of " + group.GroupAliasOrGID);
        }

        if (group.GroupUserInfo.IsModerator())
        {
            return (FontAwesomeIcon.UserShield, "You are a moderator in " + group.GroupAliasOrGID);
        }

        if (group.GroupUserInfo.IsPinned())
        {
            return (FontAwesomeIcon.Thumbtack, "You are pinned in " + group.GroupAliasOrGID);
        }

        return (FontAwesomeIcon.None, null);
    }

    private static FontAwesomeIcon GetFolderCaretIcon(bool isOpen)
        => isOpen ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight;

    private static bool IsUserPairTag(string id)
        => id is not TagHandler.CustomUnpairedTag
            and not TagHandler.CustomOnlineTag
            and not TagHandler.CustomOfflineTag
            and not TagHandler.CustomVisibleTag
            and not TagHandler.CustomTemporaryTag
            and not TagHandler.CustomAllTag
            and not TagHandler.CustomOfflineSyncshellTag;

    private static CompactSortButtonKind GetTagSortButton(string id)
        => id switch
        {
            TagHandler.CustomVisibleTag => CompactSortButtonKind.Visible,
            TagHandler.CustomOnlineTag => CompactSortButtonKind.Online,
            TagHandler.CustomOfflineTag => CompactSortButtonKind.Offline,
            _ => CompactSortButtonKind.None,
        };

    private static FontAwesomeIcon GetTagFolderIcon(string id)
        => id switch
        {
            TagHandler.CustomUnpairedTag => FontAwesomeIcon.ArrowsLeftRight,
            TagHandler.CustomOnlineTag => FontAwesomeIcon.Link,
            TagHandler.CustomOfflineTag => FontAwesomeIcon.Unlink,
            TagHandler.CustomOfflineSyncshellTag => FontAwesomeIcon.Unlink,
            TagHandler.CustomVisibleTag => FontAwesomeIcon.Eye,
            TagHandler.CustomTemporaryTag => FontAwesomeIcon.Clock,
            TagHandler.CustomAllTag => FontAwesomeIcon.User,
            _ => FontAwesomeIcon.Folder,
        };

    private static string GetTagFolderLabel(string id)
        => id switch
        {
            TagHandler.CustomUnpairedTag => "One-sided Individual Pairs",
            TagHandler.CustomOnlineTag => "Online / Paused by you",
            TagHandler.CustomOfflineTag => "Offline / Paused by other",
            TagHandler.CustomOfflineSyncshellTag => "Offline Syncshell Users",
            TagHandler.CustomVisibleTag => "Visible",
            TagHandler.CustomTemporaryTag => "Temporary",
            TagHandler.CustomAllTag => "Users",
            _ => id,
        };
}
