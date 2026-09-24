using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using LightlessSync.Platform;

namespace LightlessSync.FileCache;

public sealed partial class WofCompactionEngine
{
    private const uint DeleteExternalBackingControl = 0x90314U;
    private const uint FileProvider = 2U;
    private const int CompressionNotBeneficial = unchecked((int)0x80070158);
    private const int OperationFailed = unchecked((int)0x80004005);
    private const int AlreadyDecompacted = 342;
    private const int MaxOpenAttempts = 3;
    private const long MinimumFileSize = 8 * 1024L;

    private readonly ILogger _logger;
    private readonly bool _isWine;
    private readonly IPlatformFileSystem _fileSystem;

    [StructLayout(LayoutKind.Sequential)]
    private struct WofFileCompressionInfo
    {
        public uint Algorithm;
        public uint Flags;
    }

    private enum CompressionAlgorithm : uint
    {
        Xpress4K,
        Lzx,
        Xpress8K,
        Xpress16K
    }

    public WofCompactionEngine(ILogger logger, bool isWine, IPlatformFileSystem fileSystem)
    {
        _logger = logger;
        _isWine = isWine;
        _fileSystem = fileSystem;
    }

    public FileCompactionResult Compact(string filePath)
    {
        var file = new FileInfo(filePath);
        if (!file.Exists)
            return new FileCompactionResult(FileCompactionStatus.Missing);

        if (!SupportsWof(filePath))
            return new FileCompactionResult(FileCompactionStatus.Unsupported);

        if (file.Length < MinimumFileSize)
            return new FileCompactionResult(FileCompactionStatus.BelowMinimumSize);

        if (TryGetCompression(filePath, out bool compacted, out uint provider) && compacted)
        {
            return new FileCompactionResult(provider == FileProvider
                ? FileCompactionStatus.AlreadyCompacted
                : FileCompactionStatus.Unsupported);
        }

        long oldSizeOnDisk = GetFileSizeOnDisk(file);
        var info = new WofFileCompressionInfo
        {
            Algorithm = (uint)CompressionAlgorithm.Xpress8K
        };

        int result;
        try
        {
            result = WithFileHandle(filePath, handle =>
                WofSetFileDataLocation(handle, FileProvider, in info, (uint)Marshal.SizeOf<WofFileCompressionInfo>()));
        }
        catch (DllNotFoundException ex)
        {
            _logger.LogTrace(ex, "WofUtil not available; skipping NTFS compaction for {file}", filePath);
            return new FileCompactionResult(FileCompactionStatus.Unsupported);
        }
        catch (EntryPointNotFoundException ex)
        {
            _logger.LogTrace(ex, "WOF entrypoint missing; skipping NTFS compaction for {file}", filePath);
            return new FileCompactionResult(FileCompactionStatus.Unsupported);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error compacting file {file}", filePath);
            return new FileCompactionResult(FileCompactionStatus.Failed);
        }

        if (result == CompressionNotBeneficial)
            return new FileCompactionResult(FileCompactionStatus.CompressionNotBeneficial, oldSizeOnDisk, oldSizeOnDisk, result);

        if (result != 0)
        {
            _logger.LogWarning("Failed to compact {file}: {result:X8}", filePath, result);
            return new FileCompactionResult(FileCompactionStatus.Failed, oldSizeOnDisk, oldSizeOnDisk, result);
        }

        long newSizeOnDisk = GetFileSizeOnDisk(file);
        _logger.LogDebug("NTFS compressed XPRESS8K {file} {old} -> {new}",
            filePath, oldSizeOnDisk, newSizeOnDisk);
        return new FileCompactionResult(FileCompactionStatus.Compacted, oldSizeOnDisk, newSizeOnDisk);
    }

