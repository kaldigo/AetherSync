namespace LightlessSync.Services.Animation;

internal static class FloatInterpolationBounds
{
    internal const double MinimumNormal = 1.1754943508222875e-38;
    internal const double RoundError = 1.0 / 8388608;
    internal const double ReciprocalError = 1.5 / 4096;

    internal static double Error(double magnitude) => Math.BitIncrement(magnitude * RoundError + MinimumNormal);
    internal static double Add(double left, double right) => Bound(left + right);
    internal static double Multiply(double left, double right) => Bound(left * right);

    internal static double Bound(double magnitude)
    {
        if (magnitude is 0) return 0;
        double result = Math.BitIncrement(magnitude + Error(magnitude));
        if (!double.IsFinite(result) || result > float.MaxValue)
            throw new InvalidDataException("Interpolation intermediate cannot be bounded within finite float storage");
        return result;
    }
}
