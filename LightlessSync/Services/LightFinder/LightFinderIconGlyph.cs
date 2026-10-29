namespace LightlessSync.Services.LightFinder;

internal sealed class LightFinderIconGlyph
{
    private string? _input;
    private string _glyph = LightFinderPlateHandler.NormalizeIconGlyph(null);

    public string Get(string? input)
    {
        if (string.Equals(input, _input, StringComparison.Ordinal))
            return _glyph;

        string glyph = LightFinderPlateHandler.NormalizeIconGlyph(input);
        _input = input;
        _glyph = glyph;
        return glyph;
    }
}
