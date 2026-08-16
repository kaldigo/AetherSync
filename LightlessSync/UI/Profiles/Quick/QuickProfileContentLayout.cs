using LightlessSync.API.Dto.Profile;

namespace LightlessSync.UI;

internal readonly record struct QuickProfileContentLayout(
    float AvatarX,
    float IdentityMinX,
    float IdentityMaxX,
    bool AlignRight)
{
    public static QuickProfileContentLayout Calculate(
        ProfileSide side,
        float cardMinX,
        float cardMaxX,
        float padding,
        float avatarWidth,
        float avatarGap,
        bool hasAvatar)
    {
        float contentMinX = cardMinX + padding;
        float contentMaxX = cardMaxX - padding;
        if (!hasAvatar)
        {
            return new QuickProfileContentLayout(
                contentMinX,
                contentMinX,
                contentMaxX,
                side == ProfileSide.Right);
        }

        if (side == ProfileSide.Right)
        {
            float avatarX = contentMaxX - avatarWidth;
            return new QuickProfileContentLayout(
                avatarX,
                contentMinX,
                MathF.Max(contentMinX, avatarX - avatarGap),
                true);
        }

        float leftAvatarX = contentMinX;
        return new QuickProfileContentLayout(
            leftAvatarX,
            MathF.Min(contentMaxX, leftAvatarX + avatarWidth + avatarGap),
            contentMaxX,
            false);
    }

    public float AlignIdentity(float width)
        => AlignRight
            ? MathF.Max(IdentityMinX, IdentityMaxX - width)
            : IdentityMinX;
}

internal readonly record struct QuickProfileVerticalLayout(
    float ScrimTop,
    float HeaderY)
{
    private const float BaseScrimRatio = 0.37f;
    private const float HeaderSpacing = 20f;

    public static QuickProfileVerticalLayout Calculate(
        float cardMinY,
        float cardHeight,
        float scale,
        int contentOffset,
        float minimumHeaderY = float.NegativeInfinity)
    {
        int boundedOffset = Math.Clamp(
            contentOffset,
            ProfilePresentationDto.MinimumQuickProfileContentOffset,
            ProfilePresentationDto.MaximumQuickProfileContentOffset);
        float baseScrimTop = cardMinY + cardHeight * BaseScrimRatio;
        float headerY = MathF.Max(
            baseScrimTop + (HeaderSpacing + boundedOffset) * scale,
            minimumHeaderY);
        float scrimTop = MathF.Min(baseScrimTop, headerY - HeaderSpacing * scale);
        return new QuickProfileVerticalLayout(scrimTop, headerY);
    }
}
