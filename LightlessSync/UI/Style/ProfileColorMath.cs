using System.Numerics;

namespace LightlessSync.UI.Style
{
    internal static class ProfileColorMath
    {
        public static Vector4 CompositeOver(Vector4 foreground, Vector4 background)
        {
            float alpha = Math.Clamp(foreground.W, 0f, 1f);
            Vector3 rgb = Vector3.Lerp(
                new Vector3(background.X, background.Y, background.Z),
                new Vector3(foreground.X, foreground.Y, foreground.Z),
                alpha);
            return new Vector4(rgb, 1f);
        }

        public static Vector4 BlendTint(Vector4 baseColor, Vector4 accentColor, float amount)
        {
            Vector4 accentTint = new(accentColor.X, accentColor.Y, accentColor.Z, baseColor.W);
            Vector4 blended = Vector4.Lerp(baseColor, accentTint, amount);
            return blended with { W = baseColor.W };
        }

        public static float BoostBlend(Vector4 accentColor, float baseAmount)
        {
            float brightness = MathF.Max(accentColor.X, MathF.Max(accentColor.Y, accentColor.Z));
            if (brightness <= 0.5f)
                return baseAmount;

            float weight = Math.Clamp((brightness - 0.5f) / 0.5f, 0f, 1f);
            return MathF.Min(1f, baseAmount + (1f - baseAmount) * weight * weight);
        }
    }
}
