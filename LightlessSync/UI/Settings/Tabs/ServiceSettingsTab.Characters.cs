using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.UI.FreyjaUI;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed partial class ServiceSettingsTab
{
    private static readonly ActionButtonStyle CharacterEditButtonStyle = new()
    {
        Height = 26f,
        PaddingX = 9f,
        ContentGap = 6f,
        IconBoxSize = 14f,
    };

    private Authentication? _editingCharacter;

    private void DrawCharacterEntryCard(
        ServerStorage selectedServer,
        int serverIndex,
        bool useOauth,
        int entryIndex,
        Authentication item,
        KeyValuePair<ushort, string>[] worlds)
    {
        using var id = ImRaii.PushId("character-entry-" + entryIndex);
        var title = string.IsNullOrWhiteSpace(item.CharacterName)
            ? $"Character Entry {entryIndex + 1}"
            : item.CharacterName;
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var editing = DrawCharacterEntryHeader(title, layout, item);

        DrawCharacterEntryDetails(layout, item, selectedServer, useOauth, entryIndex, worlds, editing);
        DrawCharacterEntryWarnings(layout, item, selectedServer, useOauth);
        DrawCharacterEntryActions(layout, item, serverIndex, editing);

        EndSettingsCard(title, accent, layout);
    }

    private bool DrawCharacterEntryHeader(string title, in SettingsCardLayout layout, Authentication item)
    {
        var editing = ReferenceEquals(_editingCharacter, item);
        var label = editing ? "Done" : "Edit";
        var icon = editing ? FontAwesomeIcon.Check : FontAwesomeIcon.Pen;
        var buttonWidth = ActionButton.CalcWidth(icon, label, CharacterEditButtonStyle);
        var headerRightX = layout.Min.X + layout.Width - (layout.Style.ContentInsetX * layout.Scale);
        var headerY = layout.Min.Y + (layout.Style.TopPadding * layout.Scale);
        var returnPosition = ImGui.GetCursorPos();

        ImGui.SetCursorScreenPos(new Vector2(headerRightX - buttonWidth, headerY));
        if (ActionButton.Draw("edit-character", icon, label, UIColors.Get("LightlessPurple"),
                buttonWidth, styleOverride: CharacterEditButtonStyle))
        {
            editing = !editing;
            _editingCharacter = editing ? item : null;
        }
        UiSharedService.AttachToolTip(editing ? "Changes are saved automatically. Close the editor." : "Edit this character's name, world and account.");
        ImGui.SetCursorPos(returnPosition);

        if (item.WorldId != 0 && !string.IsNullOrWhiteSpace(item.CharacterName)
            && string.Equals(_ctx.DalamudUtilService.GetPlayerName(), item.CharacterName, StringComparison.OrdinalIgnoreCase)
            && _ctx.DalamudUtilService.GetHomeWorldId() == item.WorldId)
        {
            const string status = "Current character";
            var statusSize = StatusPill.CalcSize(status);
            float titleWidth;
            using (_ctx.UiShared.SettingsRowTitleFont.Push())
                titleWidth = ImGui.CalcTextSize(title).X;

            if (titleWidth + statusSize.X + buttonWidth + (24f * layout.Scale) <= layout.ContentWidth)
            {
                ImGui.SetCursorScreenPos(new Vector2(
                    layout.Min.X + (layout.Style.ContentInsetX * layout.Scale) + titleWidth + (12f * layout.Scale),
                    headerY));
                StatusPill.Draw("current-character", status, UIColors.Get("LightlessBlue"));
                ImGui.SetCursorPos(returnPosition);
            }
            else
            {
                SetCardContentStart(layout.ContentStartX);
                StatusPill.Draw("current-character", status, UIColors.Get("LightlessBlue"));
            }
        }

        return editing;
    }

    private void DrawCharacterEntryDetails(
        in SettingsCardLayout layout,
        Authentication item,
        ServerStorage selectedServer,
        bool useOauth,
        int entryIndex,
        KeyValuePair<ushort, string>[] worlds,
        bool editing)
    {
        if (editing)
        {
            SetCardContentStart(layout.ContentStartX);
            UiSharedService.ColorText("Character name", layout.Style.DescriptionColor);
            SetCardContentStart(layout.ContentStartX);
            ImGui.SetNextItemWidth(layout.ContentWidth);
            var name = item.CharacterName ?? string.Empty;
            using (SettingsInput.PushStyle())
            {
                if (ImGui.InputText("##character-name", ref name, 64))
                {
                    item.CharacterName = name;
                    _ctx.ServerConfigurationManager.Save();
                }
            }
        }

        SetCardContentStart(layout.ContentStartX);
        using var cellPadding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f, 2f) * layout.Scale);
        using var table = ImRaii.Table("character-details", 2,
            ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.SizingStretchProp,
            new Vector2(layout.ContentWidth, 0f));
        if (!table)
            return;

        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthStretch, 0.35f);
        ImGui.TableSetupColumn("Authentication", ImGuiTableColumnFlags.WidthStretch, 0.65f);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        UiSharedService.ColorText("World", layout.Style.DescriptionColor);
        ImGui.TableNextColumn();
        UiSharedService.ColorText(useOauth ? "UID" : "Secret key", layout.Style.DescriptionColor);

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var world = worlds.FirstOrDefault(world => world.Key == item.WorldId);
        if (editing)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            _ctx.UiShared.DrawCombo("##character-world", worlds,
                world => world.Value ?? "Select a world...",
                world =>
                {
                    if (item.WorldId != world.Key)
                    {
                        item.WorldId = world.Key;
                        _ctx.ServerConfigurationManager.Save();
                    }
                }, world);
        }
        else
        {
            UiSharedService.TextWrapped(world.Value ?? "Not set");
        }

        ImGui.TableNextColumn();
        var key = selectedServer.SecretKeys.FirstOrDefault(key => key.Key == item.SecretKeyIdx);
        if (!editing)
        {
            var summary = useOauth ? item.UID : GetCharacterSecretKeyName(key);
            UiSharedService.TextWrapped(string.IsNullOrEmpty(summary) ? "Not set" : summary);
        }
        else if (useOauth)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            _ctx.UiShared.DrawUIDComboForAuthentication(entryIndex, item, selectedServer, _logger, showLabel: false);
        }
        else
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            _ctx.UiShared.DrawCombo("##character-secret-key", selectedServer.SecretKeys,
                GetCharacterSecretKeyName,
                key =>
                {
                    if (item.SecretKeyIdx != key.Key)
                    {
                        item.SecretKeyIdx = key.Key;
                        _ctx.ServerConfigurationManager.Save();
                    }
                }, key);
        }
    }

    private static string GetCharacterSecretKeyName(KeyValuePair<int, SecretKey> key)
    {
        if (key.Value is null)
            return "Not set";

        return string.IsNullOrWhiteSpace(key.Value.FriendlyName) ? $"Secret key {key.Key}" : key.Value.FriendlyName;
    }

    private static void DrawCharacterEntryWarnings(
        in SettingsCardLayout layout,
        Authentication item,
        ServerStorage selectedServer,
        bool useOauth)
    {
        var missingCredential = useOauth
            ? !string.IsNullOrEmpty(selectedServer.OAuthToken) && string.IsNullOrEmpty(item.UID)
            : !selectedServer.SecretKeys.ContainsKey(item.SecretKeyIdx);
        if (missingCredential)
        {
            SetCardContentStart(layout.ContentStartX);
            UiSharedService.ColorTextWrapped(useOauth ? "Select a UID for this character." : "Select a secret key for this character.",
                ImGuiColors.DalamudRed, layout.ContentStartX + layout.ContentWidth);
        }

        if (selectedServer.Authentications.Any(other => !ReferenceEquals(other, item)
                && string.Equals(other.CharacterName, item.CharacterName, StringComparison.OrdinalIgnoreCase)
                && other.WorldId == item.WorldId))
        {
            SetCardContentStart(layout.ContentStartX);
            UiSharedService.ColorTextWrapped("Another entry uses this character name and world.",
                ImGuiColors.DalamudRed, layout.ContentStartX + layout.ContentWidth);
        }
    }

    private void DrawCharacterEntryActions(in SettingsCardLayout layout, Authentication item, int serverIndex, bool editing)
    {
        AddSettingsCardSectionSpacing(layout.ContentStartX);
        var isAutoLogin = item.AutoLogin;
        if (UiSharedService.ToggleSwitch("##service-auto-login", ref isAutoLogin))
        {
            item.AutoLogin = isAutoLogin;
            _ctx.ServerConfigurationManager.Save();
        }

        ImGui.SameLine(0f, 10f * layout.Scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Automatically login to Lightless");

        if (editing)
        {
            var deleteWidth = ActionButton.CalcWidth(FontAwesomeIcon.Trash, "Delete Character");
            var deleteStartX = layout.ContentStartX + layout.ContentWidth - deleteWidth;
            var labelEndX = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
            if (labelEndX + (16f * layout.Scale) <= deleteStartX)
                ImGui.SameLine(deleteStartX);
            else
                SetCardContentStart(layout.ContentStartX);

            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete Character", deleteWidth)
                && UiSharedService.CtrlPressed())
            {
                _ctx.ServerConfigurationManager.RemoveCharacterFromServer(serverIndex, item);
                _editingCharacter = null;
            }
            UiSharedService.AttachToolTip("Hold CTRL to delete this entry.");
        }

        SetCardContentStart(layout.ContentStartX);
        UiSharedService.TextWrapped(
            "When enabled and logging into this character in XIV, Lightless will automatically connect to the current service.",
            layout.ContentStartX + layout.ContentWidth, layout.Style.DescriptionColor);
    }
}
