using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

/// <summary>
/// Settings action button scope. 
/// When this is enabled, the settings action button will be shown in the top right corner of the settings window.
/// </summary>
internal static class SettingsActionButtonScope
{
    [ThreadStatic]
    private static int _depth;

    [ThreadStatic]
    private static Vector4? _accentOverride;

    public static bool IsEnabled => _depth > 0;

    public static Vector4? AccentOverride => _accentOverride;

    /// <summary>
    /// Pushes a new settings action button scope.
    /// </summary>
    /// <returns></returns>
    public static IDisposable Push()
    {
        _depth++;
        return new Scope();
    }

    /// <summary>
    /// Pushes an accent color override for the settings action button.
    /// </summary>
    /// <param name="accentColor"></param>
    /// <returns></returns>
    public static IDisposable PushAccent(Vector4 accentColor)
    {
        var previous = _accentOverride;
        _accentOverride = accentColor;
        return new AccentScope(previous);
    }

    private static void PopScope()
        => _depth = Math.Max(0, _depth - 1);

    private static void RestoreAccent(Vector4? previous)
        => _accentOverride = previous;

    private readonly struct Scope : IDisposable
    {
        public void Dispose() => PopScope();
    }

    private readonly struct AccentScope(Vector4? previous) : IDisposable
    {
        public void Dispose() => RestoreAccent(previous);
    }
}
