using LightlessSync.API.Dto.Profile;

namespace LightlessSync.UI;

internal readonly record struct FullProfileSideLayout(
    ProfileSide Side,
    float MediaAreaX,
    float MediaFrameX,
    float ContentMinX,
    float ContentMaxX)
{
    public static FullProfileSideLayout Calculate(
        ProfileSide side,
        float windowWidth,
        float windowPadding,
        float portraitOffset,
        float portraitFrameWidth,
        float portraitBackgroundPadding,
        float contentGap)
    {
        float mediaFrameX = side == ProfileSide.Left
            ? windowPadding + portraitOffset
            : windowWidth - windowPadding - portraitOffset - portraitFrameWidth;
        float contentMinX = side == ProfileSide.Left
            ? mediaFrameX + portraitFrameWidth + contentGap
            : windowPadding;
        float contentMaxX = side == ProfileSide.Left
            ? windowWidth - windowPadding
            : mediaFrameX - contentGap;

        return new FullProfileSideLayout(
            side,
            mediaFrameX - portraitBackgroundPadding,
            mediaFrameX,
            contentMinX,
            MathF.Max(contentMinX + 1f, contentMaxX));
    }

    public FullProfileHeaderLayout CreateHeaderLayout(
        float identityWidth,
        float gap)
    {
        float contentWidth = ContentMaxX - ContentMinX;
        float clampedIdentityWidth = Math.Clamp(identityWidth, 1f, contentWidth);
        if (Side == ProfileSide.Left)
        {
            float identityMaxX = ContentMinX + clampedIdentityWidth;
            float tagsMinX = MathF.Min(ContentMaxX, identityMaxX + gap);
            return new FullProfileHeaderLayout(ContentMinX, identityMaxX, tagsMinX, ContentMaxX);
        }

        float identityMinX = ContentMaxX - clampedIdentityWidth;
        float tagsMaxX = MathF.Max(ContentMinX, identityMinX - gap);
        return new FullProfileHeaderLayout(identityMinX, ContentMaxX, ContentMinX, tagsMaxX);
    }
}

internal readonly record struct FullProfileHeaderLayout(
    float IdentityMinX,
    float IdentityMaxX,
    float TagsMinX,
    float TagsMaxX);
