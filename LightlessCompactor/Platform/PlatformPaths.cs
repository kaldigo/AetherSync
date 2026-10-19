using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LightlessSync.Platform
{
    /// <summary> translates existing paths between the process and its Unix namespace without guessing drive mappings </summary>
    public interface IPlatformPaths
    {
        /// <summary> whether the composition root identified this Windows runtime as Wine </summary>
        bool IsWine { get; }

        /// <summary> the host operating system </summary>
        OSPlatform HostPlatform { get; }

        /// <summary> whether Unix operations are supported by this runtime </summary>
        bool SupportsUnix { get; }

        /// <summary> converts an absolute process path; requires an existing path or parent under Wine </summary>
        /// <returns> an absolute path in the current Unix namespace, not necessarily outside a container </returns>
        string ToUnixPath(string processPath);

        /// <summary> converts an absolute Unix path into a path usable by this process </summary>
        /// <returns> a process path, or throws when translation is unavailable </returns>
        string ToProcessPath(string unixPath);
    }

    /// <summary>
    /// Utility methods for translating paths between the current process and its Unix namespace.
    /// </summary>
    public sealed unsafe partial class PlatformPaths(OSPlatform hostPlatform) : IPlatformPaths
    {
        private const uint UnixCodePage = 65010;
        private const uint RejectInvalidBytes = 0x8;
        private const uint RejectInvalidCharacters = 0x80;

        public bool IsWine { get; } = hostPlatform != OSPlatform.Windows && OperatingSystem.IsWindows();
        public OSPlatform HostPlatform { get; } = hostPlatform;
        public bool SupportsUnix => IsWine || OperatingSystem.IsLinux();

        /// <summary>
        /// Resolve a path to its Unix equivalent. Under Wine, translates drive letter
        /// paths (Z:\, C:\, etc.) to native Unix paths using Wine's current mappings.
        /// On native Linux, normalizes the absolute path. Native Windows is unsupported.
        /// </summary>
        public string ToUnixPath(string processPath)
        {
            ValidatePath(processPath);
            if (!Path.IsPathFullyQualified(processPath))
                throw new ArgumentException("An absolute process path is required", nameof(processPath));
            if (!IsWine)
            {
                RequireUnix();
                return Path.GetFullPath(processPath);
            }

            nint library = NativeLibrary.Load("kernel32.dll");
            nint result = 0;
            try
            {
                nint address = NativeLibrary.GetExport(library, "wine_get_unix_file_name");
                fixed (char* source = Path.GetFullPath(processPath))
                    result = ((delegate* unmanaged[Cdecl]<char*, nint>)address)(source);
                if (result == 0)
                    throw new IOException("Wine could not translate the process path");

                return DecodeUnixPath((byte*)result);
            }
            finally
            {
                if (result != 0)
                    _ = HeapFree(GetProcessHeap(), 0, result);
                NativeLibrary.Free(library);
            }
        }

        /// <summary>
        /// Resolve a Unix path to its process equivalent using Wine's current mappings.
        /// On native Linux, normalizes the absolute path. Native Windows is unsupported.
        /// </summary>
        public string ToProcessPath(string unixPath)
        {
            ValidatePath(unixPath);
            if (!unixPath.StartsWith('/') || unixPath.StartsWith("//", StringComparison.Ordinal))
                throw new ArgumentException("An absolute Unix path is required", nameof(unixPath));
            if (!IsWine)
            {
                RequireUnix();
                return Path.GetFullPath(unixPath);
            }
            if (unixPath.Contains('\\'))
                throw new ArgumentException("Wine cannot represent a Unix filename containing a backslash", nameof(unixPath));

            nint library = NativeLibrary.Load("kernel32.dll");
            nint result = 0;
            try
            {
                nint address = NativeLibrary.GetExport(library, "wine_get_dos_file_name");
                int length = WideCharToMultiByte(UnixCodePage, RejectInvalidCharacters, unixPath, -1, null, 0, null, null);
                if (length <= 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                byte[] bytes = new byte[length];
                fixed (byte* destination = bytes)
                {
                    if (WideCharToMultiByte(UnixCodePage, RejectInvalidCharacters, unixPath, -1, destination, length, null, null) != length)
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    if (!string.Equals(DecodeUnixPath(destination), unixPath, StringComparison.Ordinal))
                        throw new IOException("The path cannot be represented in Wine's Unix encoding");
                    result = ((delegate* unmanaged[Cdecl]<byte*, nint>)address)(destination);
                }

                return Marshal.PtrToStringUni(result)
                    ?? throw new IOException("Wine could not translate the Unix path");
            }
            finally
            {
                // wine returns process heap allocations
                if (result != 0)
                    _ = HeapFree(GetProcessHeap(), 0, result);
                NativeLibrary.Free(library);
            }
        }

        private static string DecodeUnixPath(byte* source)
        {
            int length = MultiByteToWideChar(UnixCodePage, RejectInvalidBytes, source, -1, null, 0);
            if (length <= 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            char[] characters = new char[length];
            fixed (char* destination = characters)
            {
                if (MultiByteToWideChar(UnixCodePage, RejectInvalidBytes, source, -1, destination, length) != length)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            return new string(characters, 0, length - 1);
        }

        private void RequireUnix()
        {
            if (!SupportsUnix)
                throw new PlatformNotSupportedException("Unix paths require Linux or Wine");
        }

        private static void ValidatePath(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (path.Contains('\0'))
                throw new ArgumentException("Paths cannot contain a null character", nameof(path));
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial int MultiByteToWideChar(uint codePage, uint flags, byte* source, int sourceLength,
            char* destination, int destinationLength);

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial int WideCharToMultiByte(uint codePage, uint flags, string source, int sourceLength,
            byte* destination, int destinationLength, byte* defaultCharacter, int* usedDefaultCharacter);

        [LibraryImport("kernel32.dll")]
        private static partial nint GetProcessHeap();

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool HeapFree(nint heap, uint flags, nint memory);
    }
}
