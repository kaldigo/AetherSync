#if LIGHTLESS_TRACY
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Diagnostics.Profiling;

[StructLayout(LayoutKind.Sequential)]
internal readonly struct TracyZoneContext
{
    internal readonly uint Id;
    internal readonly int Active;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct TracySourceLocation
{
    internal readonly nint Name;
    internal readonly nint Function;
    internal readonly nint File;
    internal readonly uint Line;
    internal readonly uint Color;

    internal TracySourceLocation(nint name, nint function, nint file, uint line, uint color)
    {
        Name     = name;
        Function = function;
        File     = file;
        Line     = line;
        Color    = color;
    }
}

internal static unsafe partial class TracyNative
{
    private const string LibraryName = "Tracy";
    private static readonly Lock NativeLock = new();

    private static nint _libraryHandle;
    private static bool _resolverRegistered;

    internal static void Initialize(string pluginDirectory)
    {
        lock (NativeLock)
        {
            if (_libraryHandle != nint.Zero)
            {
                return;
            }

            string libraryPath = Path.Combine(pluginDirectory, $"{LibraryName}.dll");
            if (!File.Exists(libraryPath))
            {
                throw new DllNotFoundException($"Tracy profiler library was not found at '{libraryPath}'");
            }

            _libraryHandle = NativeLibrary.Load(libraryPath);
            if (_resolverRegistered)
            {
                return;
            }

            try
            {
                NativeLibrary.SetDllImportResolver(
                    typeof(TracyNative).Assembly,
                    static (libraryName, _, _) => string.Equals(libraryName, LibraryName, StringComparison.Ordinal)
                        ? _libraryHandle
                        : nint.Zero);
                _resolverRegistered = true;
            }
            catch
            {
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
                throw;
            }
        }
    }

    internal static void Unload()
    {
        lock (NativeLock)
        {
            if (_libraryHandle == nint.Zero)
            {
                return;
            }

            NativeLibrary.Free(_libraryHandle);
            _libraryHandle = nint.Zero;
        }
    }

    [LibraryImport(LibraryName, EntryPoint = "___tracy_startup_profiler")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void StartupProfiler();

    [LibraryImport(LibraryName, EntryPoint = "___tracy_shutdown_profiler")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ShutdownProfiler();

    [LibraryImport(LibraryName, EntryPoint = "___tracy_connected")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int IsConnected();

    [LibraryImport(LibraryName, EntryPoint = "___tracy_emit_zone_begin")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial TracyZoneContext BeginZone(TracySourceLocation* sourceLocation, int active);

    [LibraryImport(LibraryName, EntryPoint = "___tracy_emit_zone_end")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void EndZone(TracyZoneContext context);

    [LibraryImport(LibraryName, EntryPoint = "___tracy_emit_frame_mark")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void EmitFrameMark(nint name);

    [LibraryImport(LibraryName, EntryPoint = "___tracy_emit_message_appinfo")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void EmitAppInfo(nint text, nuint length);
}
#endif
