using System.Runtime.InteropServices;

namespace LightlessSync.Services.TextureCompression;

internal static class Bc7FNativeModule
{
    private static readonly Lock _stateLock = new();
    private static Bc7FNativeBindings? _bindings;
    private static string? _failureReason;
    private static string? _candidatePath;
    private static nint _libraryHandle;
    private static bool _initialized;

    public static void Initialize(string? pluginBaseDirectory)
    {
        lock (_stateLock)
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

    public static bool TryGetBindings(out Bc7FNativeBindings bindings, out string? failureReason)
    {
        lock (_stateLock)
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
        lock (_stateLock)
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
        out Bc7FNativeBindings? bindings,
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
            bindings = new Bc7FNativeBindings(encodeImage2D);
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

    internal sealed class Bc7FNativeBindings
    {
        internal Bc7FNativeBindings(
            LightlessBc7fEncodeImage2DDelegate encodeImage2D)
        {
            EncodeImage2D = encodeImage2D;
        }

        internal LightlessBc7fEncodeImage2DDelegate EncodeImage2D { get; }
    }
}
