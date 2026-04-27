using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using System.Numerics;

namespace LightlessSync.UI.Components.Popup;

public class BanUserPopupHandler : IPopupHandler
{
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private string _banReason = string.Empty;
    private GroupFullInfoDto _group = null!;
    private UserData _reportedUser = null!;

    public BanUserPopupHandler(ApiController apiController, UiSharedService uiSharedService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
    }

    public Vector2 PopupSize => new(500, 250);

    public bool ShowClose => true;

    public void DrawContent()
    {
        UiSharedService.TextWrapped("User " + _reportedUser.AliasOrUID + " will be banned and removed from this Syncshell.");
        ImGui.InputTextWithHint("##banreason", "Ban Reason", ref _banReason, 255);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.UserSlash, "Ban User"))
        {
            ImGui.CloseCurrentPopup();
            var reason = _banReason;
            _ = _apiController.GroupBanUser(new GroupPairDto(_group.Group, _reportedUser), reason);
            _banReason = string.Empty;
        }

        UiSharedService.TextWrapped("The reason will be displayed in the banlist. The current server-side alias if present (Vanity ID) will automatically be attached to the reason.");
    }

    public void Open(OpenBanUserPopupMessage message)
    {
        OpenInternal(message.PairToBan.UserData, message.GroupFullInfoDto);
    }

    public void Open(OpenBanGroupUserPopupMessage message)
    {
        OpenInternal(message.User, message.GroupFullInfo);
    }

    private void OpenInternal(UserData user, GroupFullInfoDto group)
    {
        _reportedUser = user;
        _group = group;
        _banReason = string.Empty;
    }
}