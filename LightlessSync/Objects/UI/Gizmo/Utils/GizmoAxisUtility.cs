using LightlessSync.Objects.Models;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal static class GizmoAxisUtility
{
    public static int ToIndex(GizmoAxis axis)
        => axis switch
        {
            GizmoAxis.X => 0,
            GizmoAxis.Y => 1,
            GizmoAxis.Z => 2,
            _ => -1,
        };

    public static Vector3 ToUnitVector(GizmoAxis axis)
        => axis switch
        {
            GizmoAxis.X => Vector3.UnitX,
            GizmoAxis.Y => Vector3.UnitY,
            GizmoAxis.Z => Vector3.UnitZ,
            _ => Vector3.Zero,
        };
}
