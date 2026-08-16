using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lumina.Text.Parse;
using Lumina.Text.ReadOnly;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using DalamudSeString = Dalamud.Game.Text.SeStringHandling.SeString;
using DalamudSeStringBuilder = Dalamud.Game.Text.SeStringHandling.SeStringBuilder;
using LuminaSeStringBuilder = Lumina.Text.SeStringBuilder;

namespace LightlessSync.Utils;

public static class SeStringUtils
{
    private static int _seStringHitboxCounter;
    private static int _iconHitboxCounter;
    private static readonly Regex _colorTagEqualsRegex = new(@"<(color|edgecolor)=(?<value>[^>]+)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _colorTagParenRegex = new(@"<(color|edgecolor)\((?<value>[^)]*)\)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _colorCloseRegex = new(@"</color>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _edgeColorCloseRegex = new(@"</edgecolor>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _lineBreakRegex = new(@"<br\s*/?>|</br>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _formattingMacroRegex = new(
        @"<(?:bold|italic|shadow|edge|color|edgecolor|shadowcolor|colortype|edgecolortype|link)\([^>]*\)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void RenderSeStringMarkupAtCursor(string payload, bool alignRight = false)
    {
        if (TryRenderSeStringMarkupAtCursor(payload, alignRight))
            return;

        if (alignRight)
            AlignFallbackTextRight(payload);
        ImGui.TextUnformatted(payload);
    }

    public static Vector2 MeasureSeStringMarkup(string payload, float wrapWidth)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return Vector2.Zero;

        SeStringDrawParams drawParams = CreateMeasureParams(wrapWidth);
        foreach (string candidate in GetMarkupCandidates(payload))
        {
            try
            {
                ValidateMacroString(candidate);
                return ImGuiHelpers.CompileSeStringWrapped(candidate, drawParams).Size;
            }
            catch (Exception)
            {
                continue;
            }
        }

        return ImGui.CalcTextSize(StripMarkupWithLineBreaks(payload), wrapWidth: wrapWidth);
    }

    private static bool TryRenderSeStringMarkupAtCursor(string payload, bool alignRight)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var wrapWidth = ImGui.GetContentRegionAvail().X;
        if (wrapWidth <= 0f || float.IsNaN(wrapWidth) || float.IsInfinity(wrapWidth))
            wrapWidth = float.MaxValue;

        float cursorX = ImGui.GetCursorPosX();
        var drawParams = new SeStringDrawParams
        {
            WrapWidth = wrapWidth,
            Font = ImGui.GetFont(),
            Color = ImGui.GetColorU32(ImGuiCol.Text),
        };

        foreach (string candidate in GetMarkupCandidates(payload))
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            try
            {
                ValidateMacroString(candidate);
                if (alignRight)
                {
                    RenderRightAlignedLines(candidate, drawParams, cursorX, wrapWidth);
                    return true;
                }

                var renderId = ImGui.GetID($"SeStringMarkup##{candidate.GetHashCode(StringComparison.Ordinal)}");
                var drawResult = ImGuiHelpers.CompileSeStringWrapped(candidate, drawParams, renderId);
                HandleInteraction(drawResult);
                return true;
            }
            catch (Exception)
            {
                if (alignRight)
                    ImGui.SetCursorPosX(cursorX);
                continue;
            }
        }

