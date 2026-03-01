using OtterTex;
using LightlessSync.Services.GpuProcessing;
using SharpDX.Direct3D11;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private sealed class TextureGpuExecutionContext : IDisposable
    {
        private readonly object _shaderSync = new();
        private bool _disposed;
        private ComputeShader? _indexDownscaleShader;
        private ComputeShader? _bgraConvertShader;

        public TextureGpuExecutionContext(Device device, DeviceContext context, GpuResourcePoolService resourcePool)
        {
            Device = device;
            Context = context;
            ResourcePool = resourcePool;
        }

        public Device Device { get; }
        public DeviceContext Context { get; }
        public GpuResourcePoolService ResourcePool { get; }

        public ComputeShader GetIndexDownscaleShader()
            => GetOrCreateShader(ref _indexDownscaleShader, GpuIndexDownscaleShaderBytecode.Value);

        public ComputeShader GetBgraConvertShader()
            => GetOrCreateShader(ref _bgraConvertShader, GpuBgraConvertShaderBytecode.Value);

        public void Dispose()
        {
            lock (_shaderSync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _bgraConvertShader?.Dispose();
                _bgraConvertShader = null;
                _indexDownscaleShader?.Dispose();
                _indexDownscaleShader = null;
            }
        }

        private ComputeShader GetOrCreateShader(ref ComputeShader? shader, byte[] bytecode)
        {
            lock (_shaderSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (shader is null)
                {
                    shader = new ComputeShader(Device, bytecode);
                }

                return shader;
            }
        }
    }

    private readonly struct TextureGpuSwizzleOptions(uint mode, bool forceAlpha, byte alphaValue)
    {
        public uint Mode { get; } = mode;
        public bool ForceAlpha { get; } = forceAlpha;
        public byte AlphaValue { get; } = alphaValue;
    }

    private readonly struct TextureGpuOutputMode(
        DXGIFormat outputFormat,
        bool requiresPostProcess,
        TextureGpuSwizzleOptions swizzle,
        bool usesPacked16Output,
        bool usesPacked8Output)
    {
        public DXGIFormat OutputFormat { get; } = outputFormat;
        public bool RequiresPostProcess { get; } = requiresPostProcess;
        public TextureGpuSwizzleOptions Swizzle { get; } = swizzle;
        public bool UsesPacked16Output { get; } = usesPacked16Output;
        public bool UsesPacked8Output { get; } = usesPacked8Output;
    }

    private readonly struct TextureGpuDownscalePipelineState(
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        TextureGpuOutputMode outputMode)
    {
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;
        public int TargetWidth { get; } = targetWidth;
        public int TargetHeight { get; } = targetHeight;
        public TextureGpuOutputMode OutputMode { get; } = outputMode;
    }
}
