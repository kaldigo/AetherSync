using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal static class SettingsPageChromeScope
{
    [ThreadStatic]
    private static int _depth;

    [ThreadStatic]
    private static bool _hasAccent;

    [ThreadStatic]
    private static Vector4 _lastAccent;

    public static bool IsEnabled => _depth > 0;

    public static IDisposable Push()
    {
        if (_depth == 0)
        {
            _hasAccent = false;
            _lastAccent = default;
        }

        _depth++;
        return new Scope();
    }

    public static void RegisterAccent(Vector4 accentColor)
    {
        if (!IsEnabled)
        {
            return;
        }

        _lastAccent = accentColor;
        _hasAccent = true;
    }

    public static Vector4 ResolveAccent(Vector4 fallbackAccent)
        => _hasAccent ? _lastAccent : fallbackAccent;

    private static void Pop()
    {
        _depth = Math.Max(0, _depth - 1);
        if (_depth == 0)
        {
            _hasAccent = false;
            _lastAccent = default;
        }
    }

    // This struct is used to ensure that the depth is decremented when the scope is disposed.
    private readonly struct Scope : IDisposable
    {
        public void Dispose() => Pop();
    }
}
