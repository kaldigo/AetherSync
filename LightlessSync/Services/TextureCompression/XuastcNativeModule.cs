using System.Runtime.InteropServices;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

internal static class XuastcNativeModule
{
    private const int MaxNativeMipLevels = 16;
    private const int MaxTexMipLevels = 13;
    private const uint DefaultBc7TranscodeFlags = 0;
    private static readonly Lock StateLock = new();
    private static XuastcNativeBindings? _bindings;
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

    public static bool TryGetBindings(out XuastcNativeBindings bindings, out string? failureReason)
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

    public static unsafe bool TryTranscodeKtx2ToBc7Scratch(byte[] ktx2, out ScratchImage? scratch, out string? failureReason)
    {
        scratch = null;
        failureReason = null;

        if (ktx2.Length == 0)
        {
            failureReason = "XUASTC KTX2 payload is empty.";
            return false;
        }

        if (!TryGetBindings(out var nativeBindings, out failureReason))
        {
            return false;
        }

        var levels = CreateLevelBuffer();
        var info = XuastcBc7Info.Create();
        nint outputData = 0;
        UIntPtr outputSize = UIntPtr.Zero;

        try
        {
            int result;
            fixed (byte* ktx2Data = ktx2)
            {
                result = nativeBindings.TranscodeKtx2ToBc7(
                    ktx2Data,
                    (UIntPtr)ktx2.Length,
                    DefaultBc7TranscodeFlags,
                    out outputData,
                    out outputSize,
                    ref info,
                    levels,
                    (uint)levels.Length);
            }

            if (result == 0)
            {
                failureReason = nativeBindings.GetLastErrorText();
                return false;
            }

            if (outputData == 0 || outputSize == UIntPtr.Zero)
            {
                failureReason = "XUASTC BC7 transcode returned an empty output.";
                return false;
            }

            return TryCreateBc7Scratch(outputData, outputSize, info, levels, out scratch, out failureReason);
        }
        finally
        {
            if (outputData != 0)
            {
                nativeBindings.FreeBuffer(outputData);
            }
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

        return Path.Combine(baseDirectory!, "xuastc_ldr.dll");
    }

    private static bool TryLoadBindings(
        string candidatePath,
        out XuastcNativeBindings? bindings,
        out string? failureReason)
    {
        if (!File.Exists(candidatePath))
        {
            bindings = null;
            failureReason = $"Unable to load xuastc_ldr.dll. Checked: {candidatePath}";
            return false;
        }

        nint libraryHandle;
        try
        {
            libraryHandle = NativeLibrary.Load(candidatePath);
        }
        catch (Exception ex)
        {
            bindings = null;
            failureReason = $"Unable to load xuastc_ldr.dll. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
        }

        try
        {
            var getVersion = Marshal.GetDelegateForFunctionPointer<LightlessXuastcGetVersionDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessXuastc_GetVersion"));
            var transcodeKtx2ToBc7 = Marshal.GetDelegateForFunctionPointer<LightlessXuastcTranscodeKtx2ToBc7Delegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessXuastc_TranscodeKtx2ToBc7"));
            var freeBuffer = Marshal.GetDelegateForFunctionPointer<LightlessXuastcFreeBufferDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessXuastc_FreeBuffer"));
            var getLastError = Marshal.GetDelegateForFunctionPointer<LightlessXuastcGetLastErrorDelegate>(
                NativeLibrary.GetExport(libraryHandle, "LightlessXuastc_GetLastError"));

            _ = getVersion();
            _libraryHandle = libraryHandle;
            bindings = new XuastcNativeBindings(transcodeKtx2ToBc7, freeBuffer, getLastError);
            failureReason = null;
            return true;
        }
        catch (Exception ex)
        {
            NativeLibrary.Free(libraryHandle);
            bindings = null;
            failureReason = $"Unable to bind xuastc_ldr.dll exports. Checked: {candidatePath}. Failure: {ex.Message}";
            return false;
        }
    }

    private static XuastcBc7Level[] CreateLevelBuffer()
    {
        var levels = new XuastcBc7Level[MaxNativeMipLevels];
        var structSize = (uint)Marshal.SizeOf<XuastcBc7Level>();
        for (var i = 0; i < levels.Length; i++)
        {
            levels[i].StructSize = structSize;
        }

        return levels;
    }

    private static unsafe bool TryCreateBc7Scratch(
        nint outputData,
        UIntPtr outputSize,
        XuastcBc7Info info,
        XuastcBc7Level[] levels,
        out ScratchImage? scratch,
        out string? failureReason)
    {
        scratch = null;
        failureReason = null;

        if (info.Width == 0 || info.Height == 0 || info.LevelCount == 0 || info.LevelCount > MaxTexMipLevels)
        {
            failureReason = "XUASTC BC7 transcode returned invalid texture dimensions.";
            return false;
        }

        if (info.Width > ushort.MaxValue || info.Height > ushort.MaxValue)
        {
            failureReason = "XUASTC BC7 transcode returned a texture larger than TEX supports.";
            return false;
        }

        var outputBytes = outputSize.ToUInt64();
        if (outputBytes > int.MaxValue)
        {
            failureReason = "XUASTC BC7 output is too large.";
            return false;
        }

        if (info.OutputBytes != outputBytes)
        {
            failureReason = "XUASTC BC7 output size metadata is invalid.";
            return false;
        }

        if (!ValidateNativeLevelLayout(info, levels, outputBytes, out failureReason))
        {
            return false;
        }

        var outputLength = checked((int)outputBytes);
        var meta = new TexMeta
        {
            Width = (int)info.Width,
            Height = (int)info.Height,
            Depth = 1,
            ArraySize = 1,
            MipLevels = (int)info.LevelCount,
            Format = DXGIFormat.BC7UNorm,
            Dimension = TexDimension.Tex2D,
            MiscFlags = 0,
            MiscFlags2 = 0,
        };

        scratch = ScratchImage.Initialize(meta);
        if (scratch.Pixels.Length != outputLength)
        {
            scratch.Dispose();
            scratch = null;
            failureReason = "XUASTC BC7 output layout does not match TEX layout.";
            return false;
        }

        fixed (byte* destination = scratch.Pixels)
        {
            Buffer.MemoryCopy((void*)outputData, destination, outputLength, outputLength);
        }

        return true;
    }

    private static bool ValidateNativeLevelLayout(
        XuastcBc7Info info,
        XuastcBc7Level[] levels,
        ulong outputBytes,
        out string? failureReason)
    {
        failureReason = null;
        if (info.LevelCount > (uint)levels.Length)
        {
            failureReason = "XUASTC BC7 transcode returned too many mip levels.";
            return false;
        }

        var levelCount = checked((int)info.LevelCount);
        var expectedOffset = 0UL;
        for (var i = 0; i < levelCount; i++)
        {
            var level = levels[i];
            var expectedWidth = info.Width >> i;
            var expectedHeight = info.Height >> i;
            if (expectedWidth == 0)
            {
                expectedWidth = 1;
            }

            if (expectedHeight == 0)
            {
                expectedHeight = 1;
            }

            if (level.Width != expectedWidth
                || level.Height != expectedHeight
                || level.RowPitch == 0
                || level.SlicePitch == 0
                || level.Offset != expectedOffset
                || expectedOffset + level.SlicePitch > outputBytes)
            {
                failureReason = "XUASTC BC7 transcode returned invalid mip layout.";
                return false;
            }

            expectedOffset += level.SlicePitch;
        }

        if (expectedOffset != outputBytes)
        {
            failureReason = "XUASTC BC7 mip layout does not cover the full output.";
            return false;
        }

        return true;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int LightlessXuastcGetVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int LightlessXuastcTranscodeKtx2ToBc7Delegate(
        byte* ktx2Data,
        UIntPtr ktx2Size,
        uint flags,
        out nint outputData,
        out UIntPtr outputSize,
        ref XuastcBc7Info info,
        [In, Out] XuastcBc7Level[] levels,
        uint maxLevels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void LightlessXuastcFreeBufferDelegate(nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint LightlessXuastcGetLastErrorDelegate();

    [StructLayout(LayoutKind.Sequential)]
    internal struct XuastcBc7Level
    {
        public uint StructSize;
        public uint Width;
        public uint Height;
        public uint RowPitch;
        public uint SlicePitch;
        public uint Offset;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct XuastcBc7Info
    {
        public uint StructSize;
        public uint Width;
        public uint Height;
        public uint LevelCount;
        public ulong OutputBytes;
        public uint HasAlpha;
        public uint IsSrgb;
        public uint BasisFormat;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;

        public static XuastcBc7Info Create()
            => new()
            {
                StructSize = (uint)Marshal.SizeOf<XuastcBc7Info>(),
            };
    }

    internal sealed class XuastcNativeBindings
    {
        internal XuastcNativeBindings(
            LightlessXuastcTranscodeKtx2ToBc7Delegate transcodeKtx2ToBc7,
            LightlessXuastcFreeBufferDelegate freeBuffer,
            LightlessXuastcGetLastErrorDelegate getLastError)
        {
            TranscodeKtx2ToBc7 = transcodeKtx2ToBc7;
            FreeBuffer = freeBuffer;
            GetLastError = getLastError;
        }

        internal LightlessXuastcTranscodeKtx2ToBc7Delegate TranscodeKtx2ToBc7 { get; }
        internal LightlessXuastcFreeBufferDelegate FreeBuffer { get; }
        internal LightlessXuastcGetLastErrorDelegate GetLastError { get; }

        internal string GetLastErrorText()
        {
            var pointer = GetLastError();
            return pointer == 0
                ? "XUASTC native transcode failed."
                : Marshal.PtrToStringUTF8(pointer) ?? "XUASTC native transcode failed.";
        }
    }
}
