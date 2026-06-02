using LightlessSync.Services.Compactor;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using static LightlessSync.Utils.FileSystemHelper;

namespace LightlessSync.FileCache;

public sealed partial class FileCompactor : IDisposable
{
    public const uint FSCTL_DELETE_EXTERNAL_BACKING = 0x90314U;
    public const ulong WOF_PROVIDER_FILE = 2UL;
    public const int _maxRetries = 3;

    private readonly ConcurrentDictionary<string, byte> _pendingCompactions;
    private readonly ILogger<FileCompactor> _logger;
    private readonly ICompactorContext _context;
    private readonly ICompactionExecutor _compactionExecutor;

    private readonly Channel<string> _compactionQueue;
    private readonly CancellationTokenSource _compactionCts = new();

    private readonly List<Task> _workers = [];
    private readonly SemaphoreSlim _globalGate;

    private readonly int _workerCount;
    private readonly int _maxParallelCompactions;

    private const int DualCoreThreshold = 6;
    private const int MaxParallelCompactionCap = 2;
    private const int MaxQueueWorkers = 2;
    private const int HashStringLength = 40;

    private readonly WofFileCompressionInfoV1 _efInfo = new()
    {
        Algorithm = (int)CompressionAlgorithm.XPRESS8K,
        Flags = 0
    };

    public event Action<string, long, long>? FileSizeOnDiskChanged;

    private void NotifyFileSizeOnDiskChanged(string filePath, long oldSizeOnDisk, long newSizeOnDisk)
    {
        try
        {
            FileSizeOnDiskChanged?.Invoke(filePath, oldSizeOnDisk, newSizeOnDisk);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying on disk size change for {file}", filePath);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WofFileCompressionInfoV1
    {
        public int Algorithm;
        public ulong Flags;
    }

    private enum CompressionAlgorithm
    {
        NO_COMPRESSION = -2,
        LZNT1 = -1,
        XPRESS4K = 0,
        LZX = 1,
        XPRESS8K = 2,
        XPRESS16K = 3
    }

    public FileCompactor(ILogger<FileCompactor> logger, ICompactorContext context, ICompactionExecutor compactionExecutor)
    {
        _pendingCompactions = new(StringComparer.OrdinalIgnoreCase);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _compactionExecutor = compactionExecutor ?? throw new ArgumentNullException(nameof(compactionExecutor));

        _compactionQueue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });

        var cpuCores = Math.Max(1, Environment.ProcessorCount);
        _maxParallelCompactions = cpuCores > DualCoreThreshold
            ? MaxParallelCompactionCap
            : 1;

        //Setup gates for the threads and setup worker count
        _globalGate = new SemaphoreSlim(_maxParallelCompactions, _maxParallelCompactions);

        _workerCount = Math.Min(_maxParallelCompactions, MaxQueueWorkers);

        //Setup workers on the queue
        for (int i = 0; i < _workerCount; i++)
        {
            int workerId = i;

            _workers.Add(Task.Factory.StartNew(
                () => ProcessQueueWorkerAsync(workerId, _compactionCts.Token),
                _compactionCts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap());
        }

        _logger.LogInformation("FileCompactor started with {workers} queue workers and {parallel} parallel compactions",
            _workerCount, _maxParallelCompactions);
    }

    public bool MassCompactRunning { get; private set; }
    public string Progress { get; private set; } = string.Empty;

    /// <summary>
    /// Compact the storage of the Cache Folder
    /// </summary>
    /// <param name="compress">Used to check if files needs to be compressed</param>
    public void CompactStorage(bool compress, int? maxDegree = null)
    {
        MassCompactRunning = true;

        try
        {
            var folder = _context.CacheFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning("Filecompacator couldnt find your Cache folder: {folder}", folder);
                Progress = "0/0";
                return;
            }

            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToArray();
            var total = files.Length;
            Progress = $"0/{total}";
            if (total == 0) return;

            var degree = maxDegree ?? _maxParallelCompactions;

            var done = 0;
            int workerCounter = -1;
            var po = new ParallelOptions
            {
                MaxDegreeOfParallelism = degree,
                CancellationToken = _compactionCts.Token
            };

            Parallel.ForEach(files, po, localInit: () => Interlocked.Increment(ref workerCounter), body: (file, state, workerId) =>
            {
                _globalGate.WaitAsync(po.CancellationToken).GetAwaiter().GetResult();

                if (!_pendingCompactions.TryAdd(file, 0))
                    return -1;

                try
                {
                    try
                    {
                        if (compress)
                        {
                            if (_context.UseCompactor)
                                CompactFile(file, workerId, po.CancellationToken);
                        }
                        else
                        {
                            DecompressFile(file, workerId);
                        }
                    }
                    catch (IOException ioEx)
                    {
                        _logger.LogDebug(ioEx, "[W{worker}] File being read/written, skipping file: {file}", workerId, file);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[W{worker}] Error processing file: {file}", workerId, file);
                    }
                    finally
                    {
                        var n = Interlocked.Increment(ref done);
                        Progress = $"{n}/{total}";
                    }
                }
                finally
                {
                    _pendingCompactions.TryRemove(file, out _);
                    _globalGate.Release();
                }

                return workerId;
            },
            localFinally: _ =>
            {
                //Ignore local finally for now
            });
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Mass compaction call got cancelled, shutting off compactor.");
        }
        finally
        {
            MassCompactRunning = false;
            Progress = string.Empty;
        }
    }


