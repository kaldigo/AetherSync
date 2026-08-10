using System.Numerics;

namespace LightlessSync.UI;

internal static class ProfileMediaLayout
{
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
