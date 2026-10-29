using LightlessSync.PlayerData.Pairs;
using LightlessSync.UI.Components.Selection;
using LightlessSync.UI.Handlers;

namespace LightlessSync.UI.Components;

public class SelectTagForPairUi
{
    private readonly TagHandler _tagHandler;
    private readonly IdDisplayHandler _uidDisplayHandler;
    private readonly TagMembershipPopup<Pair> _popup;

    public SelectTagForPairUi(TagHandler tagHandler, IdDisplayHandler uidDisplayHandler, UiSharedService uiSharedService)
    {
        _tagHandler = tagHandler;
        _uidDisplayHandler = uidDisplayHandler;
        _popup = new TagMembershipPopup<Pair>(uiSharedService);
    }

    public void Draw()
    {
        if (!_popup.IsOpen)
            return;

        _popup.Draw(
            pair => $"Choose Groups for {PairName(pair)}",
            PairName,
            _tagHandler.GetAllPairTagsSorted,
            static pair => pair.UserData.UID,
            "groups-pair",
            HasPairTag,
            AddPairTag,
            RemovePairTag,
            _tagHandler.AddPairTag,
            IsValidPairTag);
    }

    public void Open(Pair pair)
    {
        _popup.Open(pair);
    }

    private string PairName(Pair pair)
    {
        return _uidDisplayHandler.GetPlayerText(pair).text;
    }

    private bool HasPairTag(Pair pair, string tag)
        => _tagHandler.HasPairTag(pair.UserData.UID, tag);

    private void AddPairTag(Pair pair, string tag)
        => _tagHandler.AddPairTagToPairedUid(pair.UserData.UID, tag);

    private void RemovePairTag(Pair pair, string tag)
        => _tagHandler.RemoveTagFromPairedUid(pair.UserData.UID, tag);

    private static bool IsValidPairTag(string tag)
        => tag is not (TagHandler.CustomOfflineTag or TagHandler.CustomOnlineTag or TagHandler.CustomVisibleTag);
}
