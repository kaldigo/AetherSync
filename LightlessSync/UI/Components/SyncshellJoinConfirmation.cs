using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.Services;
using LightlessSync.UI.FreyjaUI;
using System.Numerics;

namespace LightlessSync.UI.Components;

internal sealed record SyncshellJoinConfirmationRequest(
    GroupJoinInfoDto Info,
    DefaultPermissionsDto Permissions,
    Func<DefaultPermissionsDto, bool, Task<bool>> FinalizeAsync);

internal sealed class SyncshellJoinConfirmation(
    UiSharedService uiSharedService,
    DalamudUtilService dalamudUtil)
{
    public void DrawDetails(
        GroupJoinInfoDto info,
        DefaultPermissionsDto permissions,
        ref bool subscribeToIntonerLayout)
    {
        ImGui.TextUnformatted("Joining");
        ImGui.SameLine();
        ImGui.TextColored(UIColors.Get("LightlessPurple"), info.GroupAliasOrGID);
        ImGui.SameLine();
        ImGui.TextUnformatted("owned by ");
        ImGui.SameLine();
        ImGui.TextColored(UIColors.Get("LightlessPurple"), info.OwnerAliasOrUID);

        ImGuiHelpers.ScaledDummy(10f);
        SectionLabel("Suggested Permissions");
        DrawPermissionChips(info);
        ImGuiHelpers.ScaledDummy(10f);

        if (HasPermissionMismatch(info, permissions))
            DrawPermissionDifferences(info, permissions);
        else
            DrawPermissionMatchNote();

        if (info.IntonerLayoutSummary is { } layout)
        {
            ImGuiHelpers.ScaledDummy(10f);
            DrawIntonerLayoutSummary(
                uiSharedService,
                layout,
                ref subscribeToIntonerLayout,
                dalamudUtil.TerritoryData.Value);
        }
    }

    internal static void DrawIntonerLayoutSummary(
        UiSharedService uiSharedService,
        IntonerLayoutSummaryDto layout,
        ref bool subscribeToIntonerLayout,
        IReadOnlyDictionary<uint, string> territoryNames)
    {
        SectionLabel("Published Intoner Layout");
        var style = new SettingsCardStyle
        {
            TopPadding = 9f,
            BottomPadding = 10f,
            HeaderGap = 5f,
            ContentInsetX = 12f,
            CardGap = 0f,
            AccentWidth = 2f,
            Rounding = 4f,
        };
        var scale = ImGuiHelpers.GlobalScale;
        var cardMin = ImGui.GetCursorScreenPos();
        var cardWidth = ImGui.GetContentRegionAvail().X;
        var inset = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, cardWidth - (inset * 2f));

        using var cards = SettingsCardScope.Push(uiSharedService.SettingsRowTitleFont);
        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(layout.Name, style)));
        ImGui.Indent(inset);

        if (!string.IsNullOrWhiteSpace(layout.Description))
            DrawWrappedText(layout.Description, contentWidth);

        using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
        {
            DrawWrappedText(
                $"{layout.ObjectCount:N0} objects · {layout.ResourceCount:N0} resources · {UiSharedService.ByteToString(layout.TotalResourceBytes)}",
                contentWidth);
        }
        var territories = IntonerLayoutUiText.FormatTerritories(layout, territoryNames);
        using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
            DrawWrappedText(
                territories.Length > 0 ? territories : $"{layout.LocationCount:N0} locations",
                contentWidth);

        var canSubscribe = layout.Availability == IntonerLayoutPublicationAvailability.Available;
        if (!canSubscribe)
            subscribeToIntonerLayout = false;

        ImGuiHelpers.ScaledDummy(3f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(3f);
        using (ImRaii.Disabled(!canSubscribe))
        {
            ImGui.Checkbox("Subscribe", ref subscribeToIntonerLayout);
        }

        if (canSubscribe)
        {
            UiSharedService.AttachToolTip(
                "If subscribed, Lightless will install this syncshell's published layout into Intoner, which will load user-placed furniture and objects in affected areas.");
            using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
                DrawWrappedText("Optional. You can change this later from the syncshell menu.", contentWidth);
        }
        else
        {
            var unavailableReason = GetIntonerLayoutUnavailableReason(layout);
            UiSharedService.AttachToolTip(unavailableReason);
            using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
                DrawWrappedText(unavailableReason, contentWidth);
        }

        ImGui.Unindent(inset);
        ImGui.Dummy(new Vector2(0f, style.BottomPadding * scale));
        var cardMax = new Vector2(cardMin.X + cardWidth, ImGui.GetItemRectMax().Y);
        SettingsCardScope.DrawBackgroundCard(
            layout.Name,
            UIColors.Get("LightlessPurple"),
            cardMin,
            cardMax,
            style);
    }

    private static void DrawWrappedText(string text, float width)
    {
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private static string GetIntonerLayoutUnavailableReason(IntonerLayoutSummaryDto layout)
    {
        var status = layout.Availability == IntonerLayoutPublicationAvailability.Disabled
            ? "This publication is disabled, so it cannot be subscribed to while joining."
            : "The server has not confirmed that this publication is available, so it cannot be subscribed to while joining.";
        return string.IsNullOrWhiteSpace(layout.AvailabilityDisplayReason)
            ? status
            : string.Concat(status, " ", layout.AvailabilityDisplayReason.Trim());
    }

    public bool DrawAction(string label)
    {
        float buttonWidth = ImGui.CalcTextSize(label).X + (35f * ImGuiHelpers.GlobalScale);
        ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - buttonWidth);
        return uiSharedService.IconTextButton(FontAwesomeIcon.Check, label);
    }

    private static void DrawPermissionChips(GroupJoinInfoDto info)
    {
        DrawPermissionChip("Sounds", !info.GroupPermissions.IsPreferDisableSounds());
        ImGui.SameLine();
        DrawPermissionChip("Animations", !info.GroupPermissions.IsPreferDisableAnimations());
        ImGui.SameLine();
        DrawPermissionChip("VFX", !info.GroupPermissions.IsPreferDisableVFX());
    }

    private static void DrawPermissionChip(string label, bool enabled)
    {
        Vector4 background = enabled
            ? new Vector4(0.17f, 0.47f, 0.27f, 0.25f)
            : new Vector4(0.55f, 0.18f, 0.18f, 0.20f);
        Vector4 border = enabled
            ? new Vector4(0.24f, 0.63f, 0.35f, 0.45f)
            : new Vector4(0.70f, 0.24f, 0.24f, 0.40f);

        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(1f, 1f, 1f, 1f)))
        using (ImRaii.PushColor(ImGuiCol.Button, background))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, background))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, background))
        using (ImRaii.PushColor(ImGuiCol.Border, border))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f))
        {
            ImGui.SmallButton($"  {label}  ");
        }
    }

    private void DrawPermissionDifferences(GroupJoinInfoDto info, DefaultPermissionsDto permissions)
    {
        float height = (ImGui.GetTextLineHeightWithSpacing() * 5f) + 60f;

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.18f, 0.14f, 0.04f, 0.35f)))
        using (ImRaii.PushColor(ImGuiCol.Border, new Vector4(0.55f, 0.40f, 0.08f, 0.40f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f)))
        using (var child = ImRaii.Child("##diffbox", new Vector2(-1f, height), true, ImGuiWindowFlags.NoScrollbar))
        {
            if (!child)
                return;

            UiSharedService.ColorText("Your defaults differ from suggested permissions", UIColors.Get("LightlessYellow"));
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(4f);

            using var table = ImRaii.Table("##diffTable", 4, ImGuiTableFlags.PadOuterX);
            if (!table)
                return;

            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 85f);
            ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Suggested", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 80f);

            DrawPermissionDifference("Sounds", !permissions.DisableGroupSounds,
                !info.GroupPermissions.IsPreferDisableSounds(),
                value => permissions.DisableGroupSounds = !value, "sounds");
            DrawPermissionDifference("Animations", !permissions.DisableGroupAnimations,
                !info.GroupPermissions.IsPreferDisableAnimations(),
                value => permissions.DisableGroupAnimations = !value, "anims");
            DrawPermissionDifference("VFX", !permissions.DisableGroupVFX,
                !info.GroupPermissions.IsPreferDisableVFX(),
                value => permissions.DisableGroupVFX = !value, "vfx");
        }
    }

    private void DrawPermissionDifference(string label, bool current, bool suggested, Action<bool> apply, string id)
    {
        if (current == suggested)
            return;

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(" ");
        ImGui.SameLine();
        uiSharedService.BooleanToColoredIcon(current);
        ImGui.SameLine();
        ImGui.TextDisabled(current ? "enabled" : "disabled");

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("→");
        ImGui.SameLine();
        uiSharedService.BooleanToColoredIcon(suggested);
        ImGui.SameLine();
        ImGui.TextDisabled(suggested ? "enabled" : "disabled");

        ImGui.TableNextColumn();
        using var pushId = ImRaii.PushId(id);
        float buttonWidth = ImGui.CalcTextSize("Apply").X + 35f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetColumnWidth() - buttonWidth);
        if (uiSharedService.IconTextButton(FontAwesomeIcon.ArrowRight, "Apply"))
            apply(suggested);
    }

    private static void DrawPermissionMatchNote()
    {
        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.1f, 0.1f, 0.1f, 0.5f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f)))
        using (var child = ImRaii.Child("##matchnote", new Vector2(-1f, 40f), false,
                   ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            if (child)
                ImGui.TextDisabled("Your defaults already match the suggested permissions.");
        }
    }

    private static bool HasPermissionMismatch(GroupJoinInfoDto info, DefaultPermissionsDto permissions)
        => info.GroupPermissions.IsPreferDisableSounds() != permissions.DisableGroupSounds
           || info.GroupPermissions.IsPreferDisableAnimations() != permissions.DisableGroupAnimations
           || info.GroupPermissions.IsPreferDisableVFX() != permissions.DisableGroupVFX;

    private static void SectionLabel(string text)
    {
        ImGui.TextDisabled(text.ToUpperInvariant());
        ImGuiHelpers.ScaledDummy(2f);
    }
}
