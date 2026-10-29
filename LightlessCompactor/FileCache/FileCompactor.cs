using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Threading.Channels;
using LightlessSync.Platform;

namespace LightlessSync.FileCache;

public sealed class FileCompactor : IDisposable
{
    private sealed class CompactionWorkItem
    {
        private int _state;

        public CompactionWorkItem(string filePath)
        {
            FilePath = filePath;
        }

        public string FilePath { get; }
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryStart() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        public bool TryCancelQueued() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;
    }

    private const int Sha1HashStringLength = 40;
    private const int Blake3HashStringLength = 64;
    private const int CompactionConcurrency = 2;

    private readonly ConcurrentDictionary<string, CompactionWorkItem> _pendingCompactions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<FileCompactor> _logger;
    private readonly ICompactorContext _context;
    private readonly ICompactionExecutor _compactionExecutor;
    private readonly WofCompactionEngine _wofEngine;
    private readonly IPlatformFileSystem _fileSystem;
    private readonly Channel<CompactionWorkItem> _compactionQueue;
    private readonly CancellationTokenSource _compactionCts = new();
    private readonly SemaphoreSlim _compactionSlots = new(CompactionConcurrency, CompactionConcurrency);
    private readonly Lock _lifecycleLock = new();
    private readonly Task[] _workers;
    private Task _massCompaction = Task.CompletedTask;
    private int _disposeState;
    private int _massCompactState;
    private int _resourceDisposeState;
    private string _progress = string.Empty;

