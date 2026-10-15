using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LightlessSync.FileCache;

internal sealed class ExternalCompactionExecutor : ICompactionExecutor, IDisposable
{
    private static readonly TimeSpan _disposeConnectTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Encoding _pipeEncoding = new UTF8Encoding(false);
    private static readonly TimeSpan _workerConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _workerExitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _workerResponseTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<ExternalCompactionExecutor> _logger;
    private readonly ICompactorContext _context;
    private readonly string _pipeName;
    private Process? _workerProcess;
    private int _disposeState;
    private int _unavailableState;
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
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _unavailableState) != 0)
            return FileCompactionResult.Unavailable;

        Process? workerProcess = null;
        try
        {
            if (!EnsureWorkerRunning(token, out workerProcess))
                return FileCompactionResult.Unavailable;

            var request = new CompactionWorkerRequest
            {
                Command = CompactionWorkerCommand.Compact,
                Path = filePath
            };

            if (!SendRequest(request, token, out CompactionWorkerResponse? response))
            {
                DisableWorker(workerProcess, filePath);
                return FileCompactionResult.Unavailable;
            }

            if (response?.Success == true)
                return response.Result;

            _logger.LogWarning("Compactor worker rejected {file}: {error}", filePath, response?.Error ?? "unknown error");
            return FileCompactionResult.Unavailable;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (workerProcess is not null)
                StopWorker(workerProcess);
            throw;
        }
        catch (Exception ex)
        {
            DisableWorker(workerProcess, filePath, ex);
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

        try
        {
            TerminateWorker(workerProcess);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "External compactor could not be terminated cleanly during dispose.");
        }
        finally
        {
            workerProcess.Dispose();
        }
    }

    private bool EnsureWorkerRunning(CancellationToken token, out Process? workerProcess)
    {
        workerProcess = null;
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _unavailableState) != 0)
            return false;

        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _unavailableState) != 0)
                return false;

            if (_workerProcess is { HasExited: false })
            {
                workerProcess = _workerProcess;
                return true;
            }

            _workerProcess?.Dispose();
            _workerProcess = null;

            string workerPath = ResolveWorkerPath();
            if (!File.Exists(workerPath))
            {
                Volatile.Write(ref _unavailableState, 1);
                _logger.LogWarning("Compactor worker was not found at {path}; new files will remain uncompressed", workerPath);
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = workerPath,
                WorkingDirectory = Path.GetDirectoryName(workerPath)!,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            ConfigureRuntimeEnvironment(startInfo);
            startInfo.ArgumentList.Add("--pipe");
            startInfo.ArgumentList.Add(_pipeName);
            startInfo.ArgumentList.Add("--parent");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            if (_context.IsWine)
                startInfo.ArgumentList.Add("--wine");

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                Volatile.Write(ref _unavailableState, 1);
                _logger.LogWarning("Compactor worker could not be started; new files will remain uncompressed");
                return false;
            }

            TrySetLowPriority(process);
            _ = DrainAsync(process.StandardOutput, "stdout");
            _ = DrainAsync(process.StandardError, "stderr");

            _workerProcess = process;
            workerProcess = process;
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

        using var reader = new StreamReader(pipe, _pipeEncoding, bufferSize: 128, leaveOpen: true);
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
        return Path.Combine(_context.InstallationDirectory, "CompactorWorker", exeName);
    }

    private static void ConfigureRuntimeEnvironment(ProcessStartInfo startInfo)
    {
        var runtimeDirectory = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        string? dotnetRoot = runtimeDirectory.Parent?.Parent?.Parent?.FullName;
        if (string.IsNullOrWhiteSpace(dotnetRoot)
            || !Directory.Exists(Path.Combine(dotnetRoot, "host", "fxr")))
        {
            return;
        }

        startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
        startInfo.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
        startInfo.Environment["DOTNET_ROLL_FORWARD_TO_PRERELEASE"] = "1";
    }

    private void DisableWorker(Process? workerProcess, string filePath, Exception? exception = null)
    {
        if (Interlocked.Exchange(ref _unavailableState, 1) != 0)
            return;

        if (workerProcess is not null)
            StopWorker(workerProcess);

        if (exception is null)
        {
            _logger.LogWarning(
                "Compactor worker did not become available for {file}; file compaction is disabled until Lightless restarts",
                filePath);
        }
        else
        {
            _logger.LogWarning(
                exception,
                "External compactor failed for {file}; file compaction is disabled until Lightless restarts",
                filePath);
        }
    }

    private void StopWorker(Process workerProcess)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_workerProcess, workerProcess))
                return;

            _workerProcess = null;
            try
            {
                TerminateWorker(workerProcess);
            }
            finally
            {
                workerProcess.Dispose();
            }
        }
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

    private static void TerminateWorker(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (!process.WaitForExit((int)_workerExitTimeout.TotalMilliseconds))
            throw new TimeoutException("The compactor worker did not terminate");
    }

}
