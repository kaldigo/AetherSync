using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

internal static class Bc7fNativeModule
{
    private static readonly Lock StateLock = new();
    private static Bc7fNativeBindings? _bindings;
    private static string? _failureReason;
    private static string? _candidatePath;
    private static nint _libraryHandle;
    private static bool _initialized;

    public static void Initialize(string? pluginBaseDirectory)
    {
        lock (StateLock)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            _candidatePath = ResolveCandidatePath(pluginBaseDirectory);
            TryLoadBindings(_candidatePath, out _bindings, out _failureReason);
        }
    }

    public static bool TryGetBindings(out Bc7fNativeBindings bindings, out string? failureReason)
    {
        lock (StateLock)
        {
            if (!_initialized)
            {
                _initialized = true;
                _candidatePath = ResolveCandidatePath(null);
                TryLoadBindings(_candidatePath, out _bindings, out _failureReason);
            }

            if (_bindings is null)
            {
                bindings = null!;
                failureReason = _failureReason;
                return false;
            }

            bindings = _bindings;
            failureReason = null;
            return true;
        }
    }

    public static void Unload()
    {
        lock (StateLock)
        {
            _bindings = null;
            _failureReason = null;
            _candidatePath = null;
            _initialized = false;

            if (_libraryHandle == 0)
            {
                return;
            }

            NativeLibrary.Free(_libraryHandle);
            _libraryHandle = 0;
        }
    }

    private static string ResolveCandidatePath(string? pluginBaseDirectory)
    {
        var baseDirectory = !string.IsNullOrWhiteSpace(pluginBaseDirectory)
            ? pluginBaseDirectory
            : Path.GetDirectoryName(typeof(TextureCompressionService).Assembly.Location);

        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            baseDirectory = AppContext.BaseDirectory;
        }

        return Path.Combine(baseDirectory!, "bc7f.dll");
    }

    private static bool TryLoadBindings(
        string candidatePath,
        out Bc7fNativeBindings? bindings,
        out string? failureReason)
    {
        if (!File.Exists(candidatePath))
        {
            bindings = null;
            failureReason = $"Unable to load bc7f.dll. Checked: {candidatePath}";
            return false;
        }

        nint libraryHandle;
        try
        {
            libraryHandle = NativeLibrary.Load(candidatePath);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            bindings = null;
            failureReason = $"Unable to load bc7f.dll. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
        }

        try
        {
            var getVersion = Marshal.GetDelegateForFunctionPointer<LightlessBc7fGetVersionDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_GetVersion"));
            var encodeImage2D = Marshal.GetDelegateForFunctionPointer<LightlessBc7fEncodeImage2DDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessBc7f_EncodeImage2D"));

            _ = getVersion();
            _libraryHandle = libraryHandle;
            bindings = new Bc7fNativeBindings(encodeImage2D);
            failureReason = null;
            return true;
        }
        catch
        {
            NativeLibrary.Free(libraryHandle);
            throw;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessBc7fGetVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessBc7fEncodeImage2DDelegate(
        uint width,
        uint height,
        nint sourcePixels,
        uint sourceRowPitch,
        int sourceLayout,
        nint destinationPixels,
        uint destinationRowPitch,
        uint destinationSlicePitch);

    internal sealed class Bc7fNativeBindings
    {
        internal Bc7fNativeBindings(
            LightlessBc7fEncodeImage2DDelegate encodeImage2D)
        {
            EncodeImage2D = encodeImage2D;
        }

        internal LightlessBc7fEncodeImage2DDelegate EncodeImage2D { get; }
    }
}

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

    private sealed class Bc7fCpuEncoderBackend : IBc7CpuEncoderBackend
    {
        private readonly ILogger _logger;
        private int _availabilityLogged;

        public Bc7fCpuEncoderBackend(ILogger logger)
            => _logger = logger;

        public string Name => "bc7f";

        public bool IsAvailable
        {
            get
            {
                var isAvailable = Bc7fNativeModule.TryGetBindings(out _, out var failureReason);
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

            if (!Bc7fNativeModule.TryGetBindings(out var nativeBindings, out _))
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
