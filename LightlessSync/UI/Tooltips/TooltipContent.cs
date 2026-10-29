using Dalamud.Interface;
using System.Numerics;

namespace LightlessSync.UI.Tooltips;

internal enum TooltipTone { Normal, Muted, Accent, Positive, Warning, Negative, Enabled, Disabled }
internal enum TooltipBlockKind { Text, Row, Section, Separator, Shortcut, Table }

internal readonly record struct TooltipBlock(TooltipBlockKind Kind, string Text, string Value = "",
    TooltipTone Tone = TooltipTone.Normal, bool Secondary = false, string ValueSuffix = "",
    FontAwesomeIcon Icon = FontAwesomeIcon.None, TooltipTable? Table = null, Vector4? Color = null);

internal sealed class TooltipContent(string? title = null, FontAwesomeIcon icon = FontAwesomeIcon.None)
{
    private readonly List<TooltipBlock> _blocks = [];
    public string Title { get; } = title ?? string.Empty;
    public FontAwesomeIcon Icon { get; } = icon;
    public string Status { get; init; } = string.Empty;
    public TooltipTone StatusTone { get; init; } = TooltipTone.Muted;
    public IReadOnlyList<TooltipBlock> Blocks => _blocks;

    public TooltipContent Text(string? text, TooltipTone tone = TooltipTone.Normal, FontAwesomeIcon icon = FontAwesomeIcon.None, Vector4? color = null)
        => Add(TooltipBlockKind.Text, text, tone: tone, icon: icon, color: color);

    public TooltipContent Row(string label, string? value, bool secondary = false, TooltipTone tone = TooltipTone.Normal, string valueSuffix = "")
        => Add(TooltipBlockKind.Row, label, value ?? string.Empty, tone, secondary, valueSuffix);

    public TooltipContent Section(string title)
        => Add(TooltipBlockKind.Section, title);

    public TooltipContent Warning(string? text)
        => Text(text, TooltipTone.Warning);

    public TooltipContent Shortcut(string input, string action)
        => Add(TooltipBlockKind.Shortcut, input, action);

    public TooltipContent Separator()
    {
        _blocks.Add(new(TooltipBlockKind.Separator, string.Empty));
        return this;
    }

    public TooltipContent Table(TooltipTable table)
    {
        if (table.Rows.Count > 0)
            _blocks.Add(new(TooltipBlockKind.Table, string.Empty, Table: table));
        return this;
    }

    private TooltipContent Add(TooltipBlockKind kind, string? text, string value = "", TooltipTone tone = TooltipTone.Normal,
        bool secondary = false, string valueSuffix = "", FontAwesomeIcon icon = FontAwesomeIcon.None, Vector4? color = null)
    {
        if (!string.IsNullOrEmpty(text) || kind == TooltipBlockKind.Row)
            _blocks.Add(new(kind, text ?? string.Empty, value, tone, secondary, valueSuffix, icon, Color: color));
        return this;
    }

    public static TooltipContent FromText(string? text)
    {
        TooltipContent content = new();
        if (string.IsNullOrWhiteSpace(text))
            return content;
        foreach (string section in text.Split([UiSharedService.TooltipSeparator], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (content._blocks.Count > 0)
                content.Separator();
            content.Text(section);
        }
        return content;
    }
}

internal static class TooltipSizing
{
    public static float WrapWidth(float measured, float available)
        => measured <= available ? 0f : MathF.Max(1f, available);

    public static float ShortcutInputWidth(float measured, float width, float scale)
        => MathF.Max(1f, MathF.Min(measured + scale, width - 18f * scale));

    public static float ContentWidth(TooltipContent content, Func<string, float> measure, float maximum, float gap, float iconWidth, float tableGap = TooltipTable.ColumnGap)
    {
        float width = measure(content.Title) + (content.Title.Length > 0 && content.Icon != FontAwesomeIcon.None ? iconWidth : 0f);
        if (content.Status.Length > 0)
            width += gap + measure(content.Status);
        float labels = 0f;
        float values = 0f;
        foreach (TooltipBlock block in content.Blocks)
        {
            if (block.Kind == TooltipBlockKind.Row)
            {
                labels = MathF.Max(labels, measure(block.Text) + (block.Secondary ? gap / 2f : 0f));
                values = MathF.Max(values, measure(block.Value) + measure(block.ValueSuffix));
                width = MathF.Max(width, labels + gap + values);
            }
            else
            {
                labels = values = 0f;
                float blockWidth = block.Table is { } table
                    ? table.MeasureColumns(measure, iconWidth).Sum() + Math.Max(0, table.Headings.Count - 1) * tableGap
                    : measure(block.Text) + (block.Icon != FontAwesomeIcon.None ? iconWidth : 0f)
                        + (block.Kind == TooltipBlockKind.Shortcut ? gap + measure(block.Value) : 0f);
                width = MathF.Max(width, blockWidth);
            }
        }
        return Math.Clamp(width, 1f, MathF.Max(1f, maximum));
    }

    public static (float Label, float Value) Columns(float width, float naturalLabel, float naturalValue, float gap)
    {
        float available = MathF.Max(2f, width - gap);
        float value = Math.Clamp(naturalValue, available * 0.25f, available * 0.6f);
        float label = Math.Clamp(naturalLabel, 1f, MathF.Max(1f, available - value));
        return (label, MathF.Max(1f, available - label));
    }
}
