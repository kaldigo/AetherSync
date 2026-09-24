using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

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

        /// <summary> returns the allocation unit in bytes, or null when unavailable </summary>
        int? GetAllocationUnitSize(string path);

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
                    return ReadUnixInfo(path).Type;
                string mount = GetWindowsMount(path);
                char[] name = new char[64];
                fixed (char* destination = name)
                {
                    if (!GetVolumeInformation(mount, null, 0, out _, out _, out _, destination, (uint)name.Length))
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    return ParseType(new string(destination));
                }
            }
            catch (Exception ex) when (IsQueryFailure(ex))
            {
                return FilesystemType.Unknown;
            }
        }

        public int? GetAllocationUnitSize(string path)
        {
            try
            {
                if (paths.SupportsUnix)
                    return ReadUnixInfo(path).AllocationUnit;
                string mount = GetWindowsMount(path);
                if (!GetDiskFreeSpace(mount, out uint sectors, out uint bytes, out _, out _))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return checked((int)(sectors * (long)bytes));
            }
            catch (Exception ex) when (IsQueryFailure(ex))
            {
                return null;
            }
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
            // Under Wine, convert drive letter paths (e.g. Z:\data\...) to Linux
            // paths before querying stat. Keep the translated path out of
            // Path.GetFullPath, which would interpret it as a Windows path.
            string unixPath = paths.ToUnixPath(RequireAbsolutePath(path));
            UnixCommandResult result = commands.Run("stat", ["-f", "--format=%T\n%S\n%a\n%b", "--", unixPath],
                timeout: TimeSpan.FromSeconds(5));
            result.EnsureSuccess();
            return ParseUnixInfo(result.StandardOutput);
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
                "HFSPLUS" => FilesystemType.HfsPlus,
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

        private static string GetWindowsMount(string path)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows volume queries require Windows");
            string fullPath = RequireExistingPath(path);
            char[] buffer = new char[32768];
            fixed (char* destination = buffer)
            {
                if (!GetVolumePathName(fullPath, destination, (uint)buffer.Length))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                return new string(destination);
            }
        }

        private static bool IsQueryFailure(Exception ex)
            => ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException
                or NotSupportedException or TimeoutException or OverflowException or EntryPointNotFoundException or DllNotFoundException;

        internal readonly record struct UnixFileSystemInfo(FilesystemType Type, int AllocationUnit, PlatformStorageSpace Space);

        [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetVolumePathName(string path, char* volumePath, uint length);

        [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetVolumeInformation(string root, char* volumeName, uint volumeNameLength,
            out uint serial, out uint maxComponentLength, out uint flags, char* filesystemName, uint filesystemNameLength);

        [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector,
            out uint freeClusters, out uint totalClusters);

        [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetDiskFreeSpaceEx(string directoryPath, out ulong availableBytes,
            out ulong totalBytes, out ulong totalFreeBytes);
    }
}
