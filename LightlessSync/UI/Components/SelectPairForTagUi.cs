using LightlessSync.PlayerData.Pairs;
using LightlessSync.UI.Components.Selection;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Optimization;

namespace LightlessSync.UI.Components;

public class SelectPairForTagUi
{
    private readonly TagHandler _tagHandler;
    private readonly IdDisplayHandler _uidDisplayHandler;
    private readonly FilteredSelectionModal<Pair> _modal = new();
    private HashSet<string> _peopleInGroup = new(StringComparer.Ordinal);
    private string _tag = string.Empty;

    public SelectPairForTagUi(TagHandler tagHandler, IdDisplayHandler uidDisplayHandler)
    {
        _tagHandler = tagHandler;
        _uidDisplayHandler = uidDisplayHandler;
    }

    public void Draw(IReadOnlyList<Pair> pairs)
    {
        if (!_modal.IsOpen)
            return;

        _modal.DrawCheckboxes(
            $"Choose Users for Group {_tag}",
            $"Select users for group {_tag}",
            "##pairList",
            pairs,
            static pair => pair.UserData.UID,
            PairName,
            _peopleInGroup.Contains,
            AddPairToTag,
            RemovePairFromTag,
            static (row, filter) => UiSearch.Matches(row.Name, filter));
    }

    public void Open(string tag)
    {
        _peopleInGroup = _tagHandler.GetOtherUidsForTag(tag);
        _tag = tag;
        _modal.Open();
    }

    private string PairName(Pair pair)
    {
        return _uidDisplayHandler.GetPlayerText(pair).text;
    }

    private void AddPairToTag(string uid)
    {
        _tagHandler.AddPairTagToPairedUid(uid, _tag);
        _peopleInGroup.Add(uid);
    }

    private void RemovePairFromTag(string uid)
    {
        _tagHandler.RemoveTagFromPairedUid(uid, _tag);
        _peopleInGroup.Remove(uid);
    }
}
