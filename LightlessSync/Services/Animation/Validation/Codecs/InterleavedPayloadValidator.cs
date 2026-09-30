using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace LightlessSync.Services.Animation;

internal static class InterleavedPayloadValidator
{
    private struct RotationBounds
    {
        public double MinimumSquaredLength;
        public double MaximumComponent;
    }

    internal static AnimationRejection? Validate(ReadOnlySpan<byte> transforms, int tracks, ReadOnlySpan<byte> floats, int floatTracks)
    {
        if (tracks < 0 || floatTracks < 0 || (tracks == 0 && floatTracks == 0))
            return new(AnimationRejectionKind.Malformed, "Interleaved track counts cannot support native frame division");

        if (transforms.Length % 48 != 0 || floats.Length % 4 != 0)
            return new(AnimationRejectionKind.Malformed, "Interleaved element is truncated");

        int frames = tracks != 0 ? transforms.Length / 48 / tracks : floats.Length / 4 / floatTracks;

        if (frames < 2 || (long)frames * floatTracks > floats.Length / 4)
            return new(AnimationRejectionKind.Malformed, "Interleaved arrays cannot supply adjacent frames for native sampling");

        transforms = transforms[..(frames * tracks * 48)];
        floats = floats[..(frames * floatTracks * 4)];
        double minimumSquaredLength = double.PositiveInfinity, maximumComponent = 0;

        for (int at = 0; at < transforms.Length; at += 48)
        {
            Vector128<float> translation = MemoryMarshal.Read<Vector128<float>>(transforms[at..]);
            Vector128<float> rotation = MemoryMarshal.Read<Vector128<float>>(transforms[(at + 16)..]);
            Vector128<float> scale = MemoryMarshal.Read<Vector128<float>>(transforms[(at + 32)..]);
            bool valid = (FiniteMask(translation) & 7) == 7 && FiniteMask(rotation) == 15 && (FiniteMask(scale) & 7) == 7;

            if (valid && at + tracks * 48 < transforms.Length)
            {
                int next = at + tracks * 48;
                valid = FiniteLinearBlend(translation, MemoryMarshal.Read<Vector128<float>>(transforms[next..]))
                    && FiniteLinearBlend(scale, MemoryMarshal.Read<Vector128<float>>(transforms[(next + 32)..]));
            }

            if (!valid)
                return TransformFailure(transforms, at, tracks);

            double x = rotation.GetElement(0), y = rotation.GetElement(1), z = rotation.GetElement(2), w = rotation.GetElement(3);
            double squaredLength = x * x + y * y + z * z + w * w;
            maximumComponent = Math.Max(maximumComponent, Math.Max(Math.Max(Math.Abs(x), Math.Abs(y)), Math.Max(Math.Abs(z), Math.Abs(w))));
            minimumSquaredLength = Math.Min(minimumSquaredLength, squaredLength);
        }

        for (int at = 0; at < floats.Length; at += 4)
        {
            float current = Read(floats, at);

            if (!float.IsFinite(current))
                return new(AnimationRejectionKind.Malformed, "Interleaved float is nonfinite");

            if (at + floatTracks * 4 < floats.Length && !FiniteLinearBlend(current, Read(floats, at + floatTracks * 4)))
                return new(AnimationRejectionKind.Malformed, "Interleaved float interpolation overflows");
        }

        string? reason = tracks == 0 ? null : QuaternionBlendBounds.Check(minimumSquaredLength, maximumComponent);

        if (reason != null && tracks > 1 && TrackRotationsAreBounded(transforms, tracks))
            return null;

        return reason == null ? null : new(AnimationRejectionKind.Unsupported, reason);
    }

    private static bool TrackRotationsAreBounded(ReadOnlySpan<byte> transforms, int tracks)
    {
        RotationBounds[]? rented = tracks > 128 ? ArrayPool<RotationBounds>.Shared.Rent(tracks) : null;
        Span<RotationBounds> bounds = rented == null ? stackalloc RotationBounds[tracks] : rented.AsSpan(0, tracks);

        try
        {
            for (int track = 0; track < tracks; ++track)
                bounds[track] = new() { MinimumSquaredLength = double.PositiveInfinity };

            int currentTrack = 0;

            for (int at = 0; at < transforms.Length; at += 48)
            {
                double x = Read(transforms, at + 16), y = Read(transforms, at + 20);
                double z = Read(transforms, at + 24), w = Read(transforms, at + 28);
                ref RotationBounds range = ref bounds[currentTrack];
                range.MinimumSquaredLength = Math.Min(range.MinimumSquaredLength, x * x + y * y + z * z + w * w);
                range.MaximumComponent = Math.Max(range.MaximumComponent,
                    Math.Max(Math.Max(Math.Abs(x), Math.Abs(y)), Math.Max(Math.Abs(z), Math.Abs(w))));

                if (++currentTrack == tracks) currentTrack = 0;
            }

            RotationBounds proven = default;
            bool hasProof = false;

            foreach (RotationBounds range in bounds)
            {
                if (hasProof && range.MinimumSquaredLength >= proven.MinimumSquaredLength
                    && range.MaximumComponent <= proven.MaximumComponent)
                    continue;

                if (QuaternionBlendBounds.Check(range.MinimumSquaredLength, range.MaximumComponent) != null)
                    return false;

                proven = range;
                hasProof = true;
            }
            return true;
        }
        finally
        {
            if (rented != null) ArrayPool<RotationBounds>.Shared.Return(rented);
        }
    }

    private static float Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);

    private static uint FiniteMask(Vector128<float> value)
        => Vector128.LessThanOrEqual(Vector128.Abs(value), Vector128.Create(float.MaxValue)).ExtractMostSignificantBits();

    private static bool FiniteLinearBlend(Vector128<float> first, Vector128<float> second)
        => ((~FiniteMask(second) | FiniteMask(first + (second - first))) & 7) == 7;

    private static AnimationRejection TransformFailure(ReadOnlySpan<byte> transforms, int at, int tracks)
    {
        for (int component = 0; component < 12; ++component)
        {
            if (component is 3 or 11) continue;

            float current = Read(transforms, at + component * 4);

            if (!float.IsFinite(current))
                return new(AnimationRejectionKind.Malformed, $"Interleaved transform {at / 48} component {component} is nonfinite");

            if (component is not (>= 4 and <= 7) && at + tracks * 48 < transforms.Length
                && !FiniteLinearBlend(current, Read(transforms, at + tracks * 48 + component * 4)))
                return new(AnimationRejectionKind.Malformed, "Interleaved transform interpolation overflows");
        }
        throw new InvalidOperationException("Interleaved vector check disagreed with component validation");
    }

    private static bool FiniteLinearBlend(float first, float second)
        => !float.IsFinite(second) || float.IsFinite(first + (second - first));
}
