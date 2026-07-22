using System;
using System.Numerics;

namespace LightlessSync.UI.Style
{
    internal static class Luminance
    {
        public static float BrightnessThreshold { get; set; } = 0.4f;
        public static float HighlightBoostMax { get; set; } = 0.1f;
        public static float SmoothFactor { get; set; } = 0.15f;

        private static float Brightness(Vector4 color)
            => Math.Max(color.X, Math.Max(color.Y, color.Z));

        public static float ComputeHighlight(Vector4? textColor, Vector4? glowColor)
        {
            float brightnessText = textColor.HasValue ? Brightness(textColor.Value) : 1f;
            float brightnessGlow = glowColor.HasValue ? Brightness(glowColor.Value) : 1f;

            if (brightnessText >= BrightnessThreshold || brightnessGlow >= BrightnessThreshold)
                return 0f;

            float deficit = Math.Min(BrightnessThreshold - brightnessText,
                                     BrightnessThreshold - brightnessGlow);

            float factor = Math.Clamp(deficit / BrightnessThreshold, 0f, 1f);
            factor = MathF.Pow(factor, 2.0f);

            return factor * HighlightBoostMax;
        }

        public static Vector4 BackgroundContrast(Vector4? textColor, Vector4? glowColor, Vector4 backgroundColor, ref Vector4 currentBg)
        {
            if (!textColor.HasValue && !glowColor.HasValue)
                return backgroundColor;

            float brightnessText = textColor.HasValue ? Brightness(textColor.Value) : 0f;
            float brightnessGlow = glowColor.HasValue ? Brightness(glowColor.Value) : 0f;

            float fgBrightness = Math.Max(brightnessText, brightnessGlow);
            float bgBrightness = Brightness(backgroundColor);
            float diff = Math.Abs(bgBrightness - fgBrightness);

            bool shouldBeDark = fgBrightness > 0.5f;
            Vector4 targetBg;

            if (diff >= BrightnessThreshold)
            {
                targetBg = backgroundColor;
            }
            else
            {
                targetBg = shouldBeDark
                    ? new Vector4(0.05f, 0.05f, 0.05f, backgroundColor.W)
                    : new Vector4(0.95f, 0.95f, 0.95f, backgroundColor.W);
            }

            float t = Math.Clamp(SmoothFactor, 0f, 1f);
            currentBg = t <= 0f ? targetBg : Vector4.Lerp(currentBg, targetBg, t);

            return currentBg;
        }

        public static Vector4 ForegroundContrast(Vector4 backgroundColor, Vector4 defaultTextColor, ref Vector4 currentText)
        {
            float bgBrightness = Brightness(backgroundColor);
            float fgBrightness = Brightness(defaultTextColor);
            float diff = Math.Abs(bgBrightness - fgBrightness);

            Vector4 targetText;
            if (diff >= BrightnessThreshold)
            {
                targetText = defaultTextColor;
            }
            else
            {
                bool useDarkText = bgBrightness > 0.5f;
                float tone = useDarkText ? 0f : 1f;
                targetText = new Vector4(tone, tone, tone, defaultTextColor.W);
            }

            float t = Math.Clamp(SmoothFactor, 0f, 1f);
            currentText = t <= 0f ? targetText : Vector4.Lerp(currentText, targetText, t);

            return currentText;
        }

        public static Vector4 EnsureContrast(Vector4 foreground, Vector4 background, float minimumRatio)
        {
            minimumRatio = Math.Clamp(minimumRatio, 1f, 21f);
            if (ContrastRatio(foreground, background) >= minimumRatio)
                return foreground;

            var black = new Vector4(0f, 0f, 0f, 1f);
            var white = new Vector4(1f, 1f, 1f, 1f);
            var target = ContrastRatio(black, background) >= ContrastRatio(white, background) ? black : white;
            if (ContrastRatio(target, background) < minimumRatio)
                return target;

            float low = 0f;
            float high = 1f;
            for (int i = 0; i < 10; i++)
            {
                float amount = (low + high) * 0.5f;
                var candidate = Vector4.Lerp(foreground, target, amount);
                if (ContrastRatio(candidate, background) >= minimumRatio)
                    high = amount;
                else
                    low = amount;
            }

            return Vector4.Lerp(foreground, target, high);
        }

        public static float ContrastRatio(Vector4 first, Vector4 second)
        {
            if (second.W < 1f)
                second = CompositeOver(second, new Vector4(0f, 0f, 0f, 1f));
            if (first.W < 1f)
                first = CompositeOver(first, second);

            float firstLuminance = RelativeLuminance(first);
            float secondLuminance = RelativeLuminance(second);
            float lighter = Math.Max(firstLuminance, secondLuminance);
            float darker = Math.Min(firstLuminance, secondLuminance);
            return (lighter + 0.05f) / (darker + 0.05f);
        }

        private static Vector4 CompositeOver(Vector4 foreground, Vector4 background)
        {
            float alpha = Math.Clamp(foreground.W, 0f, 1f);
            return new Vector4(
                Vector3.Lerp(new Vector3(background.X, background.Y, background.Z), new Vector3(foreground.X, foreground.Y, foreground.Z), alpha),
                1f);
        }

        private static float RelativeLuminance(Vector4 color)
            => (0.2126f * Linearize(color.X)) + (0.7152f * Linearize(color.Y)) + (0.0722f * Linearize(color.Z));

        private static float Linearize(float channel)
        {
            channel = Math.Clamp(channel, 0f, 1f);
            return channel <= 0.04045f
                ? channel / 12.92f
                : MathF.Pow((channel + 0.055f) / 1.055f, 2.4f);
        }
    }
}
