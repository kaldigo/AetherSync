using LightlessSync.API.Dto.CharaData;
using Lumina.Excel.Sheets;
using System.Numerics;

namespace LightlessSync.Services.CharaData.Models;

public sealed record PoseEntryExtended : PoseEntry
{
    internal PoseEntryExtended(PoseEntry basePose, CharaDataMetaInfoExtendedDto parent) : base(basePose)
    {
        HasPoseData = !string.IsNullOrEmpty(basePose.PoseData);
        HasWorldData = (WorldData ?? default) != default;
        if (HasWorldData)
        {
            Position = new(basePose.WorldData!.Value.PositionX, basePose.WorldData!.Value.PositionY, basePose.WorldData!.Value.PositionZ);
            Rotation = new(basePose.WorldData!.Value.RotationX, basePose.WorldData!.Value.RotationY, basePose.WorldData!.Value.RotationZ, basePose.WorldData!.Value.RotationW);
        }
        MetaInfo = parent;
    }

    public CharaDataMetaInfoExtendedDto MetaInfo { get; }
    public bool HasPoseData { get; }
    public bool HasWorldData { get; }
    public Vector3 Position { get; } = new();
    public Vector2 MapCoordinates { get; private set; } = new();
    public Quaternion Rotation { get; } = new();
    public Map Map { get; private set; }
    public string WorldDataDescriptor { get; private set; } = string.Empty;

    internal void ResolveMapData(DalamudUtilService dalamudUtilService)
    {
        if (!HasWorldData) return;
        var resolved = WorldDataDescription.Resolve(dalamudUtilService, WorldData!.Value);
        Map = resolved.Map;
        MapCoordinates = resolved.Coordinates;
        WorldDataDescriptor = resolved.Description;
    }
}
