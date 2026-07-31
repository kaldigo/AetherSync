using LightlessSync.Services;
using System.Runtime.CompilerServices;
using System.Text;

namespace LightlessSync.Utils;

[InterpolatedStringHandler]
public readonly ref struct LightlessInterpolatedStringHandler
{
    private readonly StringBuilder? _logMessageStringbuilder;

    public LightlessInterpolatedStringHandler(int literalLength, int formattedCount)
    {
        _logMessageStringbuilder = new StringBuilder(literalLength);
    }

    public LightlessInterpolatedStringHandler(int literalLength, int formattedCount, PerformanceCollectorService performanceCollector, out bool shouldAppend)
    {
        shouldAppend = performanceCollector.IsCollectionEnabled;
        _logMessageStringbuilder = shouldAppend ? new StringBuilder(literalLength) : null;
    }

    public void AppendLiteral(string s)
    {
        _logMessageStringbuilder?.Append(s);
    }

    public void AppendFormatted<T>(T t)
    {
        _logMessageStringbuilder?.Append(t?.ToString());
    }

    public string BuildMessage() => _logMessageStringbuilder?.ToString() ?? string.Empty;
}
