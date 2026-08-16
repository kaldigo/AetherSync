using LightlessSync.API.Data;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

internal static class ProfileEditorPreviewStore
{
    private static readonly Lock StoreLock = new();
    private static string? _activeKey;
    private static UserProfilePreview? _userPreview;
    private static GroupProfilePreview? _groupPreview;

    public static void Enable(string key)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, key, StringComparison.Ordinal))
        {
            _userPreview = null;
            _groupPreview = null;
        }

        _activeKey = key;
    }

    public static void Disable(string key)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, key, StringComparison.Ordinal))
            return;

        _activeKey = null;
        _userPreview = null;
        _groupPreview = null;
    }

    public static void SetUser(
        UserData user,
        ProfileImageOverride avatarImage,
        ProfileImageOverride bannerImage,
        ProfileImageOverride portraitImage,
        ProfileImageOverride portraitFrameImage,
        ProfileEditorSettings settings,
        ProfilePresentation presentation,
        ProfileImageOverride quickProfileFrameImage = default)
    {
        using var _ = StoreLock.EnterScope();
        if (string.Equals(_activeKey, user.UID, StringComparison.Ordinal))
            _userPreview = new UserProfilePreview(
                user,
                avatarImage,
                bannerImage,
                portraitImage,
                portraitFrameImage,
                quickProfileFrameImage,
                CreateProfileColors(settings.Colors),
                settings,
                presentation);
    }

    public static LightlessUserProfileData Apply(string uid, LightlessUserProfileData profile)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, uid, StringComparison.Ordinal) || _userPreview is not { } preview)
            return profile;

        return profile with
        {
            AvatarImage = preview.AvatarImage.Apply(profile.AvatarImage),
            BannerImage = preview.BannerImage.Apply(profile.BannerImage),
            PortraitImage = preview.PortraitImage.Apply(profile.PortraitImage),
            PortraitFrameImage = preview.PortraitFrameImage.Apply(profile.PortraitFrameImage),
            QuickProfileFrameImage = preview.QuickProfileFrameImage.Apply(profile.QuickProfileFrameImage),
            Description = preview.Settings.Description,
            Tags = preview.Settings.Tags,
            Colors = preview.Colors,
            Location = preview.Settings.Location,
            IsNSFW = preview.Settings.IsNsfw,
            Presentation = preview.Presentation
        };
    }

    public static UserData ApplyUserData(string uid, UserData user)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, uid, StringComparison.Ordinal) || _userPreview is not { } preview)
            return user;

        return user with
        {
            TextColorHex = preview.User.TextColorHex,
            TextGlowColorHex = preview.User.TextGlowColorHex
        };
    }

    public static void SetGroup(
        string gid,
        ProfileImageOverride avatarImage,
        ProfileImageOverride bannerImage,
        ProfileEditorSettings settings,
        bool isHidden)
    {
        using var _ = StoreLock.EnterScope();
        if (string.Equals(_activeKey, gid, StringComparison.Ordinal))
            _groupPreview = new GroupProfilePreview(
                avatarImage,
                bannerImage,
                CreateProfileColors(settings.Colors),
                settings,
                isHidden);
    }

    public static LightlessGroupProfileData Apply(string gid, LightlessGroupProfileData profile)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, gid, StringComparison.Ordinal) || _groupPreview is not { } preview)
            return profile;

        return profile with
        {
            AvatarImage = preview.AvatarImage.Apply(profile.AvatarImage),
            BannerImage = preview.BannerImage.Apply(profile.BannerImage),
            Description = preview.Settings.Description,
            Tags = preview.Settings.Tags,
            Colors = preview.Colors,
            Location = preview.Settings.Location,
            IsNSFW = preview.Settings.IsNsfw,
            IsHidden = preview.IsHidden
        };
    }

    private static ProfileColorsInfo? CreateProfileColors(in ProfileEditorColors colors)
        => colors.BackgroundEnabled || colors.AccentEnabled
            ? new ProfileColorsInfo(
                colors.BackgroundEnabled ? UIColors.RgbaToHex(colors.BackgroundColor) : null,
                colors.AccentEnabled ? UIColors.RgbaToHex(colors.AccentColor) : null)
            : null;

    private readonly record struct UserProfilePreview(
        UserData User,
        ProfileImageOverride AvatarImage,
        ProfileImageOverride BannerImage,
        ProfileImageOverride PortraitImage,
        ProfileImageOverride PortraitFrameImage,
        ProfileImageOverride QuickProfileFrameImage,
        ProfileColorsInfo? Colors,
        ProfileEditorSettings Settings,
        ProfilePresentation Presentation);

    private readonly record struct GroupProfilePreview(
        ProfileImageOverride AvatarImage,
        ProfileImageOverride BannerImage,
        ProfileColorsInfo? Colors,
        ProfileEditorSettings Settings,
        bool IsHidden);
}
