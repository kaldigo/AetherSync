using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace LightlessSync.Services.Animation;

internal static class ReferenceFrameSamplingBounds
{
    internal static AnimationRejection? ValidateSamples(ReadOnlySpan<byte> samples, int elementBytes)
    {
        int at = 0;
        Vector128<float> maximum = Vector128.Create(float.MaxValue);

        for (; at <= samples.Length - elementBytes - 16; at += 16)
        {
            Vector128<float> current = MemoryMarshal.Read<Vector128<float>>(samples[at..]);
            Vector128<float> next = MemoryMarshal.Read<Vector128<float>>(samples[(at + elementBytes)..]);

            if (!Vector128.LessThanOrEqualAll(Vector128.Abs(current), maximum)
                || !Vector128.LessThanOrEqualAll(Vector128.Abs(next), maximum)
                || !Vector128.LessThanOrEqualAll(Vector128.Abs(current + (next - current)), maximum))
                break;
        }

        for (; at < samples.Length; at += sizeof(float))
        {
            float current = BinaryPrimitives.ReadSingleLittleEndian(samples[at..]);

            if (!float.IsFinite(current))
                return new(AnimationRejectionKind.Malformed, "Reference motion sample is nonfinite");

            if (at + elementBytes >= samples.Length)
                continue;

            float next = BinaryPrimitives.ReadSingleLittleEndian(samples[(at + elementBytes)..]);

            if (float.IsFinite(next) && !float.IsFinite(current + (next - current)))
                return new(AnimationRejectionKind.Malformed, "Reference motion sample interpolation overflows");
        }

        return null;
    }

    internal static AnimationRejection? Validate(int samples, float duration)
    {
        if (float.IsNaN(duration))
            return new(AnimationRejectionKind.Malformed, "Reference motion duration produces a nonfinite sampling step");

        if (!(duration > 0)) return null;

        if (samples < 2)
            return new(AnimationRejectionKind.Malformed, "Positive-duration reference motion requires at least two samples");

        if (!float.IsFinite(duration))
            return new(AnimationRejectionKind.Malformed, "Reference motion duration produces a nonfinite sampling step");

        try
        {
            double intervals = (float)(samples - 1);
            (double minimum, double maximum) = Reciprocal(intervals, intervals);
            double stepMinimum = LowerProduct(minimum, duration);
            double stepMaximum = FloatInterpolationBounds.Multiply(maximum, duration);
            (_, double reciprocalMaximum) = Reciprocal(stepMinimum, stepMaximum);
            double position = FloatInterpolationBounds.Multiply(reciprocalMaximum, duration);

            if (position >= 2147483648.0)
                throw new InvalidDataException("Reference motion position exceeds signed index conversion");

            return null;
        }
        catch (InvalidDataException)
        {
            return new(AnimationRejectionKind.Unsupported, "Reference motion sampling step cannot be bounded within safe native indices");
        }
    }

    private static (double Minimum, double Maximum) Reciprocal(double minimum, double maximum)
    {
        if (minimum < FloatInterpolationBounds.MinimumNormal || !double.IsFinite(maximum) || maximum > float.MaxValue)
            throw new InvalidDataException();

        double error = FloatInterpolationBounds.ReciprocalError;
        double initialMinimum = (1 - error) / maximum;
        double initialMaximum = (1 + error) / minimum;

        if (initialMinimum < FloatInterpolationBounds.MinimumNormal || initialMaximum > float.MaxValue)
            throw new InvalidDataException();

        double factorMinimum = 2 - (1 + error + FloatInterpolationBounds.Error(1 + error));
        double factorMaximum = 2 - (1 - error - FloatInterpolationBounds.Error(1 - error));
        factorMinimum -= FloatInterpolationBounds.Error(factorMinimum);
        factorMaximum += FloatInterpolationBounds.Error(factorMaximum);

        return (LowerProduct(initialMinimum, factorMinimum),
            FloatInterpolationBounds.Multiply(initialMaximum, factorMaximum));
    }

    private static double LowerProduct(double left, double right)
    {
        double exact = left * right;
        double minimum = Math.BitDecrement(exact - FloatInterpolationBounds.Error(exact));

        if (minimum < FloatInterpolationBounds.MinimumNormal)
            throw new InvalidDataException();

        return minimum;
    }
}
