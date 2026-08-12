using System.Numerics;

namespace LightlessSync.UI;

internal static class ProfileMediaLayout
{
    /// <summary> scales a logical size uniformly to fit physical bounds </summary>
    public static Vector2 ScaleToFit(
        Vector2 baseSize,
        Vector2 physicalBounds,
        float globalScale,
        float minimumScale,
        float maximumScale)
    {
        if (physicalBounds.X <= 0f || physicalBounds.Y <= 0f || globalScale <= 0f)
            return baseSize;

        Vector2 logicalBounds = physicalBounds / globalScale;
        float scale = Math.Clamp(
            MathF.Min(logicalBounds.X / baseSize.X, logicalBounds.Y / baseSize.Y),
            minimumScale,
            maximumScale);
        return baseSize * scale;
    }

    /// <summary> returns centered UV coordinates that fill the target without distortion </summary>
    public static (Vector2 Min, Vector2 Max) Cover(int sourceWidth, int sourceHeight, float targetWidth, float targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0f || targetHeight <= 0f)
            return (Vector2.Zero, Vector2.One);

        float sourceAspect = (float)sourceWidth / sourceHeight;
        float targetAspect = targetWidth / targetHeight;
        if (sourceAspect > targetAspect)
        {
            float visibleWidth = targetAspect / sourceAspect;
            float margin = (1f - visibleWidth) * 0.5f;
            return (new Vector2(margin, 0f), new Vector2(1f - margin, 1f));
        }

        float visibleHeight = sourceAspect / targetAspect;
        float verticalMargin = (1f - visibleHeight) * 0.5f;
        return (new Vector2(0f, verticalMargin), new Vector2(1f, 1f - verticalMargin));
    }
}
