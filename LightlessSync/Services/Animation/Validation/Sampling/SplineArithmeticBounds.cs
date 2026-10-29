using static LightlessSync.Services.Animation.FloatInterpolationBounds;

namespace LightlessSync.Services.Animation;

internal static class SplineArithmeticBounds
{
    internal static string? Check(ReadOnlySpan<byte> knots, int degree, int lastPoint, float frameDuration,
        float maximumFrame, double controlMagnitude)
    {
        try
        {
            if (Math.Abs((double)frameDuration) < MinimumNormal)
                return "Curve frame duration is zero or denormal";

            double time = Bound(Math.Abs((double)frameDuration) * Bound(maximumFrame));
            controlMagnitude = Bound(controlMagnitude);

            if (CheckCurveEnvelope(degree, frameDuration, time, controlMagnitude))
                return null;

            for (int span = degree; span <= lastPoint; ++span)
            {
                if (span != degree && span != lastPoint && knots[span] == knots[span + 1]) continue;

                ReadOnlySpan<byte> selected = knots.Slice(span - degree + 1, 2 * degree);
                CheckSpan(selected, degree, frameDuration, time, controlMagnitude);
            }

            return null;
        }
        catch (InvalidDataException exception)
        {
            return exception.Message;
        }
    }

    private static bool CheckCurveEnvelope(int degree, double duration, double time, double control)
    {
        try
        {
            double maximum = Math.Abs(byte.MaxValue * duration);
            double reciprocal = Reciprocal(maximum, maximum, Math.Abs(duration), maximum, time);
            Span<double> distances = stackalloc double[6];
            Span<double> reciprocals = stackalloc double[6];
            distances.Fill(Add(Bound(maximum), time));
            reciprocals.Fill(reciprocal);
            CheckPolynomial(degree, distances, reciprocals, control);

            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static void CheckSpan(ReadOnlySpan<byte> knots, int degree, double duration, double time, double control)
    {
        Span<double> distance = stackalloc double[6];
        Span<double> reciprocal = stackalloc double[6];

        for (int i = 0; i < knots.Length; ++i)
            distance[i] = Add(Bound(Math.Abs(knots[i] * duration)), time);

        int middle = degree - 1;
        reciprocal[0] = Reciprocal(knots[middle], knots[middle + 1], duration, time);

        if (degree > 1)
        {
            reciprocal[1] = Reciprocal(knots[middle - 1], knots[middle + 1], duration, time);
            reciprocal[2] = Reciprocal(knots[middle], knots[middle + 2], duration, time);
        }

        if (degree == 3)
        {
            reciprocal[3] = Reciprocal(knots[0], knots[3], duration, time);
            reciprocal[4] = Reciprocal(knots[1], knots[4], duration, time);
            reciprocal[5] = Reciprocal(knots[2], knots[5], duration, time);
        }

        CheckPolynomial(degree, distance, reciprocal, control);
    }

    private static void CheckPolynomial(int degree, ReadOnlySpan<double> distance, ReadOnlySpan<double> reciprocal, double control)
    {
        if (degree == 1)
        {
            double weight = Multiply(reciprocal[0], distance[0]);
            _ = Add(Multiply(Add(control, control), weight), control);

            return;
        }

        int middle = degree - 1;
        double left = Multiply(reciprocal[1], Multiply(distance[middle + 1], reciprocal[0]));
        double right = Multiply(reciprocal[2], Multiply(distance[middle], reciprocal[0]));

        if (degree == 2)
        {
            double first = Multiply(distance[2], left);
            double second = Add(Multiply(distance[3], right), Multiply(distance[0], left));
            double third = Multiply(distance[1], right);
            _ = Add(Add(Multiply(second, control), Multiply(first, control)), Multiply(third, control));

            return;
        }

        double outerLeft = Multiply(reciprocal[3], Multiply(distance[3], left));
        double inner = Multiply(reciprocal[4],
            Add(Multiply(distance[4], right), Multiply(distance[1], left)));
        double outerRight = Multiply(reciprocal[5], Multiply(distance[2], right));
        double a = Multiply(Multiply(distance[3], outerLeft), control);
        double b = Multiply(control, Add(Multiply(distance[4], inner), Multiply(distance[0], outerLeft)));
        double c = Multiply(Add(Multiply(distance[5], outerRight), Multiply(distance[1], inner)), control);
        double d = Multiply(Multiply(distance[2], outerRight), control);
        _ = Add(Add(c, Add(a, b)), d);
    }

    private static double Reciprocal(byte low, byte high, double duration, double time)
    {
        double lowMagnitude = Math.Abs(low * duration), highMagnitude = Math.Abs(high * duration);
        double width = Math.Abs((high - low) * duration);

        return Reciprocal(lowMagnitude, highMagnitude, width, width, time);
    }

    private static double Reciprocal(double lowMagnitude, double highMagnitude, double minimumWidth, double maximumWidth, double time)
    {
        double error = Error(lowMagnitude) + Error(highMagnitude)
            + Error(Bound(lowMagnitude) + time) + Error(Bound(highMagnitude) + time);
        error += Error(maximumWidth + error);
        double minimum = Math.BitDecrement(minimumWidth - error);

        if (minimum < MinimumNormal)
            throw new InvalidDataException("Interpolation denominator cannot be bounded away from zero or denormals");

        double maximum = Bound(maximumWidth + error);
        double reciprocal = Bound((1 + ReciprocalError) / minimum);

        return Multiply(Add(2, Multiply(maximum, reciprocal)), reciprocal);
    }

}
