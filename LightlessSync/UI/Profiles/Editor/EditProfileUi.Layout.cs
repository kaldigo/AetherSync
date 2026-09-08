using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private static readonly ProfileEditorPageDefinition[] EditorPages =
    [
        new(ProfileEditorPage.Media, FontAwesomeIcon.Images, "Media", "Images that are used by the profiles."),
        new(ProfileEditorPage.About, FontAwesomeIcon.Edit, "About", "Change the profile description and tags."),
        new(ProfileEditorPage.Appearance, FontAwesomeIcon.Palette, "Appearance", "Customize the appearance of the profiles."),
        new(ProfileEditorPage.WhereAndWhen, FontAwesomeIcon.LocationArrow, "Where & When", "Share your world, time zone, and housing details."),
        new(ProfileEditorPage.Visibility, FontAwesomeIcon.Eye, "Visibility", "Change how this profile is shown to other users."),
        new(ProfileEditorPage.Vanity, FontAwesomeIcon.Star, "Vanity", "Lightless vanity features.", UserOnly: true),
        new(ProfileEditorPage.Guidelines, FontAwesomeIcon.InfoCircle, "Guidelines", "Content rules regarding profiles and their use."),
    ];

    private ProfileEditorPage _selectedUserPage = ProfileEditorPage.Media;
    private ProfileEditorPage _selectedGroupPage = ProfileEditorPage.Media;

    private void DrawUserEditor(LightlessUserProfileData profile, float scale)
    {
        if (!profile.IsModerationDisabled && profile.State == ProfileDataState.Ready)
            SyncProfileState(profile);

        DrawEditorShell(
            "Your profile",
            ref _selectedUserPage,
            scale,
            userProfile: profile);
    }

    private void DrawGroupEditorLayout(LightlessGroupProfileData profile, float scale)
    {
        DrawEditorShell(
            "Syncshell profile",
            ref _selectedGroupPage,
            scale,
            groupProfile: profile);
    }

    private void DrawEditorShell(
        string navigationTitle,
        ref ProfileEditorPage selectedPage,
        float scale,
        LightlessUserProfileData? userProfile = null,
        LightlessGroupProfileData? groupProfile = null)
    {
        bool isGroup = groupProfile is not null;
        if (isGroup && selectedPage == ProfileEditorPage.Vanity)
            selectedPage = ProfileEditorPage.Media;

        var accent = UIColors.Get("LightlessPurple");
        var navigationBackground = new Vector4(accent.X, accent.Y, accent.Z, 0.045f);
        var border = new Vector4(accent.X, accent.Y, accent.Z, 0.16f);
        var style = ImGui.GetStyle();
        float navigationWidth = 148f * scale;
        float contentWidth = MathF.Max(
            1f,
            ImGui.GetContentRegionAvail().X - navigationWidth - style.ItemSpacing.X);

        using var childBorder = ImRaii.PushColor(ImGuiCol.Border, border);
        using var childRounding = ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 5f * scale);
        using var navigationColor = ImRaii.PushColor(ImGuiCol.ChildBg, navigationBackground);
        bool pageChanged = false;
        using (var navigation = ImRaii.Child(
            "##ProfileEditorNavigation",
            new Vector2(navigationWidth, -1f),
            true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (navigation)
                pageChanged = DrawEditorNavigation(navigationTitle, isGroup, ref selectedPage, accent, scale);
        }

        ImGui.SameLine();

        using var contentColor = ImRaii.PushColor(ImGuiCol.ChildBg, style.Colors[(int)ImGuiCol.WindowBg]);
        using (var content = ImRaii.Child("##ProfileEditorContent", new Vector2(contentWidth, -1f), true))
        {
            if (!content)
                return;

            if (pageChanged)
                ImGui.SetScrollY(0f);

            ProfileEditorPageDefinition definition = GetPageDefinition(selectedPage);
            DrawEditorPageHeader(definition, accent, scale);
            if (groupProfile is not null)
                DrawGroupEditorPage(groupProfile, selectedPage, scale);
            else if (userProfile is not null)
                DrawUserEditorPage(userProfile, selectedPage, scale);
        }
    }

    private bool DrawEditorNavigation(
        string title,
        bool isGroup,
        ref ProfileEditorPage selectedPage,
        Vector4 accent,
        float scale)
    {
        bool changed = false;
        ImGui.TextDisabled(title);
        ImGui.Separator();
        ImGui.Dummy(new Vector2(0f, 4f * scale));

        bool separatedSecondaryPages = false;
        using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(8f, 7f) * scale);
        foreach (ProfileEditorPageDefinition page in EditorPages)
        {
            if (isGroup && page.UserOnly)
                continue;

            if (!separatedSecondaryPages && page.Page is ProfileEditorPage.Vanity or ProfileEditorPage.Guidelines)
            {
                ImGui.Dummy(new Vector2(0f, 5f * scale));
                ImGui.Separator();
                ImGui.Dummy(new Vector2(0f, 5f * scale));
                separatedSecondaryPages = true;
            }

            bool selected = page.Page == selectedPage;
            using var selectedButton = selected
                ? ImRaii.PushColor(ImGuiCol.Button, new Vector4(accent.X, accent.Y, accent.Z, 0.42f))
                : null;
            using var selectedHover = selected
                ? ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(accent.X, accent.Y, accent.Z, 0.52f))
                : null;
            using var selectedActive = selected
                ? ImRaii.PushColor(ImGuiCol.ButtonActive, new Vector4(accent.X, accent.Y, accent.Z, 0.62f))
                : null;

            if (_uiSharedService.IconTextButton(
                page.Icon,
                $"{page.Label}##ProfileEditorNavigation{page.Page}",
                ImGui.GetContentRegionAvail().X))
            {
                selectedPage = page.Page;
                changed = true;
            }
        }

        return changed;
    }

    private void DrawEditorPageHeader(
        ProfileEditorPageDefinition definition,
        Vector4 accent,
        float scale)
    {
        _uiSharedService.IconText(definition.Icon, accent);
        ImGui.SameLine();
        ImGui.TextUnformatted(definition.Label);

        ImGui.TextDisabled(definition.Description);
        ImGui.Dummy(new Vector2(0f, 3f * scale));
        ImGui.Separator();
        ImGui.Dummy(new Vector2(0f, 7f * scale));
    }

    private void DrawUserEditorPage(LightlessUserProfileData profile, ProfileEditorPage page, float scale)
    {
        if (page == ProfileEditorPage.Guidelines)
        {
            DrawGuidelinesSection();
            return;
        }

        if (page == ProfileEditorPage.Vanity)
        {
            DrawVanitySectionInterface(scale);
            return;
        }

        if (profile.IsModerationDisabled)
        {
            DrawSectionHeader("Moderation status", scale);
            UiSharedService.ColorTextWrapped(profile.Description, UIColors.Get("DimRed"));
            return;
        }

        if (!DrawProfileAvailability(profile.State, scale))
            return;

        switch (page)
        {
            case ProfileEditorPage.Media:
                DrawUserMediaPage(scale);
                break;
            case ProfileEditorPage.About:
                DrawAboutPage(isGroup: false, scale);
                break;
            case ProfileEditorPage.Appearance:
                DrawSectionHeader("Colors", scale);
                if (_profileColorsInitialized)
                    DrawProfileColorControls(scale);
                DrawSectionSpacing(scale);
                DrawSectionHeader("Portrait frame", scale);
                DrawProfileFrameControls(profile, ProfileFrameKind.Portrait);
                DrawSectionSpacing(scale);
                DrawSectionHeader("Quick profile frame", scale);
                DrawProfileFrameControls(profile, ProfileFrameKind.QuickProfile);
                DrawSectionSpacing(scale);
                DrawSectionHeader("Layout", scale);
                DrawProfileLayoutControls(profile);
                break;
            case ProfileEditorPage.WhereAndWhen:
                DrawWhereAndWhenPage(isGroup: false, scale);
                break;
            case ProfileEditorPage.Visibility:
                DrawSectionHeader("Content visibility", scale);
                DrawProfileVisibilityControls();
                DrawSectionSpacing(scale);
                DrawSectionHeader("Default opening", scale);
                DrawProfileOpenModeControls(profile);
                break;
            case ProfileEditorPage.Vanity:
            case ProfileEditorPage.Guidelines:
                break;
        }
    }

    private void DrawUserMediaPage(float scale)
    {
        DrawSectionHeader("Avatar", scale);
        DrawProfileImageControls();
        DrawSectionSpacing(scale);
        DrawSectionHeader("Banner", scale);
        DrawProfileBannerControls();
        DrawSectionSpacing(scale);
        DrawSectionHeader("Portrait", scale);
        DrawProfilePortraitControls();
    }

    private void DrawGroupEditorPage(LightlessGroupProfileData profile, ProfileEditorPage page, float scale)
    {
        if (page == ProfileEditorPage.Guidelines)
        {
            DrawGuidelinesSection();
            return;
        }

        if (profile.IsModerationDisabled)
        {
            DrawSectionHeader("Moderation status", scale);
            UiSharedService.ColorTextWrapped(profile.Description, UIColors.Get("DimRed"));
            return;
        }

        if (!DrawProfileAvailability(profile.State, scale))
            return;

        switch (page)
        {
            case ProfileEditorPage.Media:
                DrawSectionHeader("Avatar", scale);
                DrawGroupProfileImageControls();
                DrawSectionSpacing(scale);
                DrawSectionHeader("Banner", scale);
                DrawGroupProfileBannerControls();
                break;
            case ProfileEditorPage.About:
                DrawAboutPage(isGroup: true, scale);
                break;
            case ProfileEditorPage.Appearance:
                DrawSectionHeader("Colors", scale);
                if (_groupColorsInitialized)
                    DrawGroupProfileColorControls();
                break;
            case ProfileEditorPage.WhereAndWhen:
                DrawWhereAndWhenPage(isGroup: true, scale);
                break;
            case ProfileEditorPage.Visibility:
                DrawSectionHeader("Content visibility", scale);
                DrawGroupProfileVisibilityControls();
                break;
            case ProfileEditorPage.Guidelines:
            case ProfileEditorPage.Vanity:
                break;
        }
    }

    private void DrawAboutPage(bool isGroup, float scale)
    {
        DrawSectionHeader("Description", scale);
        DrawProfileDescriptionEditor(isGroup, scale);

        DrawSectionSpacing(scale);
        DrawSectionHeader("Tags", scale);
        if (isGroup)
            DrawGroupProfileTagsEditor(scale);
        else
            DrawProfileTagsEditor(scale);
    }

    private void DrawWhereAndWhenPage(bool isGroup, float scale)
    {
        DrawSectionHeader("World and server", scale);
        if (isGroup)
            DrawGroupProfileWorldControls();
        else
            DrawProfileWorldControls(scale);

        DrawSectionSpacing(scale);
        DrawSectionHeader("Time zone", scale);
        if (isGroup)
            DrawGroupProfileTimeControls();
        else
            DrawProfileTimeControls(scale);

        DrawSectionSpacing(scale);
        DrawSectionHeader("House address", scale);
        if (isGroup)
            DrawGroupProfileHousingControls();
        else
            DrawProfileHousingControls(scale);
    }

    private void DrawGuidelinesSection()
    {
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(1f, 2f)))
        {
            _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), "Paired and unpaused users can only see your profile's images, tags, and description.");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "Reports of profiles currently are handled through modmail tickets in the Discord server.");
            _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "Do NOT upload illegal, obscene, exploitative, or sexual content involving minors or Lalafells.");
            _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "Do NOT use slurs or severely abusive language.");
            _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "Please don't misuse any of the provided features from profiles. This very pre-eminently includes the features that allow much more expressive customization like profile frames, these features will be under a much more intense scrutiny regarding abuse. ");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "Confirmed violations WILL permanently disable the profile or even terminate the associated account. Staff moderation decisions are final.");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessBlue"), "Mark the profile as NSFW when its images or description require it.");
        }
    }

    private static ProfileEditorPageDefinition GetPageDefinition(ProfileEditorPage page)
    {
        foreach (ProfileEditorPageDefinition definition in EditorPages)
        {
            if (definition.Page == page)
                return definition;
        }

        return EditorPages[0];
    }

    private static void DrawSectionSpacing(float scale)
        => ImGui.Dummy(new Vector2(0f, 12f * scale));

    private readonly record struct ProfileEditorPageDefinition(
        ProfileEditorPage Page,
        FontAwesomeIcon Icon,
        string Label,
        string Description,
        bool UserOnly = false);

    private enum ProfileEditorPage
    {
        Media,
        About,
        Appearance,
        WhereAndWhen,
        Visibility,
        Vanity,
        Guidelines
    }
}
