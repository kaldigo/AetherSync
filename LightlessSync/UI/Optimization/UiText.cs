using Dalamud.Bindings.ImGui;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using System.Globalization;
using System.Numerics;
using DalamudSeString = Dalamud.Game.Text.SeStringHandling.SeString;

namespace LightlessSync.UI.Optimization;

internal static class UiText
{
    public static string ClipToWidth(string text, float width)
        => ClipToWidth(text, width, static value => ImGui.CalcTextSize(value).X);

    public static float DrawClipped(ImDrawListPtr draw, string text, Vector2 position, float right, uint color)
    {
        string rendered = ClipToWidth(text, MathF.Max(1f, right - position.X));
        draw.AddText(position, color, rendered);
        return position.X + ImGui.CalcTextSize(rendered).X;
    }

    public static float DrawMacro(ImDrawListPtr draw, string payload, Vector2 position, uint color, float spacing)
        => position.X + SeStringUtils.DrawMacroAt(
            payload,
            draw,
            position,
            color,
            ImGui.GetTextLineHeight()).X + spacing;

    public static void DrawWithHitbox(
        UiFormattedText formattedText,
        Vector2 position,
        float targetFontSize,
        ImFontPtr font,
        string id)
    {
        if (!formattedText.HasColor)
        {
            ImGui.SetCursorScreenPos(position);
            ImGui.TextUnformatted(formattedText.Text);
            return;
        }

        if (formattedText.SeString is not null)
        {
            SeStringUtils.RenderSeStringWithHitbox(formattedText.SeString, position, targetFontSize, font, id);
        }
    }

    internal static string ClipToWidth(string text, float width, Func<string, float> measure)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        const string ellipsis = "...";
        if (width <= 0f || measure(ellipsis) > width)
        {
            return string.Empty;
        }

        if (measure(text) <= width)
        {
            return text;
        }

        var prefixLength = FindPrefixLength(text, width - measure(ellipsis), measure);
        return prefixLength <= 0 ? ellipsis : text[..prefixLength] + ellipsis;
    }

    private static int FindPrefixLength(string text, float width, Func<string, float> measure)
    {
        var boundaries = StringInfo.ParseCombiningCharacters(text);
        var minCount = 0;
        var maxCount = boundaries.Length;
        while (minCount < maxCount)
        {
            var count = (minCount + maxCount + 1) / 2;
            var length = count == boundaries.Length ? text.Length : boundaries[count];
            if (measure(text[..length]) <= width)
            {
                minCount = count;
            }
            else
            {
                maxCount = count - 1;
            }
        }

        return minCount == boundaries.Length ? text.Length : boundaries[minCount];
    }
}

internal sealed class UiTextClipCache
{
    private const int MaxEntries = 2048;
    private const string Ellipsis = "...";
    private readonly Dictionary<MeasureKey, float> _widths = new();
    private readonly Dictionary<ClipKey, string> _clips = new();

    public string ClipToWidth(string text, float width)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var fontSize = GetFontSizeKey();
        var widthKey = GetWidthKey(width);
        var layoutWidth = widthKey / 2f;
        if (layoutWidth <= 0f || MeasureWidth(Ellipsis, fontSize) > layoutWidth)
        {
            return string.Empty;
        }

        if (MeasureWidth(text, fontSize) <= layoutWidth)
        {
            return text;
        }

        var key = new ClipKey(text, widthKey, fontSize);
        if (_clips.TryGetValue(key, out var clipped))
        {
            return clipped;
        }

        clipped = UiText.ClipToWidth(text, layoutWidth, value => MeasureWidth(value, fontSize));
        TrimIfNeeded(_clips);
        _clips[key] = clipped;
        return clipped;
    }

    private float MeasureWidth(string text, int fontSize)
    {
        var key = new MeasureKey(text, fontSize);
        if (_widths.TryGetValue(key, out var width))
        {
            return width;
        }

        width = ImGui.CalcTextSize(text).X;
        TrimIfNeeded(_widths);
        _widths[key] = width;
        return width;
    }

    private static int GetFontSizeKey()
        => (int)MathF.Round(ImGui.GetFontSize() * 100f);

    private static int GetWidthKey(float width)
        => Math.Max(0, (int)MathF.Floor(width * 2f));

    private static void TrimIfNeeded<TKey, TValue>(Dictionary<TKey, TValue> cache)
        where TKey : notnull
    {
        if (cache.Count >= MaxEntries)
        {
            cache.Clear();
        }
    }

    private readonly record struct MeasureKey(string Text, int FontSize);

    private readonly record struct ClipKey(string Text, int Width, int FontSize);
}

internal readonly record struct UiFormattedText(
    Vector4? TextColor,
    Vector4? GlowColor,
    string Text,
    DalamudSeString? SeString,
    float HighlightBoost)
{
    public bool HasColor => TextColor is not null || GlowColor is not null;
}

internal sealed class UiFormattedTextCache
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public UiFormattedText Resolve(string key, string text, bool enabled, string? textColorHex, string? glowColorHex)
    {
        textColorHex = enabled ? NormalizeHex(textColorHex) : null;
        glowColorHex = enabled ? NormalizeHex(glowColorHex) : null;

        var cacheKey = new EntryKey(text, textColorHex, glowColorHex);
        if (_entries.TryGetValue(key, out var entry) && entry.Key == cacheKey)
        {
            return entry.Value;
        }

        Vector4? textColor = textColorHex is null ? null : UIColors.HexToRgba(textColorHex);
        Vector4? glowColor = glowColorHex is null ? null : UIColors.HexToRgba(glowColorHex);
        var value = new UiFormattedText(
            textColor,
            glowColor,
            text,
            textColor is null && glowColor is null
                ? null
                : SeStringUtils.BuildFormattedPlayerName(text, textColor, glowColor),
            Luminance.ComputeHighlight(textColor, glowColor));

        _entries[key] = new Entry(cacheKey, value);
        return value;
    }

    private static string? NormalizeHex(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private readonly record struct EntryKey(string Text, string? TextColorHex, string? GlowColorHex);

    private readonly record struct Entry(EntryKey Key, UiFormattedText Value);
}
