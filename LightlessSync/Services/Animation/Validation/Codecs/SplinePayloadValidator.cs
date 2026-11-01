using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace LightlessSync.Services.Animation;

internal ref struct SplinePayloadValidator(ReadOnlySpan<byte> bytes, long nativeReadableBytes = -1, float frameDuration = 1,
    int remainingWork = 2_000_000, float maximumLocalFrame = 0)
{
    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private readonly long _nativeReadableBytes = nativeReadableBytes < 0 ? bytes.Length : nativeReadableBytes;
    private readonly float _frameDuration = frameDuration;
    private readonly float _maximumLocalFrame = maximumLocalFrame;
    private int _at;
    private int _requiredTailPadding;
    private int _remainingWork = remainingWork;
    private AnimationRejectionKind _failureKind = AnimationRejectionKind.Malformed;
    private ReadOnlySpan<byte> _knots;
    private int _degree;
    private int _lastPoint;

    internal readonly record struct Result(int RequiredTailPadding, string? Reason,
        AnimationRejectionKind Kind = AnimationRejectionKind.Malformed, int WorkUsed = 0);

    internal static Result Inspect(ReadOnlySpan<byte> data, long[] offsets, long[] floatOffsets, int blocks, int tracks, int maskSize,
        float frameDuration = 1, int maximumSampleFrame = 0, int frameStride = 1, int workBudget = 2_000_000)
    {
        int padding = 0;
        int work = workBudget;
        long nativeReadableBytes = (long)data.Length + AnimationGuardPolicy.NativeByteArrayReadableTail;
        SplinePayloadValidator reader = default;
        int lastSampleBlock = maximumSampleFrame > 0 ? Math.Min((maximumSampleFrame - 1) / frameStride, blocks - 1) : 0;

        try
        {
            for (int block = 0; block < blocks; ++block)
            {
                int start = checked((int)offsets[block]);
                int end = block + 1 < blocks ? checked((int)offsets[block + 1]) : data.Length;
                int maximumLocalFrame = block < lastSampleBlock ? frameStride
                    : block == lastSampleBlock ? maximumSampleFrame - block * frameStride : 0;
                float maximumPosition = maximumLocalFrame > 0 ? (float)(maximumLocalFrame - 1) + 1f : 0f;
                reader = new(data.Slice(start, end - start), nativeReadableBytes - start, frameDuration, work, maximumPosition);

                if ((start & 3) != 0) throw reader.Unsupported("Unaligned spline block is not supported");

                reader.Charge(1);
                reader.Skip(maskSize);
                ReadOnlySpan<byte> masks = data.Slice(start, checked(tracks * 4));

                for (int track = 0; track < tracks; ++track)
                {
                    int quantization = masks[track * 4];
                    reader.Vector(quantization & 3, masks[track * 4 + 1]);
                    reader.Rotation((quantization >> 2) & 15, masks[track * 4 + 2]);
                    reader.Vector(quantization >> 6, masks[track * 4 + 3]);
                }

                if (reader._at != floatOffsets[block])
                    throw new InvalidDataException($"Track cursor {reader._at} differs from float payload offset {floatOffsets[block]}");

                padding = Math.Max(padding, reader._requiredTailPadding);
                work = reader._remainingWork;
            }

            return new(padding, null, WorkUsed: workBudget - work);
        }
        catch (InvalidDataException ex)
        {
            return new(0, ex.Message, reader._failureKind, workBudget - reader._remainingWork);
        }
    }

    private void Vector(int quantization, byte mask)
    {
        Charge(1);

        if (quantization > 1 || (mask & 0x88) != 0 || ((mask & 7) & (mask >> 4)) != 0)
            throw Unsupported("Spline vector encoding is not supported");

        int points = (mask & 0x70) != 0 ? Curve() : 0;
        double controlMagnitude = 1;
        Align(4);

        for (int component = 0; component < 3; ++component)
        {
            if ((mask & (1 << component)) != 0)
                controlMagnitude = Math.Max(controlMagnitude, Math.Abs((double)FiniteFloat()));

            else if ((mask & (16 << component)) != 0)
            {
                float minimum = FiniteFloat(), maximum = FiniteFloat();

                if (!float.IsFinite(maximum - minimum))
                    throw new InvalidDataException("Vector range subtraction overflows");

                controlMagnitude = Math.Max(controlMagnitude,
                    Math.Abs((double)minimum) + 1.000001 * Math.Abs((double)(maximum - minimum)));
            }
        }

        if (points != 0)
        {
            Align(2);
            Skip(checked(points * BitOperations.PopCount((uint)(mask >> 4)) * (quantization == 0 ? 1 : 2)));
            CheckArithmetic(controlMagnitude);
        }

        Align(4);
    }

    private void Rotation(int quantization, byte mask)
    {
        Charge(1);
        int size = quantization switch { 0 => 4, 1 => 5, 2 => 6, 3 => 3, 4 => 2, 5 => 16, _ => 0 };

        if (size == 0) throw Unsupported("Spline rotation encoding is not supported");

        int points = (mask & 0xf0) != 0 ? Curve() : (mask & 15) != 0 ? 1 : 0;

        if (points != 0)
        {
            double controlMagnitude = 16;
            Align(quantization is 0 or 5 ? 4 : quantization is 2 or 4 ? 2 : 1);

            if (quantization == 1)
                _requiredTailPadding = Math.Max(_requiredTailPadding,
                    checked((int)Math.Max(0, (long)_at + (points - 1L) * size + 8 - _nativeReadableBytes)));

            ReadOnlySpan<byte> controls = Take(checked(points * size));

            if (quantization == 4)
            {
                for (int i = 0; i < controls.Length; i += 2)
                    if (BinaryPrimitives.ReadUInt16LittleEndian(controls[i..]) == 0x7777)
                        throw new InvalidDataException("Packed quaternion normalizes a zero vector");
            }
            else if (quantization == 5)
            {
                for (int i = 0; i < controls.Length; i += 4)
                {
                    float value = BinaryPrimitives.ReadSingleLittleEndian(controls[i..]);

                    if (!float.IsFinite(value))
                        throw new InvalidDataException("Quaternion has a nonfinite component");

                    controlMagnitude = Math.Max(controlMagnitude, Math.Abs((double)value));
                }
            }

            if ((mask & 0xf0) != 0)
                CheckArithmetic(controlMagnitude);
        }

        Align(4);
    }

    private int Curve()
    {
        if (!float.IsFinite(_maximumLocalFrame * _frameDuration))
            throw new InvalidDataException("Spline frame range produces a nonfinite sampling time");

        ReadOnlySpan<byte> header = Take(3);
        int lastPoint = BinaryPrimitives.ReadUInt16LittleEndian(header);
        int degree = header[2];

        if (degree is < 1 or > 3 || lastPoint < degree)
            throw new InvalidDataException("Curve degree or control count cannot fit native interpolation buffers");

        Charge((lastPoint + 1) * (1 + degree * (degree + 1) / 2));
        ReadOnlySpan<byte> knots = Take(lastPoint + degree + 2);

        for (int i = 1; i < knots.Length; ++i)
            if (knots[i] < knots[i - 1]) throw new InvalidDataException("Curve knots are not ordered");

        if (knots[degree] > knots[0] + 1)
            throw new InvalidDataException("Curve knot search can repeat without advancing");

        if (knots[degree] == knots[degree + 1] || knots[lastPoint] == knots[lastPoint + 1])
            throw new InvalidDataException("Boundary curve span has a zero interpolation denominator");

        CheckScaledKnots(knots, degree, lastPoint, _frameDuration);
        _knots = knots;
        _degree = degree;
        _lastPoint = lastPoint;

        return lastPoint + 1;
    }

    private void CheckArithmetic(double controlMagnitude)
    {
        string? reason = SplineArithmeticBounds.Check(_knots, _degree, _lastPoint, _frameDuration, _maximumLocalFrame, controlMagnitude);

        if (reason != null)
            throw Unsupported(reason);
    }

    private static void CheckScaledKnots(ReadOnlySpan<byte> knots, int degree, int lastPoint, float frameDuration)
    {
        for (int span = degree; span <= lastPoint; ++span)
        {
            if (span != degree && span != lastPoint && knots[span] == knots[span + 1]) continue;

            for (int left = 0; left < degree; ++left)
            {
                for (int right = 1; right <= degree - left; ++right)
                {
                    float low = knots[span - left] * frameDuration;
                    float high = knots[span + right] * frameDuration;

                    if (!float.IsFinite(low) || !float.IsFinite(high))
                        throw new InvalidDataException("Scaled curve knot is nonfinite");

                    float width = high - low;
                    float reciprocal = Sse.Reciprocal(Vector128.CreateScalar(width)).ToScalar();
                    float refined = (2 - width * reciprocal) * reciprocal;

                    if (!float.IsFinite(refined))
                        throw new InvalidDataException("Scaled curve span has a nonfinite native reciprocal");
                }
            }
        }
    }

    private InvalidDataException Unsupported(string reason)
    {
        _failureKind = AnimationRejectionKind.Unsupported;

        return new(reason);
    }

    private void Charge(int count)
    {
        if (count > _remainingWork)
        {
            _failureKind = AnimationRejectionKind.LimitExceeded;
            throw new InvalidDataException("Spline exceeds the validation work budget");
        }

        _remainingWork -= count;
    }

    private void Align(int alignment) => Skip((-_at) & (alignment - 1));
    private float FiniteFloat()
    {
        float value = BinaryPrimitives.ReadSingleLittleEndian(Take(4));

        if (!float.IsFinite(value)) throw new InvalidDataException("Vector has a nonfinite component");

        return value;
    }
    private void Skip(int count) => Take(count);
    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _bytes.Length - _at)
            throw new InvalidDataException("Curve payload crosses its block boundary");

        ReadOnlySpan<byte> result = _bytes.Slice(_at, count);
        _at += count;

        return result;
    }

}