    public FileCompactionResult Decompact(string filePath)
    {
        var file = new FileInfo(filePath);
        if (!file.Exists)
            return new FileCompactionResult(FileCompactionStatus.Missing);

        if (!SupportsWof(filePath))
            return new FileCompactionResult(FileCompactionStatus.Unsupported);

        if (!TryGetCompression(filePath, out bool compacted, out uint provider))
            return new FileCompactionResult(FileCompactionStatus.Unsupported);

        if (!compacted)
            return new FileCompactionResult(FileCompactionStatus.AlreadyDecompacted);

        if (provider != FileProvider)
            return new FileCompactionResult(FileCompactionStatus.Unsupported);

        long oldSizeOnDisk = GetFileSizeOnDisk(file);
        int errorCode = 0;
        bool success = TryWithFileHandle(filePath, handle =>
        {
            if (DeviceIoControl(handle, DeleteExternalBackingControl,
                    IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                return true;

            errorCode = Marshal.GetLastWin32Error();
            return errorCode == AlreadyDecompacted;
        });

        if (!success)
        {
            _logger.LogWarning("Failed to decompact {file}: {error}", filePath, errorCode);
            return new FileCompactionResult(FileCompactionStatus.Failed, oldSizeOnDisk, oldSizeOnDisk, errorCode);
        }

        long newSizeOnDisk = GetFileSizeOnDisk(file);
        _logger.LogTrace("Decompacted NTFS file {file}", filePath);
        return new FileCompactionResult(FileCompactionStatus.Decompacted, oldSizeOnDisk, newSizeOnDisk);
    }

    public long GetFileSizeOnDisk(FileInfo file)
    {
        if (!SupportsWof(file.FullName))
            return file.Length;

        try
        {
            int blockSize = _fileSystem.GetAllocationUnitSize(file.FullName) ?? 0;
            if (blockSize <= 0)
                return file.Length;

            uint low = GetCompressedFileSizeW(file.FullName, out uint high);
            if (low == uint.MaxValue)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 0)
                    throw new Win32Exception(error);
            }

            long size = ((long)high << 32) | low;
            return ((size + blockSize - 1) / blockSize) * blockSize;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed stat size for {file}, fallback to Length", file.FullName);
            return file.Length;
        }
    }

    private bool SupportsWof(string filePath)
        => OperatingSystem.IsWindows() && !_isWine && _fileSystem.GetFilesystemType(filePath) == FilesystemType.NTFS;

    private static bool TryGetCompression(string filePath, out bool compacted, out uint provider)
    {
        compacted = false;
        provider = 0;

        try
        {
            uint size = (uint)Marshal.SizeOf<WofFileCompressionInfo>();
            int result = WofIsExternalFile(filePath, out int external, out provider, out _, ref size);
            compacted = result == 0 && external != 0;
            return result == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private int WithFileHandle(string filePath, Func<SafeFileHandle, int> operation)
    {
        int errorCode = 0;
        bool opened = TryWithFileHandle(filePath, handle =>
        {
            errorCode = operation(handle);
            return true;
        });
        return opened ? errorCode : OperationFailed;
    }

    private bool TryWithFileHandle(string filePath, Func<SafeFileHandle, bool> operation)
    {
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;

        for (int attempt = 0; attempt < MaxOpenAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, share);
                if (stream.SafeFileHandle.IsInvalid)
                    return false;

                return operation(stream.SafeFileHandle);
            }
            catch (IOException ex) when (attempt < MaxOpenAttempts - 1)
            {
                int delay = 150 * (attempt + 1);
                _logger.LogTrace(ex, "File busy, retrying in {delay}ms for {file}", delay, filePath);
                Thread.Sleep(delay);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "File still in use after {attempts} attempts, skipping {file}", MaxOpenAttempts, filePath);
                return false;
            }
        }

        return false;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetCompressedFileSizeW([MarshalAs(UnmanagedType.LPWStr)] string fileName, out uint fileSizeHigh);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        IntPtr outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [LibraryImport("WofUtil.dll")]
    private static partial int WofIsExternalFile(
        [MarshalAs(UnmanagedType.LPWStr)] string filePath,
        out int isExternalFile,
        out uint provider,
        out WofFileCompressionInfo info,
        ref uint bufferLength);

    [LibraryImport("WofUtil.dll")]
    private static partial int WofSetFileDataLocation(
        SafeFileHandle fileHandle,
        uint provider,
        in WofFileCompressionInfo externalFileInfo,
        uint length);
}
