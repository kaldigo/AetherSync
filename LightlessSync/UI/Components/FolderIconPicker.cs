using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ImSharp;
using System.Numerics;

namespace LightlessSync.UI.Components;

public sealed class FolderIconPicker
{
    private const int _visibleGridRows = 6;

    private static readonly IconEntry[] _allIcons = BuildIconList();

    private readonly UiSharedService _uiSharedService;
    private readonly List<IconEntry> _filtered = [];
    private string _openPicker = string.Empty;
    private string _search = string.Empty;
    private string _filteredSearch = string.Empty;

    public FolderIconPicker(UiSharedService uiSharedService)
    {
        _uiSharedService = uiSharedService;
        _filtered.AddRange(_allIcons);
    }

    private readonly record struct IconEntry(FontAwesomeIcon Icon, string Name, string SearchName);


    /// <summary>
    /// Draws the folder icon picker UI component.
    /// </summary>
    /// <param name="id">The ID of the icon picker.</param>
    /// <param name="width">The width of the icon picker.</param>
    /// <param name="defaultIcon">The default icon to display.</param>
    /// <param name="current">The currently selected icon.</param>
    /// <param name="setIcon">The action to call when an icon is selected </param>
    public void Draw(string id, float width, FontAwesomeIcon defaultIcon, FontAwesomeIcon? current, Action<FontAwesomeIcon?> setIcon)
    {
        using var idScope = ImRaii.PushId(id);

        var framePadding = ImGui.GetStyle().FramePadding;
        var iconTextGap = 3f * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + framePadding.X);
        ImGui.AlignTextToFramePadding();

        _uiSharedService.IconText(FontAwesomeIcon.Icons);
        ImGui.SameLine(0f, iconTextGap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Folder icon");
        ImGui.SameLine();

        var isOpen = string.Equals(_openPicker, id, StringComparison.Ordinal);
        using (ImRaii.PushId("toggle"))
        {
            if (_uiSharedService.IconButton(current ?? defaultIcon))
            {
                _openPicker = isOpen ? string.Empty : id;
                _search = string.Empty;
                RefreshFilter();
                isOpen = !isOpen;
            }
            UiSharedService.AttachToolTip(isOpen ? "Close the icon picker." : "Pick a different icon for this folder.");
        }

        if (current is not null)
        {
            ImGui.SameLine();
            using var resetId = ImRaii.PushId("reset");
            if (_uiSharedService.IconButton(FontAwesomeIcon.Undo))
            {
                setIcon(null);
            }
            UiSharedService.AttachToolTip("Reset this folder's icon to default.");
        }

        if (!isOpen)
        {
            return;
        }

        ImGui.SetNextItemWidth(MathF.Max(width, 100f));
        if (ImGui.InputTextWithHint("##icon-search", "Search icons...", ref _search, 64))
        {
            RefreshFilter();
        }

        DrawIconGrid(width, setIcon);
    }

    /// <summary>
    /// Draws icon grid for the icon picker.
    /// </summary>
    /// <param name="width">The width of the icon grid.</param>
    /// <param name="setIcon">The action to call when an icon is selected.</param>
    private void DrawIconGrid(float width, Action<FontAwesomeIcon?> setIcon)
    {
        // Calcuate the size of the grid based on the number of icons and the available width
        var style = ImGui.GetStyle();
        var cellSize = ImGui.GetFrameHeight();
        var cellWidth = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Folder).X;

        // Calculate the stride (cell width + spacing) and the total grid width and height
        var stride = cellWidth + style.ItemSpacing.X;
        var gridWidth = MathF.Max(width, stride * 6f);
        var gridHeight = (_visibleGridRows * (cellSize + style.ItemSpacing.Y)) + style.WindowPadding.Y;

        // Create a child window for the icon grid with a border
        using var child = ImRaii.Child("##icon-grid", new Vector2(gridWidth, gridHeight), border: true);
        if (!child)
        {
            return;
        }

        if (_filtered.Count == 0)
        {
            ImGui.TextUnformatted("No icons match your search.");
            return;
        }

        var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + style.ItemSpacing.X) / stride));
        var rowCount = (_filtered.Count + columns - 1) / columns;
        FontAwesomeIcon? picked = null;

        using var clipper = new Im.ListClipper(rowCount, cellSize + style.ItemSpacing.Y);
        while (clipper.Step())
        {
            // Draw the visible rows of icons
            for (var row = clipper.DisplayStart; row < clipper.DisplayEnd; ++row)
            {
                // Draw each row of icons
                for (var column = 0; column < columns; ++column)
                {
                    var index = (row * columns) + column;
                    if (index >= _filtered.Count)
                    {
                        break;
                    }

                    if (column > 0)
                    {
                        ImGui.SameLine();
                    }

                    var entry = _filtered[index];
                    if (_uiSharedService.IconButton(entry.Icon))
                    {
                        picked = entry.Icon;
                    }

                    UiSharedService.AttachToolTip(entry.Name);
                }
            }
        }

        if (picked is { } icon)
        {
            setIcon(icon);
            _openPicker = string.Empty;
        }
    }

    /// <summary>
    /// Refreshes the filtered list of icons based on the current search string
    /// </summary>
    private void RefreshFilter()
    {
        // Remove spaces from the search string for filtering
        var search = _search.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (string.Equals(search, _filteredSearch, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _filteredSearch = search;
        _filtered.Clear();
        if (search.Length == 0)
        {
            _filtered.AddRange(_allIcons);
            return;
        }

        // Filter the icons based on the search string
        foreach (var entry in _allIcons)
        {
            if (entry.SearchName.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                _filtered.Add(entry);
            }
        }
    }

    /// <summary>
    /// Builds a list of all available icons for the icon picker.
    /// </summary>
    /// <returns>An array of icon entries</returns>
    private static IconEntry[] BuildIconList()
    {
        var seen = new HashSet<FontAwesomeIcon>();
        var entries = new List<IconEntry>();
        // For each icon in the Icon enum, create an entry with its name (non-pascal)
        foreach (var icon in Enum.GetValues<FontAwesomeIcon>())
        {
            // Skip the none icon and duplicated (instagram is not supported in the game as its blank) YES ME KNOW ITS OBSOLETE BUT ITS STILL INCLUDED :angry:
            if ((icon == FontAwesomeIcon.None || icon == FontAwesomeIcon.InstagramSquare) || !seen.Add(icon))
            {
                continue;
            }

            var name = icon.ToString();

            entries.Add(new IconEntry(icon, SplitPascalCase(name), name));
        }

        return [.. entries];
    }

    /// <summary>
    /// Splits a PascalCase string into separate words.
    /// </summary>
    /// <param name="name">The PascalCase string to split.</param>
    /// <returns>The split string with spaces.</returns>
    private static string SplitPascalCase(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; ++i)
        {
            // Add a space before uppercase letters that are not at the start of the string
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
            {
                builder.Append(' ');
            }

            builder.Append(name[i]);
        }

        return builder.ToString();
    }
}
