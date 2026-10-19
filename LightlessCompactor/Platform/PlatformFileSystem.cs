using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LightlessSync.Platform
{
    public enum FilesystemType
    {
        Unknown,
        NTFS, // Compressable on file level
        Btrfs, // Compressable on file level
        Ext, // Uncompressable
        Xfs, // Uncompressable
        Apfs, // Compressable on OS
        HfsPlus, // Compressable on OS
        Fat, // Uncompressable
        Exfat, // Uncompressable
        Zfs // Compressable, not on file level
    }

    public readonly record struct PlatformStorageSpace(long AvailableBytes, long TotalBytes);

    /// <summary> queries the filesystem containing an existing process path without drive root caches </summary>
    public interface IPlatformFileSystem
    {
        /// <summary> returns Unknown when the filesystem cannot be identified </summary>
        FilesystemType GetFilesystemType(string path);

        /// <summary> returns compressed bytes rounded to allocation units on native Windows NTFS, or null when unsupported </summary>
        /// <remarks> query failures throw, other filesystems keep their existing logical size accounting </remarks>
        long? GetFileSizeOnDisk(string path);

        /// <summary> queries caller available capacity for the directory; throws when unavailable </summary>
        PlatformStorageSpace GetStorageSpace(string directoryPath);
    }

    public sealed unsafe partial class PlatformFileSystem(IPlatformPaths paths, IUnixCommandRunner commands) : IPlatformFileSystem
    {
        public FilesystemType GetFilesystemType(string path)
        {
            try
            {
                if (paths.SupportsUnix)
                    return paths.HostPlatform == OSPlatform.OSX ? ReadMacFilesystemType(path) : ReadUnixInfo(path).Type;
                using SafeFileHandle handle = OpenWindowsPath(path);
                return ReadWindowsType(handle);
            }
            catch (Exception ex) when (IsQueryFailure(ex))
            {
                return FilesystemType.Unknown;
            }
        }

        public long? GetFileSizeOnDisk(string path)
        {
            if (!OperatingSystem.IsWindows() || paths.IsWine)
                return null;
            using SafeFileHandle handle = OpenWindowsPath(path);
            return ReadWindowsType(handle) == FilesystemType.NTFS ? ReadWindowsFileSize(handle) : null;
        }

        public PlatformStorageSpace GetStorageSpace(string directoryPath)
        {
            string fullPath = RequireAbsolutePath(directoryPath);
            if (OperatingSystem.IsWindows())
            {
                if (!Path.EndsInDirectorySeparator(fullPath))
                    fullPath += Path.DirectorySeparatorChar;
                if (!GetDiskFreeSpaceEx(fullPath, out ulong available, out ulong total, out _))
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error is 2 or 3 or 267)
                        throw new DirectoryNotFoundException($"Filesystem directory does not exist: {fullPath}");
                    throw new Win32Exception(error);
                }
                return new PlatformStorageSpace(checked((long)available), checked((long)total));
            }

            return ReadUnixInfo(RequireExistingPath(fullPath, directoryOnly: true)).Space;
        }

        private UnixFileSystemInfo ReadUnixInfo(string path)
        {
            // Under Wine, convert drive letter paths (e.g. Z:\data\...) to Unix
            // paths before querying stat. Keep the translated path out of
            // Path.GetFullPath, which would interpret it as a Windows path.
            string unixPath = paths.ToUnixPath(RequireAbsolutePath(path));
            UnixCommandResult result = commands.Run("stat", ["-f", "--format=%T\n%S\n%a\n%b", "--", unixPath],
                timeout: TimeSpan.FromSeconds(5));
            result.EnsureSuccess();
            return ParseUnixInfo(result.StandardOutput);
        }

        private FilesystemType ReadMacFilesystemType(string path)
        {
            string unixPath = paths.ToUnixPath(RequireAbsolutePath(path));
            UnixCommandResult result = commands.Run("/bin/df", ["--libxo", "json", "-Y", "--", unixPath],
                timeout: TimeSpan.FromSeconds(5));
            result.EnsureSuccess();
            return ParseMacFilesystemType(result.StandardOutput);
        }

        internal static FilesystemType ParseMacFilesystemType(string output)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(output);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("storage-system-information", out JsonElement storage)
                    && storage.ValueKind == JsonValueKind.Object
                    && storage.TryGetProperty("filesystem", out JsonElement filesystems)
                    && filesystems.ValueKind == JsonValueKind.Array && filesystems.GetArrayLength() == 1
                    && filesystems[0].ValueKind == JsonValueKind.Object
                    && filesystems[0].TryGetProperty("type", out JsonElement type)
                    && type.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(type.GetString()))
                    return ParseType(type.GetString()!.Trim());
            }
            catch (JsonException ex)
            {
                throw new IOException("df returned invalid filesystem information", ex);
            }

            throw new IOException("df returned invalid filesystem information");
        }

        internal static UnixFileSystemInfo ParseUnixInfo(string output)
        {
            string[] fields = output.TrimEnd('\r', '\n').Split('\n');
            if (fields.Length != 4
                || !int.TryParse(fields[1].TrimEnd('\r'), NumberStyles.None, CultureInfo.InvariantCulture, out int unit) || unit <= 0
                || !long.TryParse(fields[2].TrimEnd('\r'), NumberStyles.None, CultureInfo.InvariantCulture, out long available)
                || !long.TryParse(fields[3].TrimEnd('\r'), NumberStyles.None, CultureInfo.InvariantCulture, out long total))
                throw new IOException("stat returned invalid filesystem information");
            return new UnixFileSystemInfo(ParseType(fields[0].TrimEnd('\r')), unit,
                new PlatformStorageSpace(checked(available * unit), checked(total * unit)));
        }

        private static FilesystemType ParseType(string value)
        {
            return value.ToUpperInvariant() switch
            {
                "NTFS" or "NTFS3" => FilesystemType.NTFS,
                "BTRFS" => FilesystemType.Btrfs,
                "EXT2/EXT3" or "EXT4" => FilesystemType.Ext,
                "XFS" => FilesystemType.Xfs,
                "APFS" => FilesystemType.Apfs,
                "HFS" or "HFSPLUS" => FilesystemType.HfsPlus,
                "MSDOS" or "VFAT" or "FAT" or "FAT32" => FilesystemType.Fat,
                "EXFAT" => FilesystemType.Exfat,
                "ZFS" => FilesystemType.Zfs,
                _ => FilesystemType.Unknown,
            };
        }

        private static string RequireAbsolutePath(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (!Path.IsPathFullyQualified(path))
                throw new ArgumentException("An absolute process path is required", nameof(path));
            return Path.GetFullPath(path);
        }

        private static string RequireExistingPath(string path, bool directoryOnly = false)
        {
            string fullPath = RequireAbsolutePath(path);
            if (!Directory.Exists(fullPath) && (directoryOnly || !File.Exists(fullPath)))
                throw new DirectoryNotFoundException($"Filesystem path does not exist or is inaccessible: {fullPath}");
            return fullPath;
        }

        private static bool IsQueryFailure(Exception ex)
            => ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException
                or NotSupportedException or TimeoutException or OverflowException or EntryPointNotFoundException or DllNotFoundException;

        internal readonly record struct UnixFileSystemInfo(FilesystemType Type, int AllocationUnit, PlatformStorageSpace Space);

        [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetDiskFreeSpaceEx(string directoryPath, out ulong availableBytes,
            out ulong totalBytes, out ulong totalFreeBytes);
    }
}
