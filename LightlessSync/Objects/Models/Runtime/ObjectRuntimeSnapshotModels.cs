using System.Numerics;
using OrientedBounds = FFXIVClientStructs.FFXIV.Common.Math.OrientedBounds;

namespace LightlessSync.Objects.Models;

internal sealed record ObjectBoundsSnapshot(
    Guid Id,
    string Name,
    ObjectKind Kind,
    Vector3 Min,
    Vector3 Max,
    OrientedBounds? LocalBounds,
    ObjectOverlayShapeSnapshot? OverlayShape);

internal enum ObjectOverlayShapeKind
{
    Sphere,
    Cone,
    SquarePyramid,
}

internal sealed record ObjectOverlayShapeSnapshot(
    ObjectOverlayShapeKind Kind,
    Matrix4x4 Transform,
    float Range,
    float AngleDegrees);

internal readonly record struct ObjectLocationScope(
    ushort WorldId,
    uint TerritoryId,
    uint DivisionId,
    uint WardId,
    uint HouseId,
    uint RoomId)
{
    public bool IsValid
        => WorldId != 0 && TerritoryId != 0;
}

internal enum ObjectSceneSourceKind
{
    Standalone = 1,
    DefaultLayout = 2,
    TemporaryLayout = 3,
}

internal readonly record struct ObjectSceneSource(
    ObjectSceneSourceKind Kind,
    Guid? LayoutId,
    string SourceKey);

internal enum ObjectRuntimeStateKind
{
    Active = 1,
    Inactive = 2,
    LocationMismatch = 3,
    LoadFailed = 4,
}

internal sealed record ObjectRuntimeStateSnapshot(
    Guid Id,
    ObjectRuntimeStateKind State,
    string? FailureCode);
