using static LightlessSync.Services.Animation.FloatInterpolationBounds;

namespace LightlessSync.Services.Animation;

internal static class QuaternionBlendBounds
{
    private const double DoubleError = 1.0 / 4503599627370496;

    internal static string? Check(double minimumSquaredLength, double maximumComponent)
    {
        try
        {
            double minimum = Math.BitDecrement(minimumSquaredLength * (1 - 4 * DoubleError));
            double dotError = NormError(maximumComponent);
            double blendError = Math.BitIncrement(8 * RoundError * maximumComponent + 8 * MinimumNormal);
            double exactMinimum = Math.BitDecrement(0.5 * (minimum - dotError));

            if (!(exactMinimum > 0)) return "Quaternion hemisphere blend has no positive length bound";

            double length = Math.BitDecrement(Math.Sqrt(exactMinimum)) - 2 * blendError;

            if (!(length > 0)) return "Quaternion blend rounding can erase its length bound";

            double component = Bound(maximumComponent + blendError);
            double normMinimum = Math.BitDecrement(length * length * (1 - 4 * DoubleError) - NormError(component));

            if (!(normMinimum >= MinimumNormal)) return "Quaternion blend norm cannot be bounded away from denormals";

            double normMaximum = NormBound(component);
            double inverse = Bound((1 + ReciprocalError) / Math.BitDecrement(Math.Sqrt(normMinimum)));
            double refined = Bound(Bound(3 + Bound(Bound(normMaximum * inverse) * inverse)) * Bound(inverse * 0.5));
            _ = Bound(refined * component);

            return null;
        }
        catch (InvalidDataException exception)
        {
            return exception.Message;
        }
    }

    private static double NormError(double component)
    {
        double product = Bound(component * component);
        double pair = Bound(2 * product);
        _ = Bound(2 * pair);

        return Math.BitIncrement(4 * Error(component * component) + 2 * Error(2 * product) + Error(2 * pair));
    }

    private static double NormBound(double component) => Bound(2 * Bound(2 * Bound(component * component)));
}
