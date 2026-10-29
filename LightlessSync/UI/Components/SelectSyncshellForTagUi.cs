using LightlessSync.API.Dto.Group;
using LightlessSync.UI.Components.Selection;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Optimization;

namespace LightlessSync.UI.Components;

public class SelectSyncshellForTagUi
{
    private readonly TagHandler _tagHandler;
    private readonly FilteredSelectionModal<GroupFullInfoDto> _modal = new();
    private HashSet<string> _syncshellsInGroup = new(StringComparer.Ordinal);
    private string _tag = string.Empty;

    public SelectSyncshellForTagUi(TagHandler tagHandler)
    {
        _tagHandler = tagHandler;
    }

    public void Draw(IReadOnlyCollection<GroupFullInfoDto> groups)
    {
        if (!_modal.IsOpen)
            return;

        _modal.DrawCheckboxes(
            $"Choose Syncshells for Group {_tag}",
            $"Select syncshells for group {_tag}",
            "##syncshellList",
            groups,
            static group => group.GID,
            ResolveSyncshellName,
            _syncshellsInGroup.Contains,
            AddSyncshellToTag,
            RemoveSyncshellFromTag,
            static (row, filter) => UiSearch.Matches(row.Id, filter));
    }

    public void Open(string tag)
    {
        _syncshellsInGroup = _tagHandler.GetOtherSyncshellsForTag(tag);
        _tag = tag;
        _modal.Open();
    }

    private static string ResolveSyncshellName(GroupFullInfoDto group)
    {
        var name = UiSearch.Normalize(group.GroupAliasOrGID);
        return name.Length == 0 ? group.GID : name;
    }

    private void AddSyncshellToTag(string gid)
    {
        _tagHandler.AddTagToSyncshell(gid, _tag);
        _syncshellsInGroup.Add(gid);
    }

    private void RemoveSyncshellFromTag(string gid)
    {
        _tagHandler.RemoveTagFromSyncshell(gid, _tag);
        _syncshellsInGroup.Remove(gid);
    }
}