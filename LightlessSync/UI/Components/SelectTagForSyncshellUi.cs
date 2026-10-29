using LightlessSync.API.Dto.Group;
using LightlessSync.UI.Components.Selection;
using LightlessSync.UI.Handlers;

namespace LightlessSync.UI.Components;

public class SelectTagForSyncshellUi
{
    private readonly TagHandler _tagHandler;
    private readonly TagMembershipPopup<GroupFullInfoDto> _popup;

    public SelectTagForSyncshellUi(TagHandler tagHandler, UiSharedService uiSharedService)
    {
        _tagHandler = tagHandler;
        _popup = new TagMembershipPopup<GroupFullInfoDto>(uiSharedService);
    }

    public void Draw()
    {
        if (!_popup.IsOpen)
            return;

        _popup.Draw(
            static group => $"Choose Groups for {group.GroupAliasOrGID}",
            static group => group.GroupAliasOrGID,
            _tagHandler.GetAllSyncshellTagsSorted,
            static group => group.GID,
            "groups-syncshell",
            HasSyncshellTag,
            AddSyncshellTag,
            RemoveSyncshellTag,
            _tagHandler.AddSyncshellTag);
    }

    public void Open(GroupFullInfoDto group)
    {
        _popup.Open(group);
    }

    private bool HasSyncshellTag(GroupFullInfoDto group, string tag)
        => _tagHandler.HasSyncshellTag(group.GID, tag);

    private void AddSyncshellTag(GroupFullInfoDto group, string tag)
        => _tagHandler.AddTagToSyncshell(group.GID, tag);

    private void RemoveSyncshellTag(GroupFullInfoDto group, string tag)
        => _tagHandler.RemoveTagFromSyncshell(group.GID, tag);
}
