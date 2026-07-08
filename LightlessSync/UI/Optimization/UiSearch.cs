namespace LightlessSync.UI.Optimization;

internal static class UiSearch
{
    public static string Normalize(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : text.Trim();

    public static bool Matches(string? text, string filter)
        => filter.Length == 0 || (!string.IsNullOrEmpty(text) && text.Contains(filter, StringComparison.OrdinalIgnoreCase));
}
