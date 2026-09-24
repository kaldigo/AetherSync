using Dalamud.Interface;
using System.Numerics;

namespace LightlessSync.UI.Tooltips;

internal readonly record struct TooltipCell(string Text, TooltipTone Tone = TooltipTone.Normal,
    FontAwesomeIcon Icon = FontAwesomeIcon.None, Vector4? Color = null)
{
    public static TooltipCell State(bool enabled, bool fullText = false)
    {
        string text = enabled ? "On" : "Off";
        if (fullText)
            text = enabled ? "Enabled" : "Disabled";
        return new(text, enabled ? TooltipTone.Enabled : TooltipTone.Disabled, enabled ? FontAwesomeIcon.Check : FontAwesomeIcon.Minus);
    }
}

internal sealed class TooltipTable(params string[] headings)
{
    internal const float ColumnGap = 12f;
    private readonly List<TooltipCell[]> _rows = [];
    public IReadOnlyList<string> Headings { get; } = headings;
    public IReadOnlyList<TooltipCell[]> Rows => _rows;
    public bool HasHeadings => Headings.Any(heading => !string.IsNullOrEmpty(heading));

    public TooltipTable Row(params TooltipCell[] cells)
    {
        if (cells.Length == 0 || cells.Length != Headings.Count)
            throw new ArgumentException("Tooltip cells must match the column count.", nameof(cells));
        _rows.Add(cells);
        return this;
    }

    public float[] MeasureColumns(Func<string, float> measure, float iconWidth)
    {
        float[] widths = new float[Headings.Count];
        for (int column = 0; column < widths.Length; ++column)
        {
            widths[column] = measure(Headings[column] ?? string.Empty);
            foreach (TooltipCell[] row in Rows)
                widths[column] = MathF.Max(widths[column], measure(row[column].Text ?? string.Empty)
                    + (row[column].Icon == FontAwesomeIcon.None ? 0f : iconWidth));
        }
        return widths;
    }
}
