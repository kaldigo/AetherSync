using System.Numerics;

namespace LightlessSync.Objects.Utils;

internal static class ObjectMathUtility
{
    public const float DirectionEpsilonSquared = 0.0001f;
    public const float ScalarEpsilon = 0.00001f;
    public const float ChangeEpsilonSquared = 0.000001f;

    public static bool HasLength(float value)
        => MathF.Abs(value) > ScalarEpsilon;

    public static bool HasLength(Vector2 value)
        => value.LengthSquared() > DirectionEpsilonSquared;

    public static bool HasLength(Vector3 value)
        => value.LengthSquared() > DirectionEpsilonSquared;

    public static bool HasLength(Quaternion value)
        => value.LengthSquared() > DirectionEpsilonSquared;

    public static bool HasMeaningfulChange(Vector3 nextValue, Vector3 lastValue)
        => Vector3.DistanceSquared(nextValue, lastValue) >= ChangeEpsilonSquared;

    public static bool IsNearlyZero(float value)
        => MathF.Abs(value) <= ScalarEpsilon;

    public static bool TryNormalize(Vector2 value, out Vector2 normalizedValue)
    {
        normalizedValue = default;
        if (!HasLength(value))
        {
            return false;
        }

        normalizedValue = Vector2.Normalize(value);
        return true;
    }

    public static bool TryNormalize(Vector3 value, out Vector3 normalizedValue)
    {
        normalizedValue = default;
        if (!HasLength(value))
        {
            return false;
        }

        normalizedValue = Vector3.Normalize(value);
        return true;
    }
}
