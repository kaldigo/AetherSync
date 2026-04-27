using System.Numerics;

namespace LightlessSync.Objects.Models;

internal sealed record ObjectPlacementOverrides
{
    public bool? Visible { get; init; }
    public string? FolderPath { get; init; }
    public Vector3? Scale { get; init; }
    public ObjectData? Model { get; init; }
}
