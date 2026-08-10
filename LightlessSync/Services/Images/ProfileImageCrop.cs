using SixLabors.ImageSharp;
using System.Numerics;

namespace LightlessSync.Services.Images;

/// <summary> describes an aspect locked profile image crop using normalized source coordinates </summary>
internal readonly record struct ProfileImageCrop(Vector2 Center, float Zoom)
{
    public const float MinZoom = 1f;
    public const float MaxZoom = 4f;

    public static ProfileImageCrop Centered { get; } = new(new Vector2(0.5f), MinZoom);

    public (Vector2 Min, Vector2 Max) GetUv(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
    {
        Rectangle rectangle = GetSourceRectangle(sourceWidth, sourceHeight, targetWidth, targetHeight);
        Vector2 min = new((float)rectangle.Left / sourceWidth, (float)rectangle.Top / sourceHeight);
        Vector2 max = new((float)rectangle.Right / sourceWidth, (float)rectangle.Bottom / sourceHeight);
        return (min, max);
    }

    public Rectangle GetSourceRectangle(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
    {
        ProfileImageCrop crop = Normalize(sourceWidth, sourceHeight, targetWidth, targetHeight);
        Vector2 span = GetVisibleSpan(sourceWidth, sourceHeight, targetWidth, targetHeight, crop.Zoom);
        float availableWidth = span.X * sourceWidth;
        float availableHeight = span.Y * sourceHeight;
        float targetAspect = (float)targetWidth / targetHeight;

        int width;
        int height;
        if (targetAspect >= 1f)
        {
            height = Math.Max(1, (int)MathF.Floor(availableHeight));
            width = Math.Max(1, (int)MathF.Round(height * targetAspect));
            while (width > availableWidth && height > 1)
            {
                height--;
                width = Math.Max(1, (int)MathF.Round(height * targetAspect));
            }
        }
        else
        {
            width = Math.Max(1, (int)MathF.Floor(availableWidth));
            height = Math.Max(1, (int)MathF.Round(width / targetAspect));
            while (height > availableHeight && width > 1)
            {
                width--;
                height = Math.Max(1, (int)MathF.Round(width / targetAspect));
            }
        }

        width = Math.Min(width, sourceWidth);
        height = Math.Min(height, sourceHeight);
        int left = Math.Clamp(
            (int)MathF.Round(crop.Center.X * sourceWidth - width * 0.5f),
            0,
            sourceWidth - width);
        int top = Math.Clamp(
            (int)MathF.Round(crop.Center.Y * sourceHeight - height * 0.5f),
            0,
            sourceHeight - height);
        return new Rectangle(left, top, width, height);
    }

    public ProfileImageCrop WithZoom(
        float zoom,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
        => new ProfileImageCrop(Center, zoom).Normalize(sourceWidth, sourceHeight, targetWidth, targetHeight);

    public ProfileImageCrop Pan(
        Vector2 imageDelta,
        Vector2 canvasSize,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
    {
        if (canvasSize.X <= 0f || canvasSize.Y <= 0f)
            return this;

        ProfileImageCrop crop = Normalize(sourceWidth, sourceHeight, targetWidth, targetHeight);
        Vector2 span = GetVisibleSpan(sourceWidth, sourceHeight, targetWidth, targetHeight, crop.Zoom);
        Vector2 uvDelta = new(imageDelta.X / canvasSize.X * span.X, imageDelta.Y / canvasSize.Y * span.Y);
        return new ProfileImageCrop(crop.Center - uvDelta, crop.Zoom)
            .Normalize(sourceWidth, sourceHeight, targetWidth, targetHeight);
    }

    private ProfileImageCrop Normalize(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight)
    {
        float zoom = float.IsFinite(Zoom) ? Math.Clamp(Zoom, MinZoom, MaxZoom) : MinZoom;
        Vector2 span = GetVisibleSpan(sourceWidth, sourceHeight, targetWidth, targetHeight, zoom);
        Vector2 center = new(
            ClampCenter(Center.X, span.X),
            ClampCenter(Center.Y, span.Y));
        return new ProfileImageCrop(center, zoom);
    }

    private static Vector2 GetVisibleSpan(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        float zoom)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return Vector2.One;

        float sourceAspect = (float)sourceWidth / sourceHeight;
        float targetAspect = (float)targetWidth / targetHeight;
        Vector2 coverSpan = sourceAspect > targetAspect
            ? new Vector2(targetAspect / sourceAspect, 1f)
            : new Vector2(1f, sourceAspect / targetAspect);
        return coverSpan / Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    private static float ClampCenter(float value, float span)
    {
        float center = float.IsFinite(value) ? value : 0.5f;
        float halfSpan = Math.Clamp(span * 0.5f, 0f, 0.5f);
        return Math.Clamp(center, halfSpan, 1f - halfSpan);
    }
}
