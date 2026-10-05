using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Utils;

namespace LightlessSync.Services.TextureCompression
{
    public readonly record struct Xubc7TextureOutputPolicy
    {
        private Xubc7TextureOutputPolicy(int maxDimension)
            => MaxDimension = maxDimension;

        public int MaxDimension { get; }
        public bool IsFull => MaxDimension == 0;
        public static Xubc7TextureOutputPolicy Full => default;

        internal static Xubc7TextureOutputPolicy Partial(int maxDimension)
            => new(TextureOptimizationDefaults.ResolveMaxDimension(maxDimension));

        internal string GetCacheKey(string hash)
            => Xubc7TextureCacheKey.GetConvertedKey(hash, this);

        internal static string GetVariantPrefix(string hash)
            => Xubc7TextureCacheKey.GetConvertedVariantPrefix(hash);
    }

    internal readonly record struct Xubc7TextureOutputSettings(bool AllowPartial, int MaxDimension)
    {
        internal static Xubc7TextureOutputSettings Capture(PlayerPerformanceConfig config, bool allowDownscale)
            => new(
                allowDownscale && config.EnableTextureDownscale
                    && !config.OnlyDownscaleUncompressedTextures && !config.KeepOriginalTextureFiles,
                TextureOptimizationDefaults.ResolveMaxDimension(config.TextureDownscaleMaxDimension));

        internal Xubc7TextureOutputPolicy Resolve(IEnumerable<string> gamePaths, Func<string, TextureMapKind> determineMapKind)
        {
            if (!AllowPartial)
                return Xubc7TextureOutputPolicy.Full;

            bool hasPath = false;
            foreach (string gamePath in gamePaths)
            {
                hasPath = true;
                if (!AssetPathClassifier.IsTexturePath(gamePath)
                    || determineMapKind(gamePath) is TextureMapKind.Unknown or TextureMapKind.Index)
                    return Xubc7TextureOutputPolicy.Full;
            }

            return hasPath ? Xubc7TextureOutputPolicy.Partial(MaxDimension) : Xubc7TextureOutputPolicy.Full;
        }

        internal Dictionary<string, Xubc7TextureOutputPolicy> ResolveByHash(
            IEnumerable<FileReplacementData> replacements,
            Func<string, TextureMapKind> determineMapKind,
            IReadOnlySet<string>? originalTextureHashes = null)
        {
            Dictionary<string, Xubc7TextureOutputPolicy> policies = new(StringComparer.OrdinalIgnoreCase);
            foreach (FileReplacementData replacement in replacements)
            {
                if (replacement is null || string.IsNullOrWhiteSpace(replacement.Hash))
                    continue;

                if (policies.TryGetValue(replacement.Hash, out Xubc7TextureOutputPolicy existing) && existing.IsFull)
                    continue;

                policies[replacement.Hash] = originalTextureHashes?.Contains(replacement.Hash) == true
                    ? Xubc7TextureOutputPolicy.Full
                    : Resolve(replacement.GamePaths ?? [], determineMapKind);
            }

            return policies;
        }
    }
}
