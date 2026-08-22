namespace LightlessSync.WebAPI.Files;

internal static class FileHttpResponseDiagnostics
{
    private const int MaxBodyLogLength = 512;

    public static string TrimBody(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "<empty>";
        }

        var normalized = content.ReplaceLineEndings(" ").Trim();
        return normalized.Length <= MaxBodyLogLength
            ? normalized
            : normalized[..MaxBodyLogLength] + "...";
    }
}