        return false;
    }

    private static void RenderRightAlignedLines(
        string candidate,
        SeStringDrawParams drawParams,
        float cursorX,
        float wrapWidth)
    {
        string[] lines = SplitMarkupLinesPreservingFormatting(candidate);
        SeStringDrawParams measureParams = CreateMeasureParams(wrapWidth);
        var measuredLines = new Vector2[lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            if (IsFormattingOnlyLine(lines[i]))
            {
                measuredLines[i] = new Vector2(0f, ImGui.GetTextLineHeight());
                continue;
            }

            ValidateMacroString(lines[i]);
            measuredLines[i] = ImGuiHelpers.CompileSeStringWrapped(lines[i], measureParams).Size;
        }

        int candidateHash = candidate.GetHashCode(StringComparison.Ordinal);
        for (int i = 0; i < lines.Length; i++)
        {
            ImGui.SetCursorPosX(cursorX + MathF.Max(0f, wrapWidth - measuredLines[i].X));
            if (IsFormattingOnlyLine(lines[i]))
            {
                ImGui.Dummy(measuredLines[i]);
                continue;
            }

            var renderId = ImGui.GetID($"SeStringMarkup##{candidateHash}-{i}");
            var drawResult = ImGuiHelpers.CompileSeStringWrapped(lines[i], drawParams, renderId);
            HandleInteraction(drawResult);
        }
    }

    internal static string[] SplitMarkupLinesPreservingFormatting(string candidate)
    {
        MatchCollection breaks = _lineBreakRegex.Matches(candidate);
        if (breaks.Count == 0)
            return [candidate];

        var lines = new string[breaks.Count + 1];
        var formatting = new StringBuilder();
        int lineStart = 0;
        for (int i = 0; i < breaks.Count; i++)
        {
            Match lineBreak = breaks[i];
            string line = candidate[lineStart..lineBreak.Index];
            lines[i] = formatting.ToString() + line;
            AppendFormattingMacros(formatting, line);
            lineStart = lineBreak.Index + lineBreak.Length;
        }

        lines[^1] = formatting.ToString() + candidate[lineStart..];
        return lines;
    }

    private static bool IsFormattingOnlyLine(string line)
    {
        return string.IsNullOrEmpty(_formattingMacroRegex.Replace(line, string.Empty));
    }

    private static void AppendFormattingMacros(StringBuilder formatting, string line)
    {
        foreach (Match match in _formattingMacroRegex.Matches(line))
            formatting.Append(match.Value);
    }

    private static string[] GetMarkupCandidates(string payload)
    {
        string normalized = payload.ReplaceLineEndings("<br>");
        string normalizedColors = NormalizeColorTags(normalized);
        return string.Equals(normalizedColors, normalized, StringComparison.Ordinal)
            ? [normalized]
            : [normalized, normalizedColors];
    }

    private static SeStringDrawParams CreateMeasureParams(float wrapWidth)
        => new()
        {
            TargetDrawList = default(ImDrawListPtr),
            ScreenOffset = Vector2.Zero,
            Font = ImGui.GetFont(),
            FontSize = ImGui.GetFontSize(),
            Color = ImGui.GetColorU32(ImGuiCol.Text),
            WrapWidth = wrapWidth,
        };

    private static void AlignFallbackTextRight(string payload)
    {
        float availableWidth = ImGui.GetContentRegionAvail().X;
        string text = StripMarkupWithLineBreaks(payload);
        Vector2 size = ImGui.CalcTextSize(text, wrapWidth: availableWidth);
        if (!text.Contains('\n') && size.Y <= ImGui.GetTextLineHeightWithSpacing())
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, availableWidth - size.X));
    }

    private static string StripMarkupWithLineBreaks(string payload)
    {
        string normalized = payload.ReplaceLineEndings("\n");
        normalized = _lineBreakRegex.Replace(normalized, "\n");
        return StripMarkup(normalized);
    }

    private static void ValidateMacroString(string candidate)
    {
        _ = ReadOnlySeString.FromMacroString(candidate, new MacroStringParseOptions
        {
            ExceptionMode = MacroStringParseExceptionMode.Throw
        });
    }

    private static void HandleInteraction(SeStringDrawResult drawResult)
    {
        if (drawResult.InteractedPayloadEnvelope.Length == 0
            || !TryExtractLink(
                drawResult.InteractedPayloadEnvelope,
                drawResult.InteractedPayload,
                out string? linkUrl,
                out string? tooltipText))
        {
            return;
        }

        string? hoverText = !string.IsNullOrEmpty(linkUrl) ? linkUrl : tooltipText;
        if (!string.IsNullOrEmpty(hoverText))
        {
            using var tooltip = ImRaii.Tooltip();
            ImGui.TextUnformatted(hoverText);
        }

        if (!string.IsNullOrEmpty(linkUrl))
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        if (drawResult.Clicked && !string.IsNullOrEmpty(linkUrl))
            Dalamud.Utility.Util.OpenLink(linkUrl);
    }

    public static Vector2 DrawMacroAt(
        string payload,
        ImDrawListPtr drawList,
        Vector2 position,
        uint color,
        float maxHeight,
        bool fitHeight = true,
        ImFontPtr? font = null)
    {
        ImFontPtr usedFont = font ?? ImGui.GetFont();
        float fontSize = usedFont.FontSize > 0f ? usedFont.FontSize : ImGui.GetFontSize();

        Vector2 Measure(float size)
        {
            Vector2 measured = ImGuiHelpers.CompileSeStringWrapped(payload, new SeStringDrawParams
            {
                TargetDrawList = default(ImDrawListPtr),
                ScreenOffset = Vector2.Zero,
                Font = usedFont,
                FontSize = size,
                Color = color,
                WrapWidth = float.MaxValue,
            }).Size;
            if (measured.X <= 0f || !float.IsFinite(measured.X))
                measured.X = maxHeight;
            if (measured.Y <= 0f || !float.IsFinite(measured.Y))
                measured.Y = maxHeight;
            return measured;
        }

        Vector2 measured = Measure(fontSize);
        if (fitHeight && measured.Y > maxHeight)
        {
            fontSize *= maxHeight / measured.Y;
            measured = Measure(fontSize);
        }

        ImGuiHelpers.CompileSeStringWrapped(payload, new SeStringDrawParams
        {
            Font = usedFont,
            FontSize = fontSize,
            Color = color,
            WrapWidth = float.MaxValue,
            TargetDrawList = drawList,
            ScreenOffset = position + new Vector2(0f, MathF.Max(0f, (maxHeight - measured.Y) * 0.5f)),
        });
        return measured;
    }

    public enum SeStringSegmentType
    {
        Text,
        Icon
    }

    public readonly record struct SeStringSegment(
        SeStringSegmentType Type,
        string? Text,
        Vector4? Color,
        uint IconId,
        IDalamudTextureWrap? Texture,
        Vector2 Size);

    public static bool TryResolveSegments(
        string payload,
        float scale,
        Func<uint, IDalamudTextureWrap?> iconResolver,
        List<SeStringSegment> resolvedSegments,
        out Vector2 totalSize)
    {
        totalSize = Vector2.Zero;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parsedSegments = new List<ParsedSegment>(Math.Max(1, payload.Length / 4));
        if (!ParseSegments(payload, parsedSegments))
            return false;

        float width = 0f;
        float height = 0f;

        foreach (var segment in parsedSegments)
        {
            switch (segment.Type)
            {
                case ParsedSegmentType.Text:
                {
                    var text = segment.Text ?? string.Empty;
                    if (text.Length == 0)
                        break;

                    var textSize = ImGui.CalcTextSize(text);
                    resolvedSegments.Add(new SeStringSegment(SeStringSegmentType.Text, text, segment.Color, 0, null, textSize));
                    width += textSize.X;
                    height = MathF.Max(height, textSize.Y);
                    break;
                }
                case ParsedSegmentType.Icon:
                {
                    var wrap = iconResolver(segment.IconId);
                    Vector2 iconSize;
                    string? fallback = null;
                    if (wrap != null)
                    {
                        iconSize = CalculateIconSize(wrap, scale);
                    }
                    else
                    {
                        fallback = $"[{segment.IconId}]";
                        iconSize = ImGui.CalcTextSize(fallback);
                    }

                    resolvedSegments.Add(new SeStringSegment(SeStringSegmentType.Icon, fallback, segment.Color, segment.IconId, wrap, iconSize));
                    width += iconSize.X;
                    height = MathF.Max(height, iconSize.Y);
                    break;
                }
            }
        }

        totalSize = new Vector2(width, height);
        parsedSegments.Clear();
        return resolvedSegments.Count > 0;
    }

    public static Vector2 GetIconSize(IDalamudTextureWrap wrap, float scale)
        => CalculateIconSize(wrap, scale);

    private enum ParsedSegmentType
    {
        Text,
        Icon
    }

    private readonly record struct ParsedSegment(
        ParsedSegmentType Type,
        string? Text,
        uint IconId,
        Vector4? Color);

    private static bool ParseSegments(string payload, List<ParsedSegment> segments)
    {
        var builder = new StringBuilder(payload.Length);
        Vector4? activeColor = null;
        var index = 0;
        while (index < payload.Length)
        {
            if (payload[index] == '<')
            {
                var end = payload.IndexOf('>', index);
                if (end == -1)
                    break;

                var tagContent = payload.Substring(index + 1, end - index - 1);
                if (TryHandleIconTag(tagContent, segments, builder, activeColor))
                {
                    index = end + 1;
                    continue;
                }

                if (TryHandleColorTag(tagContent, segments, builder, ref activeColor))
                {
                    index = end + 1;
                    continue;
                }

                builder.Append('<');
                builder.Append(tagContent);
                builder.Append('>');
                index = end + 1;
            }
            else
            {
                builder.Append(payload[index]);
                index++;
            }
        }

        if (index < payload.Length)
            builder.Append(payload, index, payload.Length - index);

        FlushTextBuilder(builder, activeColor, segments);
        return segments.Count > 0;
    }

    private static bool TryHandleIconTag(string tagContent, List<ParsedSegment> segments, StringBuilder textBuilder, Vector4? activeColor)
    {
        if (!tagContent.StartsWith("icon(", StringComparison.OrdinalIgnoreCase) || !tagContent.EndsWith(')'))
            return false;

        var inner = tagContent.AsSpan(5, tagContent.Length - 6).Trim();
        if (!uint.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iconId))
            return false;

        FlushTextBuilder(textBuilder, activeColor, segments);
        segments.Add(new ParsedSegment(ParsedSegmentType.Icon, null, iconId, null));
        return true;
    }

    private static bool TryHandleColorTag(string tagContent, List<ParsedSegment> segments, StringBuilder textBuilder, ref Vector4? activeColor)
    {
        if (tagContent.StartsWith("color", StringComparison.OrdinalIgnoreCase))
        {
            var value = ExtractMacroValue(tagContent);
            if (string.IsNullOrEmpty(value))
                return false;

            if (!TryParseColor(value, out var color))
                return false;

            FlushTextBuilder(textBuilder, activeColor, segments);
            activeColor = color;
            return true;
        }

        if (tagContent.Equals("/color", StringComparison.OrdinalIgnoreCase))
        {
            FlushTextBuilder(textBuilder, activeColor, segments);
            activeColor = null;
            return true;
        }

        return false;
    }

    private static void FlushTextBuilder(StringBuilder builder, Vector4? color, List<ParsedSegment> segments)
    {
        if (builder.Length == 0)
            return;

        segments.Add(new ParsedSegment(ParsedSegmentType.Text, builder.ToString(), 0, color));
        builder.Clear();
    }

    private static bool TryExtractLink(ReadOnlySpan<byte> envelope, Payload? payload, out string url, out string? tooltipText)
    {
        url = string.Empty;
        tooltipText = null;

        if (envelope.Length == 0 && payload is null)
            return false;

        tooltipText = envelope.Length > 0 ? DalamudSeString.Parse(envelope.ToArray()).TextValue : null;

        if (payload is not null && TryReadUrlFromPayload(payload, out url))
            return true;

        if (!string.IsNullOrWhiteSpace(tooltipText))
        {
            var candidate = FindFirstUrl(tooltipText);
            if (!string.IsNullOrEmpty(candidate))
            {
                url = candidate;
                return true;
            }
        }

        url = string.Empty;
        return false;
    }

    private static bool TryReadUrlFromPayload(object payload, out string url)
    {
        url = string.Empty;
        var type = payload.GetType();

        static string? ReadStringProperty(Type type, object instance, string propertyName)
            => type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)
                   ?.GetValue(instance) as string;

        string? candidate = ReadStringProperty(type, payload, "Uri")
                            ?? ReadStringProperty(type, payload, "Url")
                            ?? ReadStringProperty(type, payload, "Target")
                            ?? ReadStringProperty(type, payload, "Destination");

        if (IsHttpUrl(candidate))
        {
            url = candidate!;
            return true;
        }

        var dataProperty = type.GetProperty("Data", BindingFlags.Instance | BindingFlags.Public);
        if (dataProperty?.GetValue(payload) is IEnumerable<string> sequence)
        {
            foreach (var entry in sequence)
            {
                if (IsHttpUrl(entry))
                {
                    url = entry;
                    return true;
                }
            }
        }

        var extraStringProp = type.GetProperty("ExtraString", BindingFlags.Instance | BindingFlags.Public);
        if (IsHttpUrl(extraStringProp?.GetValue(payload) as string))
        {
            url = (extraStringProp!.GetValue(payload) as string)!;
            return true;
        }

        var textProp = type.GetProperty("Text", BindingFlags.Instance | BindingFlags.Public);
        if (IsHttpUrl(textProp?.GetValue(payload) as string))
        {
            url = (textProp!.GetValue(payload) as string)!;
            return true;
        }

        return false;
    }

    private static string? FindFirstUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var index = text.IndexOf("http", StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var end = index;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && !"\"')]>".Contains(text[end], StringComparison.Ordinal))
                end++;

            var candidate = text[index..end].TrimEnd('.', ',', ';');
            if (IsHttpUrl(candidate))
                return candidate;

            index = text.IndexOf("http", end, StringComparison.OrdinalIgnoreCase);
        }

        return null;
    }

    private static bool IsHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
               && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal));
    }

    public static string StripMarkup(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        int depth = 0;
        foreach (var c in value)
        {
            if (c == '<')
            {
                depth++;
                continue;
            }

            if (c == '>' && depth > 0)
            {
                depth--;
                continue;
            }

            if (depth == 0)
                builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    private static bool TryParseColor(string value, out Vector4 color)
    {
        color = default;
        if (string.IsNullOrEmpty(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        if (trimmed.StartsWith('#'))
            trimmed = trimmed[1..];

        var hex = trimmed.AsSpan();
        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
            return false;

        byte a, r, g, b;
        if (hex.Length == 6)
        {
            a = 0xFF;
            r = (byte)(parsed >> 16);
            g = (byte)(parsed >> 8);
            b = (byte)parsed;
        }
        else if (hex.Length == 8)
        {
            var isArgb = value.TrimStart().StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (isArgb)
            {
                a = (byte)(parsed >> 24);
                r = (byte)(parsed >> 16);
                g = (byte)(parsed >> 8);
                b = (byte)parsed;
            }
            else
            {
                r = (byte)(parsed >> 24);
                g = (byte)(parsed >> 16);
                b = (byte)(parsed >> 8);
                a = (byte)parsed;
            }
        }
        else
        {
            return false;
        }

        const float inv = 1.0f / 255f;
        color = new Vector4(r * inv, g * inv, b * inv, a * inv);
        return true;
    }

    private static string NormalizeColorTags(string payload)
    {
        if (string.IsNullOrEmpty(payload))
            return payload;

        static string ReplaceTag(Match match)
        {
            var tagName = match.Groups[1].Value;
            var rawValue = match.Groups["value"].Value;
            if (!TryNormalizeMacroColorValue(rawValue, out var normalized))
                return match.Value;

            return $"<{tagName}({normalized})>";
        }

        var normalized = _colorTagParenRegex.Replace(payload, ReplaceTag);
        normalized = _colorTagEqualsRegex.Replace(normalized, ReplaceTag);
        normalized = _colorCloseRegex.Replace(normalized, "<color(stackcolor)>");
        normalized = _edgeColorCloseRegex.Replace(normalized, "<edgecolor(stackcolor)>");
        return normalized;
    }

    private static bool TryNormalizeMacroColorValue(string raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim().Trim('"');
        if (trimmed.Equals("stackcolor", StringComparison.OrdinalIgnoreCase))
            return false;

        bool startedWith0x = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        bool startedWithHash = trimmed.StartsWith('#');
        var hex = startedWith0x ? trimmed[2..] : (startedWithHash ? trimmed[1..] : trimmed);

        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return false;

        if (hex.Length == 6)
        {
            normalized = $"0xFF{hex}";
            return true;
        }

        if (hex.Length == 8)
        {
            if (startedWith0x)
                normalized = $"0x{hex}";
            else
                normalized = $"0x{hex[6..8]}{hex[..6]}";
            return true;
        }

        return false;
    }

    private static string? ExtractMacroValue(string tagContent)
    {
        var equalsIndex = tagContent.IndexOf('=', StringComparison.Ordinal);
        if (equalsIndex >= 0)
            return tagContent[(equalsIndex + 1)..].Trim().Trim('"');

        var openIndex = tagContent.IndexOf('(', StringComparison.Ordinal);
        var closeIndex = tagContent.LastIndexOf(')');
        if (openIndex >= 0 && closeIndex > openIndex)
            return tagContent[(openIndex + 1)..closeIndex].Trim().Trim('"');

        return null;
    }

    private static Vector2 CalculateIconSize(IDalamudTextureWrap wrap, float scale)
    {
        const float IconHeightScale = 1.25f;

        var textHeight = ImGui.GetTextLineHeight();
        var baselineHeight = MathF.Max(1f, textHeight - 2f * scale);
        var targetHeight = MathF.Max(baselineHeight, baselineHeight * IconHeightScale);
        var aspect = wrap.Width > 0 ? wrap.Width / (float)wrap.Height : 1f;
        return new Vector2(targetHeight * aspect, targetHeight);
    }

    public static DalamudSeString BuildFormattedPlayerName(string text, Vector4? textColor, Vector4? glowColor)
    {
        var b = new DalamudSeStringBuilder();

        if (glowColor is Vector4 glow)
            b.Add(new GlowPayload(glow));

        if (textColor is Vector4 color)
            b.Add(new ColorPayload(color));

        b.AddText(text ?? string.Empty);

        if (textColor is not null)
            b.Add(new ColorEndPayload());

        if (glowColor is not null)
            b.Add(new GlowEndPayload());

        return b.Build();
    }

    public static DalamudSeString BuildPlain(string text)
    {
        var b = new DalamudSeStringBuilder();
        b.AddText(text ?? string.Empty);
        return b.Build();
    }

    public static DalamudSeString BuildRichText(ReadOnlySpan<RichTextEntry> fragments)
    {
        var builder = new LuminaSeStringBuilder();

        foreach (var fragment in fragments)
        {
            if (string.IsNullOrEmpty(fragment.Text))
                continue;

            var hasColor = fragment.Color.HasValue;
            if (hasColor)
            {
                Vector4 color = fragment.Color!.Value;
                builder.PushColorRgba(color);
            }

            if (fragment.Bold)
                builder.AppendSetBold(enable: true);

            builder.Append(fragment.Text.AsSpan());

            if (fragment.Bold)
                builder.AppendSetBold(enable: false);

            if (hasColor)
                builder.PopColor();
        }

        return DalamudSeString.Parse(builder.ToArray());
    }

    public static DalamudSeString BuildRichText(params RichTextEntry[] fragments) => BuildRichText(fragments.AsSpan());
    public static void RenderSeString(DalamudSeString seString, Vector2 position, ImFontPtr? font = null, ImDrawListPtr? drawList = null)
    {
        drawList ??= ImGui.GetWindowDrawList();

        var drawParams = new SeStringDrawParams
        {
            Font = font ?? UiBuilder.MonoFont,
            Color = 0xFFFFFFFF,
            WrapWidth = float.MaxValue,
            TargetDrawList = drawList
        };

        ImGui.SetCursorScreenPos(position);
        ImGuiHelpers.SeStringWrapped(seString.Encode(), drawParams);

        var textSize = ImGui.CalcTextSize(seString.TextValue);
        if (textSize.Y <= 0f)
            textSize.Y = ImGui.GetTextLineHeight();

        ImGui.Dummy(new Vector2(0f, textSize.Y));
    }

    public static void RenderSeStringWrapped(DalamudSeString seString, float wrapWidth, ImFontPtr? font = null, ImDrawListPtr? drawList = null)
    {
        drawList ??= ImGui.GetWindowDrawList();

        var usedFont = font ?? ImGui.GetFont();
        var scaledFontSize = usedFont.FontSize * ImGuiHelpers.GlobalScale;
        var drawParams = new SeStringDrawParams
        {
            Font = usedFont,
            FontSize = scaledFontSize,
            Color = ImGui.GetColorU32(ImGuiCol.Text),
            WrapWidth = wrapWidth,
            TargetDrawList = drawList,
            ScreenOffset = ImGui.GetCursorScreenPos()
        };

        ImGuiHelpers.SeStringWrapped(seString.Encode(), drawParams);

        var calcWrapWidth = wrapWidth > 0f ? wrapWidth : -1f;
        var textSize = ImGui.CalcTextSize(seString.TextValue, wrapWidth: calcWrapWidth);
        if (textSize.Y <= 0f)
            textSize.Y = ImGui.GetTextLineHeight();

        ImGui.Dummy(new Vector2(0f, textSize.Y));
    }

    public static Vector2 RenderSeStringWithHitbox(DalamudSeString seString, Vector2 position, ImFontPtr? font = null, string? id = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var usedFont = font ?? UiBuilder.MonoFont;

        var textSize = ImGui.CalcTextSize(seString.TextValue);
        if (textSize.Y <= 0f)
        {
            textSize.Y = usedFont.FontSize;
        }

        var style = ImGui.GetStyle();
        var fontHeight = usedFont.FontSize > 0f ? usedFont.FontSize : ImGui.GetFontSize();
        var frameHeight = fontHeight + style.FramePadding.Y * 2f;
        var hitboxHeight = MathF.Max(frameHeight, textSize.Y);
        var verticalOffset = MathF.Max((hitboxHeight - textSize.Y) * 0.5f, 0f);

        var drawPos = new Vector2(position.X, position.Y + verticalOffset);
        var drawParams = new SeStringDrawParams
        {
            FontSize = usedFont.FontSize,
            ScreenOffset = drawPos,
            Font = usedFont,
            Color = 0xFFFFFFFF,
            WrapWidth = float.MaxValue,
            TargetDrawList = drawList
        };

        ImGui.SetCursorScreenPos(drawPos);

        ImGuiHelpers.SeStringWrapped(seString.Encode(), drawParams);

        ImGui.SetCursorScreenPos(position);
        if (id is not null)
        {
            ImGui.PushID(id);
        }
        else
        {
            ImGui.PushID(Interlocked.Increment(ref _seStringHitboxCounter));
        }

        try
        {
            ImGui.InvisibleButton("##hitbox", new Vector2(textSize.X, hitboxHeight));
        }
        finally
        {
            ImGui.PopID();
        }

        return new Vector2(textSize.X, hitboxHeight);
    }

    public static Vector2 RenderSeStringWithHitbox(DalamudSeString seString, Vector2 position, float? targetFontSize, ImFontPtr? font = null, string? id = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var usedFont = font ?? ImGui.GetFont();

        ImGui.PushFont(usedFont);
        Vector2 rawSize;
        float usedEffectiveSize;
        try
        {
            usedEffectiveSize = ImGui.GetFontSize();
            rawSize = ImGui.CalcTextSize(seString.TextValue);  
        }
        finally
        {
            ImGui.PopFont();
        }

        var desiredSize = targetFontSize ?? usedEffectiveSize;
        var scale = usedEffectiveSize > 0 ? (desiredSize / usedEffectiveSize) : 1f;

        var textSize = rawSize * scale;

        var style = ImGui.GetStyle();
        var frameHeight = desiredSize + style.FramePadding.Y * 2f;
        var hitboxHeight = MathF.Max(frameHeight, textSize.Y);
        var verticalOffset = MathF.Max((hitboxHeight - textSize.Y) * 0.5f, 0f);

        var drawPos = new Vector2(position.X, position.Y + verticalOffset);

        var drawParams = new SeStringDrawParams
        {
            TargetDrawList = drawList,
            ScreenOffset = drawPos,
            Font = usedFont,
            FontSize = desiredSize,
            Color = 0xFFFFFFFF,
            WrapWidth = float.MaxValue,
        };

        ImGui.SetCursorScreenPos(drawPos);
        ImGuiHelpers.SeStringWrapped(seString.Encode(), drawParams);

        ImGui.SetCursorScreenPos(position);
        ImGui.PushID(id ?? Interlocked.Increment(ref _seStringHitboxCounter).ToString());

        try
        {
            ImGui.InvisibleButton("##hitbox", new Vector2(textSize.X, hitboxHeight));
        }
        finally
        {
            ImGui.PopID();
        }

        return new Vector2(textSize.X, hitboxHeight);
    }

    public static Vector2 RenderIconWithHitbox(int iconId, Vector2 position, ImFontPtr? font = null, string? id = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var usedFont = font ?? UiBuilder.MonoFont;
        var iconMacro = $"<icon({iconId})>";
        var style = ImGui.GetStyle();
        var fontHeight = usedFont.FontSize > 0f ? usedFont.FontSize : ImGui.GetFontSize();
        var frameHeight = fontHeight + style.FramePadding.Y * 2f;
        Vector2 iconSize = DrawMacroAt(iconMacro, drawList, position, uint.MaxValue, frameHeight, fitHeight: false, font: usedFont);
        var hitboxHeight = MathF.Max(frameHeight, iconSize.Y);

        ImGui.SetCursorScreenPos(position);
        if (id is not null)
        {
            ImGui.PushID(id);
        }
        else
        {
            ImGui.PushID(Interlocked.Increment(ref _iconHitboxCounter));
        }

        try
        {
            ImGui.InvisibleButton("##iconHitbox", new Vector2(iconSize.X, hitboxHeight));
        }
        finally
        {
            ImGui.PopID();
        }

        return new Vector2(iconSize.X, hitboxHeight);
    }

    #region Internal Payloads

    public readonly record struct RichTextEntry(string Text, Vector4? Color = null, bool Bold = false);

    private abstract class AbstractColorPayload : Payload
    {
        protected byte Red { get; init; }
        protected byte Green { get; init; }
        protected byte Blue { get; init; }

        protected override byte[] EncodeImpl()
        {
            return [0x02, ChunkType, 0x05, 0xF6, Red, Green, Blue, 0x03];
        }

        protected override void DecodeImpl(BinaryReader reader, long endOfStream) { }

        public override PayloadType Type => PayloadType.Unknown;
        protected abstract byte ChunkType { get; }
    }

    private abstract class AbstractColorEndPayload : Payload
    {
        protected override byte[] EncodeImpl()
        {
            return [0x02, ChunkType, 0x02, 0xEC, 0x03];
        }

        protected override void DecodeImpl(BinaryReader reader, long endOfStream) { }

        public override PayloadType Type => PayloadType.Unknown;
        protected abstract byte ChunkType { get; }
    }

    private sealed class ColorPayload : AbstractColorPayload
    {
        protected override byte ChunkType => 0x13;

        public ColorPayload(Vector3 color)
        {
            Red = Math.Max((byte)1, (byte)(color.X * 255f));
            Green = Math.Max((byte)1, (byte)(color.Y * 255f));
            Blue = Math.Max((byte)1, (byte)(color.Z * 255f));
        }

        public ColorPayload(Vector4 color) : this(new Vector3(color.X, color.Y, color.Z)) { }
    }

    private sealed class ColorEndPayload : AbstractColorEndPayload
    {
        protected override byte ChunkType => 0x13;
    }

    private sealed class GlowPayload : AbstractColorPayload
    {
        protected override byte ChunkType => 0x14;

        public GlowPayload(Vector3 color)
        {
            Red = Math.Max((byte)1, (byte)(color.X * 255f));
            Green = Math.Max((byte)1, (byte)(color.Y * 255f));
            Blue = Math.Max((byte)1, (byte)(color.Z * 255f));
        }

        public GlowPayload(Vector4 color) : this(new Vector3(color.X, color.Y, color.Z)) { }
    }

    private sealed class GlowEndPayload : AbstractColorEndPayload
    {
        protected override byte ChunkType => 0x14;
    }

    #endregion
}
