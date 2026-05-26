namespace LightlessSync.Objects.Filesystem.Configuration;

internal enum DrawMode
{
    Automatic,
    ImGui,
    Native,
}

internal enum DrawDepthMode
{
    AlwaysVisible,
    Occluded,
    InvertOccluded,
}

internal sealed class RenderingConfiguration
{
    public required DrawMode DrawMode { get; set; }
    public required DrawDepthMode DepthMode { get; set; }
    public required bool DrawOverGameUi { get; set; }

    public static RenderingConfiguration CreateDefault()
        => new()
        {
            DrawMode = DrawMode.Automatic,
            DepthMode = DrawDepthMode.AlwaysVisible,
            DrawOverGameUi = false,
        };

    public RenderingConfiguration Copy()
        => new()
        {
            DrawMode = DrawMode,
            DepthMode = DepthMode,
            DrawOverGameUi = DrawOverGameUi,
        };
}
