using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.OAuth;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;

namespace LightlessSync.UI.Components;

public sealed class OAuth2StatusPanel
{
    private readonly OAuth2StateService _state;
    private readonly UiSharedService _ui;
    private readonly ApiController _apiController;
    private readonly ServerConfigurationManager _serverManager;

    public OAuth2StatusPanel(
        OAuth2StateService state,
        UiSharedService ui,
        ApiController apiController,
        ServerConfigurationManager serverManager)
    {
        _state = state;
        _ui = ui;
        _apiController = apiController;
        _serverManager = serverManager;
    }

    public void Draw(ServerStorage server, bool verbose, bool centered = false)
    {
        if (!server.UseOAuth2) return;

        _state.EnsureCapabilityFetched(server);
        _state.NotifyPanelVisible(server);

        var indent = ImGui.GetCursorPosX() - ImGui.GetCursorStartPos().X;
        if (indent > 0f) ImGui.Indent(indent);
        try
        {
            DrawInner(server, verbose, centered);
        }
        finally
        {
            if (indent > 0f) ImGui.Unindent(indent);
        }
    }

    internal void Unlink(ServerStorage server) => _state.Unlink(server);

    private void DrawInner(ServerStorage server, bool verbose, bool centered)
    {
        if (_state.GetPendingSignInConfirmation(server) is { } confirmation)
        {
            DrawSignInConfirmation(_state, server, confirmation, centered);
            return;
        }

        var uiState = _state.ComputeState(server);
        switch (uiState)
        {
            case OAuth2UiState.Unknown:
                UiSharedService.TextWrapped("Checking what sign-in methods this server supports…");
                break;

            case OAuth2UiState.Unsupported:
                UiSharedService.ColorTextWrapped("This server doesn't support OAuth sign-in.", ImGuiColors.DalamudRed);
                break;

            case OAuth2UiState.Disconnected:
                DrawDisconnected(server, verbose, centered);
                break;

            case OAuth2UiState.SigningIn:
                DrawSigningIn(server, centered);
                break;

            case OAuth2UiState.LinkedNoUid:
                DrawLinkedNoUid(server, centered);
                break;

            case OAuth2UiState.LinkedWrongUid:
                DrawWrongUid(server, centered);
                break;

            case OAuth2UiState.Linked:
                DrawLinked(server);
                break;

            case OAuth2UiState.Stale:
                DrawStale(server, centered);
                break;
        }

        DrawDiagnosticLine();
    }

