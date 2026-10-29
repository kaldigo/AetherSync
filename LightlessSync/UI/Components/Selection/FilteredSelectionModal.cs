using Dalamud.Bindings.ImGui;
using LightlessSync.UI.Optimization;

namespace LightlessSync.UI.Components.Selection;

internal sealed class FilteredSelectionModal<TItem>
{
    private readonly CenteredModal _modal = new();
    private readonly UiDerivedListCache<UiSelectionRows.CacheKey, UiSelectionRows.Row<TItem>> _rows = new();
    private string _filter = string.Empty;

    public bool IsOpen => _modal.IsOpen;

    public void Open()
    {
        _filter = string.Empty;
        _rows.Clear();
        _modal.Open();
    }

    public void Draw(
        string popupName,
        string headerText,
        string listId,
        IReadOnlyCollection<TItem> items,
        Func<TItem, string> idSelector,
        Func<TItem, string> nameSelector,
        Action<UiSelectionRows.Row<TItem>, int> drawRow,
        Func<UiSelectionRows.Row<TItem>, string, bool>? matchesFilter = null)
    {
        if (!IsOpen)
            return;

        var minSize = CenteredModal.ScaledViewportHeightSize(300f, 400f);
        var maxSize = CenteredModal.ScaledSize(300f, 1000f);
        using var popup = _modal.Begin(popupName, minSize, maxSize);
        if (!popup.Success)
        {
            if (!IsOpen)
            {
                _filter = string.Empty;
                _rows.Clear();
            }
            return;
        }

        ImGui.TextUnformatted(headerText);
        ImGui.InputTextWithHint("##filter", "Filter", ref _filter, 255, ImGuiInputTextFlags.None);
        var rows = UiSelectionRows.Get(_rows, items, _filter, idSelector, nameSelector, matchesFilter);
        UiVirtualList.DrawRemainingChild(
            listId,
            rows,
            UiVirtualListOptions.Rows(ImGui.GetFrameHeight(), ImGui.GetStyle().ItemSpacing.Y),
            drawRow);
    }

    public void DrawCheckboxes(
        string popupName,
        string headerText,
        string listId,
        IReadOnlyCollection<TItem> items,
        Func<TItem, string> idSelector,
        Func<TItem, string> nameSelector,
        Func<string, bool> selected,
        Action<string> add,
        Action<string> remove,
        Func<UiSelectionRows.Row<TItem>, string, bool>? matchesFilter = null)
        => Draw(
            popupName,
            headerText,
            listId,
            items,
            idSelector,
            nameSelector,
            (row, _) => DrawCheckboxRow(row, selected, add, remove),
            matchesFilter);

    private static void DrawCheckboxRow(
        UiSelectionRows.Row<TItem> row,
        Func<string, bool> selected,
        Action<string> add,
        Action<string> remove)
    {
        var isSelected = selected(row.Id);
        if (!ImGui.Checkbox($"{row.Name}##{row.Id}", ref isSelected))
        {
            return;
        }

        if (isSelected)
        {
            add(row.Id);
            return;
        }

        remove(row.Id);
    }
}
