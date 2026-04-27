using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal static class ObjectGizmoSnapBasisUtility
{
    public static ObjectSnapBasis World { get; } = new(Vector3.Zero, Quaternion.Identity);

    private static ObjectSnapBasis IdentityLocal { get; } = new(Vector3.Zero, Quaternion.Identity);

    public static ObjectSnapBasis CreateLocal(Quaternion rotation)
        => !ObjectMathUtility.HasLength(rotation)
            ? IdentityLocal
            : new ObjectSnapBasis(Vector3.Zero, rotation);
}