    // Used in Diagnostics Tab, basic info panel
    private void DrawDiagnosticLine()
    {
        var snapshot = _apiController.GetAuthDiagnosticSnapshot();
        if (snapshot.LastFailureStatus is null && string.IsNullOrEmpty(snapshot.LastFailureReason)) return;

        ImGui.NewLine();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            ImGui.TextUnformatted(FormatDiagnosticLine(snapshot));
        }
    }

    internal static string FormatDiagnosticLine(AuthDiagnosticSnapshot s)
    {
        if (s.LastFailureStatus is null && string.IsNullOrEmpty(s.LastFailureReason)) return string.Empty;
        var statusText = s.LastFailureStatus is { } status ? $"{(int)status} {status}" : "Network error";
        var reasonText = string.IsNullOrEmpty(s.LastFailureReason) ? string.Empty : $" — {s.LastFailureReason}";
        var ageText = s.TimeSinceLastFailure is { } since ? FormatAgo(since) : "moments ago";
        return $"Last server reply: {statusText}{reasonText} · {ageText}";
    }

    internal static string FormatAgo(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "just now";
        if (t.TotalSeconds < 60) return $"{(int)t.TotalSeconds}s ago";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes}m ago";
        if (t.TotalHours < 24) return $"{(int)t.TotalHours}h ago";
        return $"{(int)t.TotalDays}d ago";
    }

    private void DrawDisconnected(ServerStorage server, bool verbose, bool centered)
    {
        if (verbose)
            UiSharedService.TextWrapped("Sign in to your Lightless account.");

        var cap = _state.GetCapability(server);
        if (cap is null) return;

        bool? centerArg = centered ? true : null;
        const string xivAuthLabel = "Sign in with XIVAuth";
        const string discordLabel = "Sign in with Discord";

        var xivAuth = cap.For(OAuth2Provider.XIVAuth);
        var discord = cap.For(OAuth2Provider.Discord);

        if (xivAuth.IsSupported && discord.IsSupported)
        {
            if (_ui.IconTextButton(FontAwesomeIcon.SignInAlt, xivAuthLabel))
                _ = _state.SignInAsync(server, OAuth2Provider.XIVAuth, GetClickUrlHandling());
            AttachSignInTooltip();
            ImGui.SameLine();
            if (_ui.IconTextButton(FontAwesomeIcon.SignInAlt, discordLabel))
                _ = _state.SignInAsync(server, OAuth2Provider.Discord, GetClickUrlHandling());
            AttachSignInTooltip();
        }
        else if (xivAuth.IsSupported)
        {
            if (_ui.IconTextButton(FontAwesomeIcon.SignInAlt, xivAuthLabel, center: centerArg))
                _ = _state.SignInAsync(server, OAuth2Provider.XIVAuth, GetClickUrlHandling());
            AttachSignInTooltip();
        }
        else if (discord.IsSupported)
        {
            if (_ui.IconTextButton(FontAwesomeIcon.SignInAlt, discordLabel, center: centerArg))
                _ = _state.SignInAsync(server, OAuth2Provider.Discord, GetClickUrlHandling());
            AttachSignInTooltip();
        }
        // else: neither supported (yet) — fall through to the failure-line render below.

        var failure = _state.GetLastSignInFailure(server);
        if (failure is not null)
        {
            UiSharedService.ColorTextWrapped($"Sign-in didn't complete: {failure.Reason}", ImGuiColors.DalamudRed);
        }
    }

    private void DrawSigningIn(ServerStorage server, bool centered)
    {
        UiSharedService.TextWrapped(_state.GetSignInUrlHandling(server) == OAuth2UrlHandling.CopyToClipboard
            ? "Copied the sign-in URL to your clipboard. Open it in a browser to complete sign-in."
            : "Opened a browser window. Complete sign-in there.");
        if (_ui.IconTextButton(FontAwesomeIcon.Ban, "Cancel sign-in", center: centered ? true : null))
            _state.CancelSignIn(server);
    }

    internal static void DrawSignInConfirmation(OAuth2StateService state, ServerStorage server,
        OAuth2SignInConfirmation confirmation, bool centered = false)
    {
        using var id = ImRaii.PushId(confirmation.AttemptId.ToString("N"));
        UiSharedService.TextWrapped("Confirm this is your account before Lightless uses it.");
        UiSharedService.TextWrapped($"{confirmation.Provider.DisplayName()}: {confirmation.AccountName}");
        UiSharedService.TextWrapped(string.IsNullOrEmpty(confirmation.Uid)
            ? "UID: selected after sign-in"
            : $"UID: {confirmation.Uid}");
        UiSharedService.TextWrapped($"Service: {confirmation.ServiceUri}");

        const string confirmLabel = "Confirm account";
        const string cancelLabel = "Cancel";
        if (centered)
        {
            float width = ImGuiHelpers.GetButtonSize(confirmLabel).X + ImGuiHelpers.GetButtonSize(cancelLabel).X
                + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - width) / 2f));
        }
        if (ImGui.Button(confirmLabel)) state.ConfirmSignIn(server, confirmation.AttemptId);
        ImGui.SameLine();
        if (ImGui.Button(cancelLabel)) state.CancelSignIn(server, confirmation.AttemptId);
    }

    private static OAuth2UrlHandling GetClickUrlHandling()
        => UiSharedService.ShiftPressed() ? OAuth2UrlHandling.CopyToClipboard : OAuth2UrlHandling.OpenBrowser;

    private static void AttachSignInTooltip()
        => UiSharedService.AttachToolTip("Opens a browser window to sign in." + UiSharedService.TooltipSeparator
            + "Hold SHIFT and click to copy the sign-in link to your clipboard instead.");

    private void DrawLinkedNoUid(ServerStorage server, bool centered)
    {
        var fetchState = _state.GetUidFetchState(server);

        var username = _state.GetLinkedUsername(server) ?? "<unknown>";
        var providerName = (_state.GetLinkedProvider(server) ?? OAuth2Provider.XIVAuth).DisplayName();

        if (fetchState is null or UidFetchState.InFlight)
        {
            UiSharedService.TextWrapped("Loading your UIDs from the server…");
            return;
        }

        if (fetchState is UidFetchState.Failed)
        {
            UiSharedService.ColorTextWrapped("Couldn't fetch your UIDs from the server.", ImGuiColors.DalamudRed);
            if (_ui.IconTextButton(FontAwesomeIcon.Sync, "Retry"))
                _ = _state.RefreshUidsAsync(server);
            return;
        }

        var uids = ((UidFetchState.Loaded)fetchState).Uids;

        if (uids.Count == 0)
        {
            UiSharedService.ColorTextWrapped($"No UIDs are linked to your {providerName} account on this server.", ImGuiColors.DalamudRed);
            ImGui.NewLine();
            UiSharedService.ColorTextWrapped("If this is the wrong account, sign out and sign in again.", ImGuiColors.DalamudRed);
            ImGui.NewLine();
            UiSharedService.TextWrapped($"Signed in as {username}");
            DrawAccountActions(server);
            return;
        }

        ImGui.TextUnformatted("Pick a UID for this character.");

        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var comboWidth = MathF.Min(ImGui.GetContentRegionAvail().X, 260f * scale);
        if (centered)
        {
            var contentMin = ImGui.GetWindowContentRegionMin().X;
            var contentMax = ImGui.GetWindowContentRegionMax().X;
            var windowCenter = (contentMin + contentMax) * 0.5f;
            ImGui.SetCursorPosX(windowCenter - comboWidth * 0.5f);
        }

        var auth = _state.GetCurrentCharacterAuth(server);
        var current = auth?.UID ?? string.Empty;
        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo("##uidPicker", current))
        {
            foreach (var uid in uids)
            {
                var selected = string.Equals(uid, current, StringComparison.Ordinal);
                if (ImGui.Selectable(uid, selected))
                    _state.SetUidForCurrentCharacter(server, uid);
                var inUseBy = _state.GetCharactersUsingUid(server, uid);
                UiSharedService.AttachToolTip(inUseBy.Count > 0
                    ? "Used by:\n" + string.Join('\n', inUseBy)
                    : "Not assigned to any character yet.");
            }
            ImGui.EndCombo();
        }

        UiSharedService.TextWrapped("Each UID has its own syncshells and pairs.");
        UiSharedService.TextWrapped("Multiple characters can use the same UID.");

        ImGui.NewLine();

        UiSharedService.TextWrapped($"Signed in as {username}");
        DrawAccountActions(server);
    }

    private void DrawWrongUid(ServerStorage server, bool centered)
    {
        var username = _state.GetLinkedUsername(server) ?? "<unknown>";
        var current = _state.GetCurrentCharacterAuth(server)?.UID ?? string.Empty;

        UiSharedService.ColorTextWrapped(
            $"This character is set to UID {current}, which isn't on this account.",
            ImGuiColors.DalamudRed);
        ImGui.NewLine();

        var uids = _state.GetCachedUids(server) ?? [];
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var comboWidth = MathF.Min(ImGui.GetContentRegionAvail().X, 260f * scale);
        if (centered)
        {
            var contentMin = ImGui.GetWindowContentRegionMin().X;
            var contentMax = ImGui.GetWindowContentRegionMax().X;
            ImGui.SetCursorPosX((contentMin + contentMax) * 0.5f - comboWidth * 0.5f);
        }

        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo("##uidPickerWrong", string.Empty))
        {
            foreach (var uid in uids)
            {
                if (ImGui.Selectable(uid, string.Equals(uid, current, StringComparison.Ordinal)))
                    _state.SetUidForCurrentCharacter(server, uid);
                var inUseBy = _state.GetCharactersUsingUid(server, uid);
                UiSharedService.AttachToolTip(inUseBy.Count > 0
                    ? "Used by:\n" + string.Join('\n', inUseBy)
                    : "Not assigned to any character yet.");
            }
            ImGui.EndCombo();
        }

        ImGui.NewLine();
        UiSharedService.TextWrapped($"Signed in as {username}");
        DrawAccountActions(server);
    }

    private void DrawLinked(ServerStorage server)
    {
        var username = _state.GetLinkedUsername(server) ?? "<unknown>";
        var auth = _state.GetCurrentCharacterAuth(server);
        var uid = auth?.UID ?? string.Empty;
        var shortUid = uid.Length > 12 ? uid[..12] + "…" : uid;

        UiSharedService.TextWrapped($"Linked as {username} · UID {shortUid}");
        DrawAccountActions(server);
    }

    private void DrawAccountActions(ServerStorage server)
    {
        if (ImGui.SmallButton("Refresh"))
            _ = _state.RefreshUidsAsync(server);
        UiSharedService.AttachToolTip("Refresh your UID list from the server.");

        ImGui.SameLine();
        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
        {
            if (ImGui.SmallButton("Renew"))
                _ = _state.RenewTokenAsync(server);
        }
        UiSharedService.AttachToolTip("Force-renew your sign-in token." + UiSharedService.TooltipSeparator
            + "Normally this happens automatically. Hold CTRL and click to force a refresh.");

        ImGui.SameLine();
        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
        {
            if (ImGui.SmallButton("Sign out"))
                Unlink(server);
        }
        UiSharedService.AttachToolTip("Sign out of your Lightless account on this server." + UiSharedService.TooltipSeparator
            + "Hold CTRL and click to sign out. You'll need to sign in again to use Lightless.");
    }

    private void DrawStale(ServerStorage server, bool centered)
    {
        var provider = _state.GetLinkedProvider(server) ?? OAuth2Provider.XIVAuth;
        var providerName = provider.DisplayName();
        ImGui.TextColored(ImGuiColors.DalamudRed, $"{providerName} session expired. Sign in again.");
        if (_ui.IconTextButton(FontAwesomeIcon.SignInAlt, $"Sign in with {providerName}", center: centered ? true : null))
        {
            var urlHandling = GetClickUrlHandling();
            Unlink(server);
            _ = _state.SignInAsync(server, provider, urlHandling);
        }
        AttachSignInTooltip();
    }

    public BannerButton? CreateSignInBannerButton(ServerStorage server, bool signInAgain)
    {
        // this is a bit tricky: as part of rendering the sign-in button, we make sure
        // capability fetch has actually happened (retry it now)
        // otherwise, there are edge cases with transient network failures potentially
        // leading to a sign-in button that does not work
        _state.EnsureCapabilityFetched(server);
        _state.NotifyPanelVisible(server);

        var cap = _state.GetCapability(server);
        if (cap is { SupportsNone: true }) return null;

        var provider = ChooseProviderForSignIn(server, signInAgain);

        return new BannerButton(
            "oauth-signin",
            FontAwesomeIcon.SignInAlt,
            UiSharedService.GetBoolColor(input: true),
            () => _ = _state.SignInAsync(server, provider))
        {
            Text = $"Sign in with {provider.DisplayName()}",
            TooltipText = $"Open the browser to sign in with {provider.DisplayName()}.",
        };
    }

    public BannerButton CreateAddCharacterBannerButton(ServerStorage server)
    {
        _state.EnsureCapabilityFetched(server);
        _state.NotifyPanelVisible(server);

        return new BannerButton(
            "oauth-add-character",
            FontAwesomeIcon.UserPlus,
            UiSharedService.GetBoolColor(input: true),
            () => _serverManager.AddCurrentCharacterToServer())
        {
            Text = "Add this character",
            TooltipText = "Register your current character on this server so you can assign a UID.",
        };
    }

    // Pick the provider for sign-in. If the server returns that the user's preferred is unsupported,
    // we fall back to the other option. I dunno if this will ever be useful - maybe if we have to
    // turn off Discord or XIVAuth support in haste?
    private OAuth2Provider ChooseProviderForSignIn(ServerStorage server, bool signInAgain)
    {
        OAuth2Provider preferred;
        if (signInAgain)
        {
            preferred = _state.GetLinkedProvider(server) ?? AuthProviderToOAuth2(server.AuthProvider);
        }
        else
        {
            preferred = AuthProviderToOAuth2(server.AuthProvider);
        }

        var cap = _state.GetCapability(server);
        if (cap is not null && cap.For(preferred).IsUnsupported)
        {
            var other = preferred == OAuth2Provider.Discord ? OAuth2Provider.XIVAuth : OAuth2Provider.Discord;
            if (cap.For(other).IsSupported) return other;
        }
        return preferred;
    }

    private static OAuth2Provider AuthProviderToOAuth2(AuthProvider configured) => configured switch
    {
        AuthProvider.XIVAuth => OAuth2Provider.XIVAuth,
        _                    => OAuth2Provider.Discord,
    };
}