    /// <summary>
    /// Write all bytes into a directory async
    /// </summary>
    /// <param name="filePath">Bytes will be writen to this filepath</param>
    /// <param name="bytes">Bytes that have to be written</param>
    /// <param name="token">Cancellation Token for interupts</param>
    /// <param name="enqueueCompaction">whether to queue compaction after the write</param>
    /// <returns>Writing Task</returns>
    public async Task WriteAllBytesAsync(string filePath, byte[] bytes, CancellationToken token, bool enqueueCompaction = true)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(filePath, bytes, token).ConfigureAwait(false);

        if (enqueueCompaction && _context.UseCompactor)
            EnqueueCompaction(filePath);
    }

    /// <summary>
    /// Notify the compactor that a file was written directly (streamed) so it can enqueue compaction.
    /// </summary>
    public void NotifyFileWritten(string filePath)
    {
        EnqueueCompaction(filePath);
    }

    public bool TryCompactFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        if (!_context.UseCompactor || !File.Exists(filePath))
            return false;

        try
        {
            CompactFile(filePath, workerId: -1, CancellationToken.None);
            return true;
        }
        catch (IOException ioEx)
        {
            _logger.LogDebug(ioEx, "File being read/written, skipping file: {file}", filePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error compacting file: {file}", filePath);
        }

        return false;
    }

    /// <summary>
    /// Gets the File size on disk for NTFS file systems for the given FileInfo
    /// </summary>
    public long GetFileSizeOnDisk(FileInfo fileInfo)
    {
        var fsType = GetFilesystemType(fileInfo.FullName, _context.IsWine);

        if (fsType == FilesystemType.NTFS && !_context.IsWine)
        {
            (bool flowControl, long value) = GetFileSizeNTFS(fileInfo);
            if (!flowControl)
            {
                return value;
            }
        }

        return fileInfo.Length;
    }

    /// <summary>
    /// Get File Size in an NTFS file system (Windows).
    /// </summary>
    /// <param name="fileInfo">File that you want the size from.</param>
    /// <returns>Succesful check and value of the filesize.</returns>
    private (bool flowControl, long value) GetFileSizeNTFS(FileInfo fileInfo)
    {
        try
        {
            var blockSize = GetBlockSizeForPath(fileInfo.FullName, _logger, _context.IsWine);
            if (blockSize <= 0)
                throw new InvalidOperationException($"Invalid block size {blockSize} for {fileInfo.FullName}");

            uint lo = GetCompressedFileSizeW(fileInfo.FullName, out uint hi);

            if (lo == 0xFFFFFFFF)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 0)
                    throw new Win32Exception(err);
            }

            long size = ((long)hi << 32) | lo;
            long rounded = ((size + blockSize - 1) / blockSize) * blockSize;

            return (flowControl: false, value: rounded);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed stat size for {file}, fallback to Length", fileInfo.FullName);
            return (flowControl: true, value: default);
        }
    }

    /// <summary>
    /// Compress the given file with NTFS WOF compression.
    /// </summary>
    /// <param name="filePath">Path of the decompressed/normal file</param>
    /// <param name="workerId">Worker/Process Id</param>
    /// <param name="token">cancellation token for lease acquisition</param>
    private void CompactFile(string filePath, int workerId, CancellationToken token = default)
    {
        var mutationLease = AcquireMutationLeaseForPath(filePath, token);
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("[W{worker}] Skip compaction: missing {file}", workerId, filePath);
                return;
            }

            var fsType = GetFilesystemType(filePath, _context.IsWine);
            if (fsType != FilesystemType.NTFS || _context.IsWine)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("[W{worker}] Skip compact: unsupported FS for {file}", workerId, filePath);
                return;
            }

            var oldSize = fi.Length;
            int blockSize = (int)(GetFileSizeOnDisk(fi) / 512);
            long minSizeBytes = Math.Max(blockSize, 8 * 1024L);

            if (oldSize < minSizeBytes)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("[W{worker}] Skip compaction: {file} ({size} B) < threshold ({th} B)", workerId, filePath, oldSize, minSizeBytes);
                return;
            }

            if (!IsWOFCompactedFile(filePath))
            {
                var oldSizeOnDisk = GetFileSizeOnDisk(fi);
                if (WOFCompressFile(filePath))
                {
                    var newSize = GetFileSizeOnDisk(fi);
                    if (newSize != oldSizeOnDisk)
                    {
                        NotifyFileSizeOnDiskChanged(filePath, oldSizeOnDisk, newSize);
                    }

                    _logger.LogDebug("[W{worker}] NTFS compressed XPRESS8K {file} {old} -> {new}", workerId, filePath, oldSize, newSize);
                }
                else
                {
                    _logger.LogWarning("[W{worker}] NTFS compression failed or unavailable for {file}", workerId, filePath);
                }
            }
            else
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("[W{worker}] Already NTFS-compressed with XPRESS8K: {file}", workerId, filePath);
            }
        }
        finally
        {
            ReleaseMutationLease(mutationLease);
        }
    }

    /// <summary>
    /// Decompress the given file (NTFS WOF only).
    /// </summary>
    /// <param name="filePath">Path of the decompressed/normal file</param>
    /// <param name="workerId">Worker/Process Id</param>
    private void DecompressFile(string filePath, int workerId)
    {
        _logger.LogDebug("[W{worker}] Decompress request: {file}", workerId, filePath);
        var fsType = GetFilesystemType(filePath, _context.IsWine);

        if (fsType != FilesystemType.NTFS || _context.IsWine)
            return;

        try
        {
            var fi = new FileInfo(filePath);
            var oldSizeOnDisk = fi.Exists ? GetFileSizeOnDisk(fi) : 0;
            if (DecompressWOFFile(filePath, workerId) && fi.Exists)
            {
                var newSizeOnDisk = GetFileSizeOnDisk(fi);
                if (newSizeOnDisk != oldSizeOnDisk)
                {
                    NotifyFileSizeOnDiskChanged(filePath, oldSizeOnDisk, newSizeOnDisk);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[W{worker}] NTFS decompress error {file}", workerId, filePath);
        }
    }

    /// <summary>
    /// Decompress an NTFS File
    /// </summary>
    /// <param name="path">Path of the compressed file</param>
    /// <returns>Decompressing state</returns>
    private bool DecompressWOFFile(string path, int workerID)
    {
        //Check if its already been compressed
        if (TryIsWofExternal(path, out bool isExternal, out int algo))
        {
            if (!isExternal)
            {
                _logger.LogTrace("[W{worker}] Already decompressed file: {file}", workerID, path);
                return true;
            }
            var compressString = ((CompressionAlgorithm)algo).ToString();
            _logger.LogTrace("[W{worker}] WOF compression (algo={algo}) detected for {file}", workerID, compressString, path);
        }

        //This will attempt to start WOF thread.
        return WithFileHandleForWOF(path, FileAccess.ReadWrite, h =>
        {
            if (!DeviceIoControl(h, FSCTL_DELETE_EXTERNAL_BACKING,
                                 IntPtr.Zero, 0, IntPtr.Zero, 0,
                                 out uint _, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                // 342 error code means its been decompressed after the control, we handle it as it succesfully been decompressed.
                if (err == 342)
                {
                    _logger.LogTrace("[W{worker}] Successfully decompressed NTFS file {file}", workerID, path);
                    return true;
                }

                _logger.LogWarning("[W{worker}] DeviceIoControl failed for {file} with Win32 error {err}", workerID, path, err);
                return false;
            }

            _logger.LogTrace("[W{worker}] Successfully decompressed NTFS file {file}", workerID, path);
            return true;
        });
    }

    /// <summary>
    /// Compress an File using the WOF methods (NTFS)
    /// </summary>
    /// <param name="path">Path of the decompressed/normal file</param>
    /// <returns>Compessing state</returns>
    private bool WOFCompressFile(string path)
    {
        int size = Marshal.SizeOf<WofFileCompressionInfoV1>();
        IntPtr efInfoPtr = Marshal.AllocHGlobal(size);

        try
        {
            Marshal.StructureToPtr(_efInfo, efInfoPtr, fDeleteOld: false);
            ulong length = (ulong)size;

            return WithFileHandleForWOF(path, FileAccess.ReadWrite, h =>
            {
                int ret = WofSetFileDataLocation(h, WOF_PROVIDER_FILE, efInfoPtr, length);

                // 0x80070158 is the being "already compressed/unsupported" style return
                if (ret != 0 && ret != unchecked((int)0x80070158))
                {
                    _logger.LogWarning("Failed to compact {file}: {ret}", path, ret.ToString("X"));
                    return false;
                }

                return true;
            });
        }
        catch (DllNotFoundException ex)
        {
            _logger.LogTrace(ex, "WofUtil not available; skipping NTFS compaction for {file}", path);
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            _logger.LogTrace(ex, "WOF entrypoint missing on this system (Wine/older OS); skipping NTFS compaction for {file}", path);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error compacting file {path}", path);
            return false;
        }
        finally
        {
            if (efInfoPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(efInfoPtr);
        }
    }

    /// <summary>
    /// Checks if an File is compacted with WOF compression (NTFS)
    /// </summary>
    /// <param name="path">Path of the file</param>
    /// <returns>State of the file</returns>
    private static bool IsWOFCompactedFile(string filePath)
    {
        try
        {
            uint buf = (uint)Marshal.SizeOf<WofFileCompressionInfoV1>();
            int result = WofIsExternalFile(filePath, out int isExternal, out _, out var info, ref buf);
            if (result != 0 || isExternal == 0)
                return false;

            return info.Algorithm == (int)CompressionAlgorithm.XPRESS8K
                || info.Algorithm == (int)CompressionAlgorithm.XPRESS4K
                || info.Algorithm == (int)CompressionAlgorithm.XPRESS16K
                || info.Algorithm == (int)CompressionAlgorithm.LZX
                || info.Algorithm == (int)CompressionAlgorithm.LZNT1
                || info.Algorithm == (int)CompressionAlgorithm.NO_COMPRESSION;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Checks if an File is compacted any WOF compression with an WOF backing (NTFS)
    /// </summary>
    /// <param name="path">Path of the file</param>
    /// <returns>State of the file, if its an external (no backing) and which algorithm if detected</returns>
    private static bool TryIsWofExternal(string path, out bool isExternal, out int algorithm)
    {
        isExternal = false;
        algorithm = 0;
        try
        {
            uint buf = (uint)Marshal.SizeOf<WofFileCompressionInfoV1>();
            int hr = WofIsExternalFile(path, out int ext, out _, out var info, ref buf);
            if (hr == 0 && ext != 0)
            {
                isExternal = true;
                algorithm = info.Algorithm;
            }
            return true;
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

    /// <summary>
    /// Attempt opening file stream for WOF functions
    /// </summary>
    /// <param name="path">File that has to be accessed</param>
    /// <param name="access">Permissions for the file</param>
    /// <param name="body">Access of the file stream for the WOF function to handle.</param>
    /// <returns>State of the attempt for the file</returns>
    private bool WithFileHandleForWOF(string path, FileAccess access, Func<SafeFileHandle, bool> body)
    {
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;

        for (int attempt = 0; attempt < _maxRetries; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, access, share);

                var handle = fs.SafeFileHandle;
                if (handle.IsInvalid)
                {
                    _logger.LogWarning("Invalid file handle for {file}", path);
                    return false;
                }

                return body(handle);
            }
            catch (IOException ex)
            {
                if (attempt == _maxRetries - 1)
                {
                    _logger.LogWarning(ex, "File still in use after {attempts} attempts, skipping {file}", _maxRetries, path);
                    return false;
                }

                int delay = 150 * (attempt + 1);
                _logger.LogTrace(ex, "File busy, retrying in {delay}ms for {file}", delay, path);
                Thread.Sleep(delay);
            }
        }

        return false;
    }

    /// <summary>
    /// Enqueues the compaction of a filepath.
    /// </summary>
    private void EnqueueCompaction(string filePath)
    {
        // Safe-checks
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        if (!_context.UseCompactor)
            return;

        if (!File.Exists(filePath))
            return;

        if (!_pendingCompactions.TryAdd(filePath, 0))
            return;

        bool enqueued = false;
        try
        {
            var fsType = GetFilesystemType(filePath, _context.IsWine);

            // Only NTFS compaction is handled here.
            // Btrfs compression is handled at the directory level by BtrfsCompressionManager.
            if (fsType != FilesystemType.NTFS || _context.IsWine)
            {
                _logger.LogTrace("Skip enqueue (not NTFS or under Wine) {fs} {file}", fsType, filePath);
                return;
            }

            if (!_compactionQueue.Writer.TryWrite(filePath))
            {
                _logger.LogTrace("Skip enqueue: compaction channel is/got closed {file}", filePath);
                return;
            }

            enqueued = true;
            _logger.LogTrace("Queued compaction for {file} (fs={fs})", filePath, fsType);
        }
        finally
        {
            if (!enqueued)
                _pendingCompactions.TryRemove(filePath, out _);
        }
    }

    /// <summary>
    /// Process the queue, meant for a worker/thread
    /// </summary>
    /// <param name="token">Cancellation token for the worker whenever it needs to be stopped</param>
    private async Task ProcessQueueWorkerAsync(int workerId, CancellationToken token)
    {
        try
        {
            while (await _compactionQueue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_compactionQueue.Reader.TryRead(out var filePath))
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        await _globalGate.WaitAsync(token).ConfigureAwait(false);

                        try
                        {
                            if (_context.UseCompactor && File.Exists(filePath))
                            {
                                var fi = new FileInfo(filePath);
                                var oldSizeOnDisk = GetFileSizeOnDisk(fi);
                                if (!TryCompactExternalWithLease(filePath, token))
                                {
                                    CompactFile(filePath, workerId, token);
                                }
                                else
                                {
                                    var newSizeOnDisk = GetFileSizeOnDisk(fi);
                                    if (newSizeOnDisk != oldSizeOnDisk)
                                    {
                                        NotifyFileSizeOnDiskChanged(filePath, oldSizeOnDisk, newSizeOnDisk);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            _globalGate.Release();
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error compacting file {file}", filePath);
                    }
                    finally
                    {
                        _pendingCompactions.TryRemove(filePath, out _);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down worker, this exception is expected
        }
    }

    /// <summary>
    /// attempt to compact a file through external executor while holding mutation lease
    /// </summary>
    /// <param name="filePath">path of the file to compact</param>
    /// <param name="token">cancellation token for lease acquisition</param>
    /// <returns>successful compaction state</returns>
    private bool TryCompactExternalWithLease(string filePath, CancellationToken token)
    {
        var mutationLease = AcquireMutationLeaseForPath(filePath, token);
        try
        {
            return _compactionExecutor.TryCompact(filePath);
        }
        finally
        {
            ReleaseMutationLease(mutationLease);
        }
    }

    /// <summary>
    /// acquire a mutation lease for a cache asset path when available
    /// </summary>
    /// <param name="filePath">path of the file to resolve into hash and extension</param>
    /// <param name="token">cancellation token for lease acquisition</param>
    /// <returns>lease handle when acquired, otherwise null</returns>
    private IAsyncDisposable? AcquireMutationLeaseForPath(string filePath, CancellationToken token)
    {
        var coordinator = _context.MutationLeaseCoordinator;
        if (coordinator is null || !TryExtractAssetKey(filePath, out var hash, out var extension))
        {
            return null;
        }

        return coordinator.AcquireMutationLeaseAsync(hash, extension, token).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// release mutation lease synchronously when present
    /// </summary>
    /// <param name="lease">lease handle to dispose</param>
    private static void ReleaseMutationLease(IAsyncDisposable? lease)
    {
        if (lease is null)
        {
            return;
        }

        lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// extract hash and extension from cache file path
    /// </summary>
    /// <param name="filePath">path to parse</param>
    /// <param name="hash">extracted hash part from filename</param>
    /// <param name="extension">extracted extension without dot</param>
    /// <returns>successful extraction state</returns>
    private static bool TryExtractAssetKey(string filePath, out string hash, out string extension)
    {
        hash = string.Empty;
        extension = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(filePath);
        if (fileName.Length != HashStringLength || !IsHexString(fileName))
        {
            return false;
        }

        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            return false;
        }

        hash = fileName;
        extension = ext.TrimStart('.');
        return extension.Length > 0;
    }

    /// <summary>
    /// check if the given value is a valid hex string
    /// </summary>
    /// <param name="value">value that should be validated</param>
    /// <returns>hex string validation state</returns>
    private static bool IsHexString(string value)
    {
        foreach (var c in value)
        {
            var isHex = c is >= '0' and <= '9'
                || c is >= 'a' and <= 'f'
                || c is >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }


    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetCompressedFileSizeW([MarshalAs(UnmanagedType.LPWStr)] string lpFileName, out uint lpFileSizeHigh);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [LibraryImport("WofUtil.dll")]
    private static partial int WofIsExternalFile([MarshalAs(UnmanagedType.LPWStr)] string Filepath, out int IsExternalFile, out uint Provider, out WofFileCompressionInfoV1 Info, ref uint BufferLength);

    [LibraryImport("WofUtil.dll")]
    private static partial int WofSetFileDataLocation(SafeFileHandle FileHandle, ulong Provider, IntPtr ExternalFileInfo, ulong Length);

    public void Dispose()
    {
        _globalGate?.Dispose();

        _compactionQueue.Writer.TryComplete();
        _compactionCts.Cancel();

        try
        {
            Task.WaitAll([.. _workers.Where(t => t != null)], TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore this catch on the dispose
        }
        finally
        {
            _compactionCts.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
