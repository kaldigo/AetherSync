using LightlessSync.Objects.Filesystem.Configuration;

namespace LightlessSync.Objects.Rendering.Primitives;

internal readonly record struct PrimitiveDrawState(
    DrawDepthMode DepthMode,
    int AntiAliasing,
    bool DrawOverGameUi);
