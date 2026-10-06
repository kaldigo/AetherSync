using LightlessSync.UI.Components.Selection;
using LightlessSync.UI.Handlers;

namespace LightlessSync.UI.Components;

public class RenameSyncshellTagUi
{
    private readonly TagHandler _tagHandler;
    private readonly TagRenameModal _modal;
    private string _tag = string.Empty;

    public RenameSyncshellTagUi(TagHandler tagHandler, UiSharedService uiSharedService)
    {
        _tagHandler = tagHandler;
        _modal = new TagRenameModal(uiSharedService);
    }

    public void Draw()
    {
        if (!_modal.IsOpen)
            return;

        _modal.Draw($"Renaming Syncshell Group {_tag}", RenameTag);
    }

    public void Open(string tag)
    {
        _tag = tag;
        _modal.Open(tag);
    }

    public void RenameTag(string oldTag, string newTag)
    {
        _tagHandler.RenameSyncshellTag(oldTag, newTag);
    }
}