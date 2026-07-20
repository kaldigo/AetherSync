using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private enum Bc7fSourceLayout
    {
        Rgba32 = 0,
        Bgra32 = 1,
        Bgrx32 = 2,
    }

    private static bool TryGetBc7fSourceLayout(DXGIFormat format, out Bc7fSourceLayout layout)
    {
        layout = format switch
        {
            DXGIFormat.R8G8B8A8UNorm => Bc7fSourceLayout.Rgba32,
            DXGIFormat.B8G8R8A8UNorm => Bc7fSourceLayout.Bgra32,
            DXGIFormat.B8G8R8X8UNorm => Bc7fSourceLayout.Bgrx32,
            _ => default,
        };

        return format is DXGIFormat.R8G8B8A8UNorm
            or DXGIFormat.B8G8R8A8UNorm
            or DXGIFormat.B8G8R8X8UNorm;
    }

    private static int ReduceMipDimension(int value, int mipLevel)
    {
        var reduced = Math.Max(1, value);
        for (var i = 0; i < mipLevel; i++)
        {
            reduced = Math.Max(1, reduced / 2);
        }

        return reduced;
    }

    private sealed class Bc7FCpuEncoderBackend : IBc7CpuEncoderBackend
    {
        private readonly ILogger _logger;
        private int _availabilityLogged;

        public Bc7FCpuEncoderBackend(ILogger logger)
            => _logger = logger;

        public string Name => "bc7f";

        public bool IsAvailable
        {
            get
            {
                var isAvailable = Bc7FNativeModule.TryGetBindings(out _, out var failureReason);
                if (!isAvailable && failureReason is { Length: > 0 }
                    && Interlocked.Exchange(ref _availabilityLogged, 1) == 0)
                {
                    _logger.LogDebug("bc7f CPU BC7 backend unavailable: {Reason}", failureReason);
                }

                return isAvailable;
            }
        }

        public ScratchImage? TryEncode(ScratchImage input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!Bc7FNativeModule.TryGetBindings(out var nativeBindings, out _))
            {
                return null;
            }

            if (!TryGetBc7fSourceLayout(input.Meta.Format, out var sourceLayout))
            {
                return null;
            }

            var meta = input.Meta;
            if (meta.Dimension != TexDimension.Tex2D
                || meta.IsCubeMap
                || meta.ArraySize != 1
                || meta.Depth > 1)
            {
                return null;
            }

            var outputMeta = meta;
            outputMeta.Format = DXGIFormat.BC7UNorm;

            var output = ScratchImage.Initialize(outputMeta);
            try
            {
                for (var mip = 0; mip < meta.MipLevels; mip++)
                {
                    token.ThrowIfCancellationRequested();

                    var sourceImage = input.GetImage(mip, 0, 0);
                    var destinationImage = output.GetImage(mip, 0, 0);
                    var width = ReduceMipDimension(meta.Width, mip);
                    var height = ReduceMipDimension(meta.Height, mip);

                    var result = nativeBindings.EncodeImage2D(
                        (uint)width,
                        (uint)height,
                        sourceImage.Pixels,
                        (uint)sourceImage.RowPitch,
                        (int)sourceLayout,
                        destinationImage.Pixels,
                        (uint)destinationImage.RowPitch,
                        (uint)destinationImage.SlicePitch);

                    if (result == 0)
                    {
                        output.Dispose();
                        return null;
                    }
                }

                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }
    }
}
