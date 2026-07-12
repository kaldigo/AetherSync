using System.Buffers.Binary;
using System.Globalization;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using OtterTex;
using LightlessSync.FileCache;
using LightlessSync.Utils;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private static readonly IReadOnlyDictionary<int, TextureCompressionTarget> BlockCompressedFormatMap =
        new Dictionary<int, TextureCompressionTarget>
        {
            // TexFile.TextureFormat values
            [unchecked((int)TexFile.TextureFormat.BC1)] = TextureCompressionTarget.BC1,
            [unchecked((int)TexFile.TextureFormat.BC2)] = TextureCompressionTarget.BC3,
            [unchecked((int)TexFile.TextureFormat.BC3)] = TextureCompressionTarget.BC3,
            [unchecked((int)TexFile.TextureFormat.BC5)] = TextureCompressionTarget.BC5,
            [unchecked((int)TexFile.TextureFormat.BC7)] = TextureCompressionTarget.BC7,
            [0x6120] = TextureCompressionTarget.BC4, // BC4 format
            [0x6330] = TextureCompressionTarget.BC7, // BC6H treated as BC7 for detection

            // DXGI_FORMAT values (used when downscaling from DXGI metadata)
            [70] = TextureCompressionTarget.BC1, // DXGI_FORMAT_BC1_TYPELESS
            [71] = TextureCompressionTarget.BC1, // DXGI_FORMAT_BC1_UNORM
            [72] = TextureCompressionTarget.BC1, // DXGI_FORMAT_BC1_UNORM_SRGB

            [73] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC2_TYPELESS
            [74] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC2_UNORM
            [75] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC2_UNORM_SRGB
            [76] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC3_TYPELESS
            [77] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC3_UNORM
            [78] = TextureCompressionTarget.BC3, // DXGI_FORMAT_BC3_UNORM_SRGB

            [79] = TextureCompressionTarget.BC4, // DXGI_FORMAT_BC4_TYPELESS
            [80] = TextureCompressionTarget.BC4, // DXGI_FORMAT_BC4_UNORM
            [81] = TextureCompressionTarget.BC4, // DXGI_FORMAT_BC4_SNORM

            [82] = TextureCompressionTarget.BC5, // DXGI_FORMAT_BC5_TYPELESS
            [83] = TextureCompressionTarget.BC5, // DXGI_FORMAT_BC5_UNORM
            [84] = TextureCompressionTarget.BC5, // DXGI_FORMAT_BC5_SNORM

            [94] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC6H_TYPELESS (treated as BC7 for block detection)
            [95] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC6H_UF16
            [96] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC6H_SF16
            [97] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC7_TYPELESS
            [98] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC7_UNORM
            [99] = TextureCompressionTarget.BC7, // DXGI_FORMAT_BC7_UNORM_SRGB
        };

    private static DXGIFormat ResolveDownscaleSaveTargetFormat(DXGIFormat sourceFormat)
    {
        if (sourceFormat.IsCompressed())
        {
            return sourceFormat;
        }

        return sourceFormat switch
        {
            DXGIFormat.B4G4R4A4UNorm => DXGIFormat.B4G4R4A4UNorm,
            DXGIFormat.B5G5R5A1UNorm => DXGIFormat.B5G5R5A1UNorm,
            DXGIFormat.B8G8R8X8UNorm => DXGIFormat.B8G8R8X8UNorm,
            DXGIFormat.R8UNorm => DXGIFormat.R8UNorm,
            DXGIFormat.A8UNorm => DXGIFormat.A8UNorm,
            _ => DXGIFormat.B8G8R8A8UNorm,
        };
    }

    private static DXGIFormat ResolveGpuDownscaleOutputFormat(DXGIFormat saveTargetFormat, bool hasInlineCompressionTarget)
    {
        if (hasInlineCompressionTarget)
        {
            return DXGIFormat.R8G8B8A8UNorm;
        }

        return saveTargetFormat switch
        {
            DXGIFormat.B8G8R8A8UNorm => DXGIFormat.B8G8R8A8UNorm,
            DXGIFormat.B8G8R8X8UNorm => DXGIFormat.B8G8R8X8UNorm,
            DXGIFormat.B4G4R4A4UNorm => DXGIFormat.B4G4R4A4UNorm,
            DXGIFormat.B5G5R5A1UNorm => DXGIFormat.B5G5R5A1UNorm,
            DXGIFormat.R8UNorm => DXGIFormat.R8UNorm,
            DXGIFormat.A8UNorm => DXGIFormat.A8UNorm,
            _ => DXGIFormat.B8G8R8A8UNorm,
        };
    }

    private int ResolveTargetMaxDimension()
    {
        var configured = _playerPerformanceConfigService.Current.TextureDownscaleMaxDimension;
        if (configured <= 0)
        {
            return DefaultTargetMaxDimension;
        }

        return Math.Clamp(configured, BlockMultiple, MaxSupportedTargetDimension);
    }

    private readonly struct TexHeaderInfo
    {
        public TexHeaderInfo(ushort width, ushort height, ushort depth, ushort mipLevels, TexFile.TextureFormat format)
        {
            Width = width;
            Height = height;
            Depth = depth;
            MipLevels = mipLevels;
            Format = format;
        }

        public ushort Width { get; }
        public ushort Height { get; }
        public ushort Depth { get; }
        public ushort MipLevels { get; }
        public TexFile.TextureFormat Format { get; }
    }

    private static bool TryReadTexHeader(string path, out TexHeaderInfo header)
    {
        header = default;

        try
        {
            Span<byte> buffer = stackalloc byte[16];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = stream.Read(buffer);
            if (read < buffer.Length)
            {
                return false;
            }

            var formatValue = BinaryPrimitives.ReadInt32LittleEndian(buffer[4..8]);
            var format = (TexFile.TextureFormat)formatValue;
            var width = BinaryPrimitives.ReadUInt16LittleEndian(buffer[8..10]);
            var height = BinaryPrimitives.ReadUInt16LittleEndian(buffer[10..12]);
            var depth = BinaryPrimitives.ReadUInt16LittleEndian(buffer[12..14]);
            var mipLevels = BinaryPrimitives.ReadUInt16LittleEndian(buffer[14..16]);
            header = new TexHeaderInfo(width, height, depth, mipLevels, format);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBlockCompressedFormat(TexFile.TextureFormat format)
        => TryGetCompressionTarget(format, out _);

    private static bool TryGetCompressionTarget(TexFile.TextureFormat format, out TextureCompressionTarget target)
    {
        if (BlockCompressedFormatMap.TryGetValue(unchecked((int)format), out var mapped))
        {
            target = mapped;
            return true;
        }

        target = default;
        return false;
    }

    private void RegisterDownscaledTexture(string hash, string sourcePath, string destination, bool preserveOriginal)
    {
        _downscaledPaths.Track(hash, destination);
        _fileCacheManager.ReportCachePathAddedOrUpdated(destination);
        _outputVersions.AddOrUpdate(hash, 1, static (_, version) => version + 1);
        _logger.LogDebug("Downscaled texture {Hash} -> {Path}", hash, destination);

        if (preserveOriginal)
        {
            return;
        }

        var performanceConfig = _playerPerformanceConfigService.Current;
        if (performanceConfig.KeepOriginalTextureFiles)
        {
            return;
        }

        if (string.Equals(sourcePath, destination, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!TryReplaceCacheEntryWithDownscaled(hash, sourcePath, destination))
        {
            return;
        }

        TryDelete(sourcePath);
    }

    private bool TryReplaceCacheEntryWithDownscaled(string hash, string sourcePath, string destination)
    {
        try
        {
            var cacheEntry = _fileCacheManager.GetFileCacheByHash(hash);
            if (cacheEntry is null || !cacheEntry.IsCacheEntry)
            {
                return File.Exists(sourcePath) ? false : true;
            }

            var cacheFolder = _configService.Current.CacheFolder;
            if (string.IsNullOrEmpty(cacheFolder))
            {
                return false;
            }

            if (!destination.StartsWith(cacheFolder, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var info = new FileInfo(destination);
            if (!info.Exists)
            {
                return false;
            }

            var originalSize = cacheEntry.Size.GetValueOrDefault();
            if (originalSize <= 0 && !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                originalSize = new FileInfo(sourcePath).Length;
            }

            if (originalSize <= 0)
            {
                originalSize = info.Length;
            }

            var relative = Path.GetRelativePath(cacheFolder, destination)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var sanitizedRelative = relative.TrimStart(Path.DirectorySeparatorChar);
            var prefixed = Path.Combine(FileCacheManager.CachePrefix, sanitizedRelative);

            var replacement = new FileCacheEntity(
                hash,
                prefixed,
                info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                originalSize,
                cacheEntry.CompressedSize,
                contentHash: Crypto.ComputeFileHash(destination, Crypto.DetectAlgo(hash)));
            replacement.SetResolvedFilePath(destination);

            if (!string.Equals(cacheEntry.PrefixedFilePath, prefixed, StringComparison.OrdinalIgnoreCase))
            {
                _fileCacheManager.RemoveHashedFile(cacheEntry.Hash, cacheEntry.PrefixedFilePath, removeDerivedFiles: false);
            }

            _fileCacheManager.RefreshFileMetadata(replacement, computeProperties: false);
            _fileCacheManager.UpdateSizeInfo(hash, original: originalSize);
            _fileCacheManager.RequestCsvCheckpoint();

            _logger.LogTrace("Replaced cache entry for texture {Hash} to downscaled path {Path}", hash, destination);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to replace cache entry for texture {Hash}", hash);
            _fileCacheManager.ReportCacheInventoryDirty();
            return false;
        }
    }

    private string? GetExistingDownscaledPath(string hash)
    {
        var candidate = Path.Combine(GetDownscaledDirectory(), $"{hash}.tex");
        return File.Exists(candidate) ? candidate : null;
    }

    private string GetDownscaledDirectory()
    {
        var directory = Path.Combine(_configService.Current.CacheFolder, "downscaled");
        if (!Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to create downscaled directory {Directory}", directory);
            }
        }

        return directory;
    }

    private void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (!_fileCacheManager.CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete texture file outside managed cache roots: {Path}", path);
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                _fileCacheManager.ReportCachePathRemoved(path);
            }
        }
        catch
        {
            _fileCacheManager.ReportCacheInventoryDirty();
        }
    }
}
