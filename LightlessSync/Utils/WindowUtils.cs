using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using LightlessSync.UI;
using LightlessSync.WebAPI.SignalR.Utils;
using System.Numerics;

namespace LightlessSync.Utils;

public sealed class WindowBuilder
{
    private readonly Window _window;
    private readonly List<TitleBarButton> _titleButtons = new();

    private WindowBuilder(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    public static WindowBuilder For(Window window) => new(window);

    public WindowBuilder AllowPinning(bool allow = true)
    {
        _window.AllowPinning = allow;
        return this;
    }

    public WindowBuilder AllowClickthrough(bool allow = true)
    {
        _window.AllowClickthrough = allow;
        return this;
    }

    public WindowBuilder SetFixedSize(Vector2 size) => SetSizeConstraints(size, size);

    public WindowBuilder SetSizeConstraints(Vector2 min, Vector2 max)
    {
        _window.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = min,
            MaximumSize = max,
        };
        return this;
    }

    public WindowBuilder AddFlags(ImGuiWindowFlags flags)
    {
        _window.Flags |= flags;
        return this;
    }

    public WindowBuilder AddTitleBarButton(FontAwesomeIcon icon, string tooltip, Action onClick, Vector2? iconOffset = null)
    {
        _titleButtons.Add(new TitleBarButton
        {
            Icon = icon,
            IconOffset = iconOffset ?? new Vector2(2, 1),
            Click = _ => onClick(),
            ShowTooltip = () => UiSharedService.AttachToolTip(tooltip),
        });
        return this;
    }

    public Window Apply()
    {
        if (_titleButtons.Count > 0)
            _window.TitleBarButtons = _titleButtons;
        return _window;
    }
}

public static class WindowUtils
{
    public static Vector4 GetUidColor(this ServerState state)
    {
        return state switch
        {
            ServerState.Connecting => UIColors.Get("LightlessYellow"),
            ServerState.Reconnecting => UIColors.Get("DimRed"),
            ServerState.Connected => UIColors.Get("LightlessPurple"),
            ServerState.Disconnected => UIColors.Get("LightlessYellow"),
            ServerState.Disconnecting => UIColors.Get("LightlessYellow"),
            ServerState.Unauthorized => UIColors.Get("DimRed"),
            ServerState.Forbidden => UIColors.Get("DimRed"),
            ServerState.VersionMisMatch => UIColors.Get("DimRed"),
            ServerState.Offline => UIColors.Get("DimRed"),
            ServerState.RateLimited => UIColors.Get("LightlessYellow"),
            ServerState.NoSecretKey => UIColors.Get("LightlessYellow"),
            ServerState.MultiChara => UIColors.Get("LightlessYellow"),
            ServerState.OAuthNotSignedIn => UIColors.Get("LightlessYellow"),
            ServerState.OAuthCharacterNotRegistered => UIColors.Get("LightlessYellow"),
            ServerState.OAuthUidNotAssigned => UIColors.Get("LightlessYellow"),
            ServerState.OAuthUidNotOnAccount => UIColors.Get("LightlessYellow"),
            ServerState.OAuthLoginTokenStale => UIColors.Get("DimRed"),
            ServerState.NoAutoLogon => UIColors.Get("LightlessYellow"),
            _ => UIColors.Get("DimRed"),
        };
    }

    public static string GetUidText(this ServerState state, string displayName)
    {
        return state switch
        {
            ServerState.Reconnecting => "Reconnecting",
            ServerState.Connecting => "Connecting",
            ServerState.Disconnected => "Disconnected",
            ServerState.Disconnecting => "Disconnecting",
            ServerState.Unauthorized => "Unauthorized",
            ServerState.Forbidden => "Account not accepted",
            ServerState.VersionMisMatch => "Version mismatch",
            ServerState.Offline => "Unavailable",
            ServerState.RateLimited => "Rate Limited",
            ServerState.NoSecretKey => "No Secret Key",
            ServerState.MultiChara => "Duplicate Characters",
            ServerState.OAuthNotSignedIn => "Sign-in needed",
            ServerState.OAuthCharacterNotRegistered => "Character not set up",
            ServerState.OAuthUidNotAssigned => "UID Not Selected",
            ServerState.OAuthUidNotOnAccount => "Wrong account",
            ServerState.OAuthLoginTokenStale => "Session expired",
            ServerState.NoAutoLogon => "Auto Login disabled",
            ServerState.Connected => displayName,
            _ => string.Empty,
        };
    }

    public static string GetServerError(this ServerState state, string authFailureMessage)
    {
        return state switch
        {
            ServerState.Connecting => "Attempting to connect to the server.",
            ServerState.Reconnecting => "Connection to server interrupted, attempting to reconnect to the server.",
            ServerState.Disconnected => "You are currently disconnected from the Lightless server.",
            ServerState.Disconnecting => "Disconnecting from the server",
            ServerState.Unauthorized => "Server Response: " + authFailureMessage,
            // Use the server message if provided, otherwise show a generic one
            ServerState.Forbidden => string.IsNullOrEmpty(authFailureMessage)
                ? "The server didn't accept this account. The linked Discord or XIVAuth account may no longer be available, or access to this server may have been restricted. Check your linked account, or contact a moderator if this is unexpected."
                : authFailureMessage + "\n\nIf this is unexpected, contact a moderator.",
            ServerState.Offline => "Your selected Lightless server is currently offline.",
            ServerState.VersionMisMatch =>
                "Your plugin or the server you are connecting to is out of date. Please update your plugin now. If you already did so, contact the server provider to update their server to the latest version.",
            ServerState.RateLimited => "You are rate limited for (re)connecting too often. Disconnect, wait 10 minutes and try again.",
            ServerState.NoSecretKey => "You have no secret key set for this current character. Open Settings -> Service Settings and set a secret key for the current character. You can reuse the same secret key for multiple characters.",
            ServerState.MultiChara => "Your Character Configuration has multiple characters configured with same name and world. You will not be able to connect until you fix this issue. Remove the duplicates from the configuration in Settings -> Service Settings -> Character Management and reconnect manually after.",
            ServerState.OAuthNotSignedIn => "You're not signed in to your Lightless account.",
            ServerState.OAuthCharacterNotRegistered => "This character isn't set up on this Lightless server yet.",
            ServerState.OAuthUidNotAssigned => "No UID has been selected for this character yet.",
            ServerState.OAuthUidNotOnAccount => "This character's UID isn't on the account you're signed in to. Pick one of this account's UIDs, or sign into the correct account.",
            ServerState.OAuthLoginTokenStale => "Your sign-in session expired.",
            ServerState.NoAutoLogon => "This character has automatic login into Lightless disabled. Press the connect button to connect to Lightless.",
            _ => string.Empty,
        };
    }
}