    public FileCompactor(
        ILogger<FileCompactor> logger,
        ICompactorContext context,
        ICompactionExecutor compactionExecutor,
        IPlatformFileSystem fileSystem)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _compactionExecutor = compactionExecutor ?? throw new ArgumentNullException(nameof(compactionExecutor));
        _fileSystem = fileSystem;
        _wofEngine = new WofCompactionEngine(logger, context.IsWine, fileSystem);
        _compactionQueue = Channel.CreateUnbounded<CompactionWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });
        _workers = Enumerable.Range(0, CompactionConcurrency)
            .Select(_ => Task.Run(() => ProcessQueueAsync(_compactionCts.Token)))
            .ToArray();

        _logger.LogInformation("File Compactor started");
    }

    public event Action<string, long, long>? FileSizeOnDiskChanged;

    public bool MassCompactRunning => Volatile.Read(ref _massCompactState) != 0;
    public string Progress => Volatile.Read(ref _progress);

    public void CompactStorage(bool compress)
    {
        if (!TryBeginMassCompaction(out TaskCompletionSource completion))
            return;

        try
        {
            string folder = _context.CacheFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                _logger.LogWarning("File compactor could not find the cache folder: {folder}", folder);
                SetProgress("0/0");
                return;
            }

            string[] files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToArray();
            int total = files.Length;
            int done = 0;
            SetProgress($"0/{total}");

            foreach (string file in files)
            {
                _compactionCts.Token.ThrowIfCancellationRequested();
                _compactionSlots.Wait(_compactionCts.Token);

                var workItem = new CompactionWorkItem(file);
                if (!_pendingCompactions.TryAdd(file, workItem))
                {
                    _compactionSlots.Release();
                    SetProgress($"{++done}/{total}");
                    continue;
                }

                try
                {
                    if (compress)
                    {
                        if (_context.UseCompactor)
                            ExecuteCompactionAsync(file, _compactionCts.Token).AsTask().GetAwaiter().GetResult();
                    }
                    else
                    {
                        ExecuteDecompaction(file, _compactionCts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error processing file: {file}", file);
                }
                finally
                {
                    SetProgress($"{++done}/{total}");
                    CompleteWorkItem(file, workItem);
                    _compactionSlots.Release();
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Mass compaction was cancelled during shutdown");
        }
        finally
        {
            SetProgress(string.Empty);
            completion.TrySetResult();
            Volatile.Write(ref _massCompactState, 0);
        }
    }

    public async Task CompactWrittenFileAsync(string filePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await EnqueueCompaction(filePath, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    public long GetFileSizeOnDisk(FileInfo fileInfo) => _wofEngine.GetFileSizeOnDisk(fileInfo);

    private Task EnqueueCompaction(string filePath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !_context.UseCompactor || _context.IsWine || !OperatingSystem.IsWindows())
            return Task.CompletedTask;

        var file = new FileInfo(filePath);
        if (!file.Exists || file.Length < WofCompactionEngine.MinimumFileSize)
            return Task.CompletedTask;

        FilesystemType fileSystem = _fileSystem.GetFilesystemType(filePath);
        if (fileSystem != FilesystemType.NTFS)
        {
            _logger.LogTrace("Skip enqueue for unsupported file system {fs}: {file}", fileSystem, filePath);
            return Task.CompletedTask;
        }

        var workItem = new CompactionWorkItem(filePath);
        CompactionWorkItem pending = _pendingCompactions.GetOrAdd(filePath, workItem);
        if (!ReferenceEquals(pending, workItem))
            return pending.Completion.Task;

        if (_compactionQueue.Writer.TryWrite(workItem))
            return AwaitCompactionAsync(workItem, token);

        CompleteWorkItem(filePath, workItem);
        _logger.LogTrace("Skip enqueue because the compaction queue is closed: {file}", filePath);
        return workItem.Completion.Task;
    }

    private async Task AwaitCompactionAsync(CompactionWorkItem workItem, CancellationToken token)
    {
        using var registration = token.Register(() =>
        {
            if (workItem.TryCancelQueued())
                CancelWorkItem(workItem.FilePath, workItem, token);
        });
        
        await workItem.Completion.Task.ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync(CancellationToken token)
    {
        try
        {
            await foreach (CompactionWorkItem workItem in _compactionQueue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    await _compactionSlots.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (workItem.TryStart() && _context.UseCompactor && File.Exists(workItem.FilePath))
                            await ExecuteCompactionAsync(workItem.FilePath, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _compactionSlots.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    CancelWorkItem(workItem.FilePath, workItem, token);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error compacting file {file}", workItem.FilePath);
                    FailWorkItem(workItem.FilePath, workItem, ex);
                }
                finally
                {
                    CompleteWorkItem(workItem.FilePath, workItem);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown requested
        }
    }

    private async ValueTask<FileCompactionResult> ExecuteCompactionAsync(string filePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using IAsyncDisposable? mutationLease = await AcquireMutationLeaseForPathAsync(filePath, token).ConfigureAwait(false);
        FileCompactionResult result = await _compactionExecutor.CompactAsync(filePath, token).ConfigureAwait(false);
        NotifySizeChange(filePath, result);
        return result;
    }

    private void ExecuteDecompaction(string filePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IAsyncDisposable? mutationLease = AcquireMutationLeaseForPathAsync(filePath, token).AsTask().GetAwaiter().GetResult();
        try
        {
            FileCompactionResult result = _wofEngine.Decompact(filePath);
            NotifySizeChange(filePath, result);
        }
        finally
        {
            ReleaseMutationLease(mutationLease);
        }
    }

    private void SetProgress(string progress) => Volatile.Write(ref _progress, progress);

    private void NotifySizeChange(string filePath, FileCompactionResult result)
    {
        if (!result.SizeChanged)
            return;

        try
        {
            FileSizeOnDiskChanged?.Invoke(filePath, result.OldSizeOnDisk, result.NewSizeOnDisk);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying on disk size change for {file}", filePath);
        }
    }

    private void CompleteWorkItem(string filePath, CompactionWorkItem workItem)
    {
        if (_pendingCompactions.TryRemove(new KeyValuePair<string, CompactionWorkItem>(filePath, workItem)))
            workItem.Completion.TrySetResult();
    }

    private void CancelWorkItem(string filePath, CompactionWorkItem workItem, CancellationToken token)
    {
        if (_pendingCompactions.TryRemove(new KeyValuePair<string, CompactionWorkItem>(filePath, workItem)))
            workItem.Completion.TrySetCanceled(token);
    }

    private void FailWorkItem(string filePath, CompactionWorkItem workItem, Exception exception)
    {
        if (_pendingCompactions.TryRemove(new KeyValuePair<string, CompactionWorkItem>(filePath, workItem)))
            workItem.Completion.TrySetException(exception);
    }

    private ValueTask<IAsyncDisposable?> AcquireMutationLeaseForPathAsync(string filePath, CancellationToken token)
    {
        IAssetMutationLeaseCoordinator? coordinator = _context.MutationLeaseCoordinator;
        if (coordinator is null || !TryExtractAssetKey(filePath, out string hash, out string extension))
            return ValueTask.FromResult<IAsyncDisposable?>(null);

        return coordinator.AcquireMutationLeaseAsync(hash, extension, token);
    }

    private static void ReleaseMutationLease(IAsyncDisposable? lease)
    {
        lease?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static bool TryExtractAssetKey(string filePath, out string hash, out string extension)
    {
        hash = Path.GetFileNameWithoutExtension(filePath);
        extension = Path.GetExtension(filePath).TrimStart('.');
        return hash.Length is Sha1HashStringLength or Blake3HashStringLength
            && extension.Length > 0
            && IsHexString(hash);
    }

    private static bool IsHexString(string value)
    {
        foreach (char character in value)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f') and not (>= 'A' and <= 'F'))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        Task massCompaction;
        lock (_lifecycleLock)
        {
            if (_disposeState != 0)
                return;

            Volatile.Write(ref _disposeState, 1);
            massCompaction = _massCompaction;
        }

        _compactionQueue.Writer.TryComplete();
        _compactionCts.Cancel();

        Task shutdown = Task.WhenAll(_workers.Append(massCompaction));
        bool stopped = false;
        try
        {
            stopped = shutdown.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // shutdown cleanup is best effort
        }

        foreach (CompactionWorkItem workItem in _pendingCompactions.Values)
            workItem.Completion.TrySetCanceled(_compactionCts.Token);

        _pendingCompactions.Clear();
        if (stopped)
        {
            DisposeWorkerResources();
        }
        else
        {
            _ = shutdown.ContinueWith(
                static (_, state) => ((FileCompactor)state!).DisposeWorkerResources(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        GC.SuppressFinalize(this);
    }

    private bool TryBeginMassCompaction(out TaskCompletionSource completion)
    {
        lock (_lifecycleLock)
        {
            if (_disposeState != 0 || _massCompactState != 0)
            {
                completion = null!;
                return false;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _massCompaction = completion.Task;
            Volatile.Write(ref _massCompactState, 1);
            return true;
        }
    }

    private void DisposeWorkerResources()
    {
        if (Interlocked.Exchange(ref _resourceDisposeState, 1) != 0)
            return;

        _compactionSlots.Dispose();
        _compactionCts.Dispose();
    }
}
