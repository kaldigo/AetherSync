using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.TextureCompression;
using System.Globalization;

namespace LightlessSync.Utils
{
    /// <summary> owns converted and optimized XUBC7 cache filename formats </summary>
    internal static class Xubc7TextureCacheKey
    {
        private const string TextureExtension = ".tex";
        private const string ConvertedVariantSuffix = ".mip-v";
        private const string ConvertedCurrentSuffix = ConvertedVariantSuffix + "2-";
        private const string OptimizedVariantSuffix = ".xubc7-opt-v";
        private const string OptimizedCurrentSuffix = OptimizedVariantSuffix + "2-";

        internal static string GetConvertedKey(string hash, Xubc7TextureOutputPolicy policy)
        {
            string normalizedHash = FileCacheKey.NormalizeHash(hash);
            return policy.IsFull ? normalizedHash
                : normalizedHash + ConvertedCurrentSuffix + policy.MaxDimension.ToString(CultureInfo.InvariantCulture);
        }

        internal static string GetConvertedVariantPrefix(string hash)
            => FileCacheKey.NormalizeHash(hash) + ConvertedVariantSuffix;

        internal static string GetOptimizedKey(string hash, Xubc7TextureOutputPolicy sourcePolicy,
            TextureMapKind kind, int targetDimension)
        {
            string source = sourcePolicy.IsFull ? "full" : sourcePolicy.MaxDimension.ToString(CultureInfo.InvariantCulture);
            return GetOptimizedPrefix(hash)
                + $"{source}-{kind.ToString().ToLowerInvariant()}-{targetDimension.ToString(CultureInfo.InvariantCulture)}";
        }

        internal static string GetOptimizedPrefix(string hash)
            => FileCacheKey.NormalizeHash(hash) + OptimizedCurrentSuffix;

        internal static string GetOptimizedVariantPrefix(string hash)
            => FileCacheKey.NormalizeHash(hash) + OptimizedVariantSuffix;

        internal static bool TryParseConvertedFileName(string hash, string name, out Xubc7TextureOutputPolicy policy)
        {
            policy = Xubc7TextureOutputPolicy.Full;
            string normalizedHash = FileCacheKey.NormalizeHash(hash);
            ReadOnlySpan<char> fileName = name.AsSpan();
            if (fileName.Length == normalizedHash.Length + TextureExtension.Length
                && fileName.StartsWith(normalizedHash, StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(TextureExtension, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!TryGetVariantValue(normalizedHash, name, ConvertedCurrentSuffix, out ReadOnlySpan<char> value)
                || !TryParseDimension(value, out int maxDimension))
                return false;

            policy = Xubc7TextureOutputPolicy.Partial(maxDimension);
            return string.Equals(name, GetConvertedKey(normalizedHash, policy) + TextureExtension, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsOptimizedFileName(string hash, string name)
        {
            string normalizedHash = FileCacheKey.NormalizeHash(hash);
            if (!TryGetVariantValue(normalizedHash, name, OptimizedCurrentSuffix, out ReadOnlySpan<char> value))
                return false;

            Span<Range> parts = stackalloc Range[3];
            if (value.Split(parts, '-') != 3
                || !Enum.TryParse(value[parts[1]], ignoreCase: true, out TextureMapKind kind) || !Enum.IsDefined(kind)
                || !TryParseDimension(value[parts[2]], out int targetDimension, allowZero: true))
                return false;

            Xubc7TextureOutputPolicy sourcePolicy = Xubc7TextureOutputPolicy.Full;
            if (!value[parts[0]].Equals("full", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseDimension(value[parts[0]], out int sourceDimension))
                    return false;
                sourcePolicy = Xubc7TextureOutputPolicy.Partial(sourceDimension);
            }

            return string.Equals(name, GetOptimizedKey(normalizedHash, sourcePolicy, kind, targetDimension) + TextureExtension,
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetVariantValue(string normalizedHash, string name, string suffix, out ReadOnlySpan<char> value)
        {
            ReadOnlySpan<char> fileName = name.AsSpan();
            if (fileName.StartsWith(normalizedHash, StringComparison.OrdinalIgnoreCase))
            {
                fileName = fileName[normalizedHash.Length..];
                if (fileName.Length >= suffix.Length + TextureExtension.Length
                    && fileName.StartsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith(TextureExtension, StringComparison.OrdinalIgnoreCase))
                {
                    value = fileName[suffix.Length..^TextureExtension.Length];
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static bool TryParseDimension(ReadOnlySpan<char> value, out int dimension, bool allowZero = false)
            => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out dimension)
                && ((allowZero && dimension == 0) || dimension == TextureOptimizationDefaults.ResolveMaxDimension(dimension));
    }
}
