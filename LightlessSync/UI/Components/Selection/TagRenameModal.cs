using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;

namespace LightlessSync.UI.Components.Selection;

internal sealed class TagRenameModal(UiSharedService uiSharedService)
{
    private readonly CenteredModal _modal = new();
    private string _desiredName = string.Empty;
    private string _tag = string.Empty;

    public bool IsOpen => _modal.IsOpen;

    public void Open(string tag)
    {
        _tag = tag;
        _desiredName = string.Empty;
        _modal.Open();
    }

    public void Draw(string popupName, Action<string, string> renameTag)
    {
        if (!IsOpen)
            return;

        var minSize = CenteredModal.ScaledViewportHeightSize(300f, 110f);
        var maxSize = CenteredModal.ScaledSize(300f, 110f);
        using var popup = _modal.Begin(popupName, minSize, maxSize);
        if (popup.Success)
            DrawContent(renameTag);
    }

    private void DrawContent(Action<string, string> renameTag)
    {
        ImGui.TextUnformatted($"Renaming {_tag}");
        ImGui.InputTextWithHint("##desiredname", "Enter new group name", ref _desiredName, 20, ImGuiInputTextFlags.None);
        using var disabled = ImRaii.Disabled(string.IsNullOrEmpty(_desiredName));
        if (!uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Rename Group"))
        {
            return;
        }

        renameTag(_tag, _desiredName);
        _modal.Close();
    }
}
