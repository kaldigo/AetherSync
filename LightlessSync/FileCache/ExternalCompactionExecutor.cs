using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LightlessSync.FileCache;

internal sealed class ExternalCompactionExecutor : ICompactionExecutor, IDisposable
{
    private static readonly TimeSpan _disposeConnectTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Encoding _pipeEncoding = new UTF8Encoding(false);
    private static readonly TimeSpan _workerConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _workerResponseTimeout = TimeSpan.FromMinutes(5);

    private readonly ILogger<ExternalCompactionExecutor> _logger;
    private readonly ICompactorContext _context;
    private readonly string _pipeName;
    private Process? _workerProcess;
    private int _disposeState;
    private int _missingWorkerLogged;
    private readonly Lock _sync = new();

    public ExternalCompactionExecutor(ILogger<ExternalCompactionExecutor> logger, ICompactorContext context)
    {
        _logger = logger;
        _context = context;
        _pipeName = $"LightlessCompactor-v2-{Environment.ProcessId}";
    }

    public FileCompactionResult Compact(string filePath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new FileCompactionResult(FileCompactionStatus.Missing);

        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeState) != 0)
            return FileCompactionResult.Unavailable;

        try
        {
            if (!EnsureWorkerRunning(token))
                return FileCompactionResult.Unavailable;

            var request = new CompactionWorkerRequest
            {
                Command = CompactionWorkerCommand.Compact,
                Path = filePath
            };

            return SendRequest(request, token, out CompactionWorkerResponse? response) && response?.Success == true
                ? response.Result
                : FileCompactionResult.Unavailable;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "External compactor failed for {file}", filePath);
            return FileCompactionResult.Unavailable;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        Process? workerProcess;
        lock (_sync)
        {
            workerProcess = _workerProcess;
            _workerProcess = null;
        }

        if (workerProcess is null)
            return;

        _logger.LogTrace("Disposing ExternalCompactionExecutor");

        try
        {
            TrySendShutdownRequest();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "External compactor shutdown request failed during dispose.");
        }

        TryKill(workerProcess);
        workerProcess.Dispose();
    }

    private bool EnsureWorkerRunning(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeState) != 0)
            return false;

        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposeState) != 0)
                return false;

            if (_workerProcess is { HasExited: false })
                return true;

            _workerProcess?.Dispose();
            _workerProcess = null;

            string workerPath = ResolveWorkerPath();
            if (!File.Exists(workerPath))
            {
                if (Interlocked.Exchange(ref _missingWorkerLogged, 1) == 0)
                    _logger.LogWarning("Compactor worker was not found at {path}; using in-process compaction", workerPath);
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = workerPath,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--pipe");
            startInfo.ArgumentList.Add(_pipeName);
            startInfo.ArgumentList.Add("--parent");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            if (_context.IsWine)
                startInfo.ArgumentList.Add("--wine");

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                return false;

            TrySetLowPriority(process);
            _ = DrainAsync(process.StandardOutput, "stdout");
            _ = DrainAsync(process.StandardError, "stderr");

            _workerProcess = process;
            _logger.LogDebug("Started compactor worker from {path}", workerPath);
            return true;
        }
    }

    private bool SendRequest(
        CompactionWorkerRequest request,
        CancellationToken token,
        out CompactionWorkerResponse? response)
    {
        response = null;
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            pipe.ConnectAsync((int)_workerConnectTimeout.TotalMilliseconds, token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Compactor pipe connection failed.");
            return false;
        }

        using var writer = new StreamWriter(pipe, _pipeEncoding, leaveOpen: true);
        string payload = JsonSerializer.Serialize(request);
        writer.WriteLineAsync(payload.AsMemory(), token).GetAwaiter().GetResult();
        writer.FlushAsync(token).GetAwaiter().GetResult();

        using var reader = new StreamReader(pipe, _pipeEncoding, leaveOpen: true);
        using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        responseTimeout.CancelAfter(_workerResponseTimeout);

        string? line;
        try
        {
            line = reader.ReadLineAsync(responseTimeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning("Compactor pipe timed out waiting for response.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(line))
            return false;

        try
        {
            response = JsonSerializer.Deserialize<CompactionWorkerResponse>(line);
            return response is not null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse compactor response.");
            return false;
        }
    }

    private void TrySendShutdownRequest()
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.Asynchronous);

        try
        {
            pipe.Connect((int)_disposeConnectTimeout.TotalMilliseconds);
        }
        catch
        {
            return;
        }

        using var writer = new StreamWriter(pipe, _pipeEncoding, leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(new CompactionWorkerRequest
        {
            Command = CompactionWorkerCommand.Shutdown
        }));
        writer.Flush();
    }

    private string ResolveWorkerPath()
    {
        string exeName = OperatingSystem.IsWindows() || _context.IsWine
            ? "LightlessCompactorWorker.exe"
            : "LightlessCompactorWorker";
        return Path.Combine(_context.InstallationDirectory, exeName);
    }

    private static void TrySetLowPriority(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // ignore
        }
    }

    private async Task DrainAsync(StreamReader reader, string label)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("Compactor {label}: {line}", label, line);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // ignore
        }
    }

}
