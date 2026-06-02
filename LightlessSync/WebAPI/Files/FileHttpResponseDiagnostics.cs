namespace LightlessSync.WebAPI.Files;

internal static class FileHttpResponseDiagnostics
{
    private const int MaxBodyLogLength = 512;

    public static async Task<string> ReadTrimmedBodyAsync(HttpContent content, CancellationToken token)
    {
        var body = await content.ReadAsStringAsync(token).ConfigureAwait(false);
        return TrimBody(body);
    }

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
