using System;

namespace LightlessSync.UI.FreyjaUI;

internal static class SettingsSliderScope
{
    [ThreadStatic]
    private static int _depth;

    public static bool IsEnabled => _depth > 0;

    public static IDisposable Push()
    {
        _depth++;
        return new Scope();
    }

    private static void Pop()
    {
        _depth = Math.Max(0, _depth - 1);
    }

    // This struct is used to ensure that the depth is decremented when the scope is disposed.
    private readonly struct Scope : IDisposable
    {
        public void Dispose() => Pop();
    }
}
