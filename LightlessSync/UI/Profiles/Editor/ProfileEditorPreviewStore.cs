using LightlessSync.API.Data;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

internal static class ProfileEditorPreviewStore
{
    private static readonly Lock StoreLock = new();
    private static string? _activeKey;
    private static UserProfilePreview? _userPreview;
    private static GroupProfilePreview? _groupPreview;
    private static LightlessUserProfileData? _userSource;
    private static LightlessUserProfileData? _userResult;
    private static LightlessGroupProfileData? _groupSource;
    private static LightlessGroupProfileData? _groupResult;

    public static void Enable(string key)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, key, StringComparison.Ordinal))
        {
            _userPreview = null;
            _groupPreview = null;
            _userSource = null;
            _groupSource = null;
            _userResult = null;
            _groupResult = null;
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
        _userSource = null;
        _groupSource = null;
        _userResult = null;
        _groupResult = null;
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
        if (!string.Equals(_activeKey, user.UID, StringComparison.Ordinal))
            return;
        if (_userPreview is { } previous && previous.User == user
            && previous.AvatarImage == avatarImage && previous.BannerImage == bannerImage
            && previous.PortraitImage == portraitImage && previous.PortraitFrameImage == portraitFrameImage
            && previous.QuickProfileFrameImage == quickProfileFrameImage && previous.Presentation == presentation
            && previous.Settings.HasSameValues(settings))
            return;
        _userPreview = new UserProfilePreview(user, avatarImage, bannerImage, portraitImage,
            portraitFrameImage, quickProfileFrameImage, CreateProfileColors(settings.Colors), settings.Snapshot(), presentation);
        _userSource = null;
    }

    public static LightlessUserProfileData Apply(string uid, LightlessUserProfileData profile)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, uid, StringComparison.Ordinal) || _userPreview is not { } preview)
            return profile;

        if (ReferenceEquals(profile, _userSource))
            return _userResult!;
        _userSource = profile;
        return _userResult = profile with
        {
            AvatarImage = preview.AvatarImage.Apply(profile.AvatarImage),
            HasCustomAvatar = preview.AvatarImage.IsSet ? !preview.AvatarImage.Image.IsEmpty : profile.HasCustomAvatar,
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

        if (string.Equals(user.TextColorHex, preview.User.TextColorHex, StringComparison.Ordinal)
            && string.Equals(user.TextGlowColorHex, preview.User.TextGlowColorHex, StringComparison.Ordinal))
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
        if (!string.Equals(_activeKey, gid, StringComparison.Ordinal))
            return;
        if (_groupPreview is { } previous && previous.AvatarImage == avatarImage
            && previous.BannerImage == bannerImage && previous.IsHidden == isHidden
            && previous.Settings.HasSameValues(settings))
            return;
        _groupPreview = new GroupProfilePreview(avatarImage, bannerImage,
            CreateProfileColors(settings.Colors), settings.Snapshot(), isHidden);
        _groupSource = null;
    }

    public static LightlessGroupProfileData Apply(string gid, LightlessGroupProfileData profile)
    {
        using var _ = StoreLock.EnterScope();
        if (!string.Equals(_activeKey, gid, StringComparison.Ordinal) || _groupPreview is not { } preview)
            return profile;

        if (ReferenceEquals(profile, _groupSource))
            return _groupResult!;
        _groupSource = profile;
        return _groupResult = profile with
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
