using System;

namespace LightlessSync.UI.FreyjaUI;

internal static class SettingsActionButtonScope
{
    [ThreadStatic]
    private static int _depth;

    public static bool IsEnabled => _depth > 0;

    public static IDisposable Push()
    {
        _depth++;
        return new Scope();
    }

    private readonly struct Scope : IDisposable
    {
        public void Dispose()
        {
            _depth = Math.Max(0, _depth - 1);
        }
    }
}
