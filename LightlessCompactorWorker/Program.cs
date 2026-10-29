using LightlessSync.FileCache;
using LightlessSync.Platform;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal sealed class WorkerOptions
{
    public string FilePath { get; init; } = string.Empty;
    public bool IsWine { get; init; }
    public LogLevel LogLevel { get; init; } = LogLevel.Information;
    public string PipeName { get; init; } = string.Empty;
    public int? ParentProcessId { get; init; }
}

internal static class Program
{
    private const int CompactionConcurrency = 2;
    private const int PipeListenerCount = CompactionConcurrency + 1;
    private static readonly Encoding _pipeEncoding = new UTF8Encoding(false);

    public static async Task<int> Main(string[] args)
    {
        WorkerOptions? options = ParseOptions(args, out string? error);
        if (options is null)
        {
            Console.Error.WriteLine(error ?? "Invalid arguments.");
            Console.Error.WriteLine("Usage: LightlessCompactorWorker --file <path> [--wine] [--verbose]");
            Console.Error.WriteLine("   or: LightlessCompactorWorker --pipe <name> [--wine] [--parent <pid>] [--verbose]");
            return 2;
        }

        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(options.LogLevel);
            builder.AddSimpleConsole(console =>
            {
                console.SingleLine = true;
                console.TimestampFormat = "HH:mm:ss.fff ";
            });
        });

        ILogger<WofCompactionEngine> logger = loggerFactory.CreateLogger<WofCompactionEngine>();
        var paths = new PlatformPaths(OSPlatform.Windows);
        var fileSystem = new PlatformFileSystem(paths, new UnixCommandRunner(paths));
        var engine = new WofCompactionEngine(logger, options.IsWine, fileSystem);

        TrySetLowPriority();

        if (!string.IsNullOrWhiteSpace(options.FilePath))
            return engine.Compact(options.FilePath).Succeeded ? 0 : 1;

        ILogger serverLogger = loggerFactory.CreateLogger("CompactorWorker");
        return await RunServerAsync(engine, options, serverLogger).ConfigureAwait(false);
    }

    private static async Task<int> RunServerAsync(
        WofCompactionEngine engine,
        WorkerOptions options,
        ILogger logger)
    {
        using var shutdown = new CancellationTokenSource();
        using var compactionSlots = new SemaphoreSlim(CompactionConcurrency, CompactionConcurrency);
        CancellationToken token = shutdown.Token;

        if (options.ParentProcessId.HasValue)
            _ = Task.Run(() => MonitorParent(options.ParentProcessId.Value, shutdown));

        logger.LogInformation("Compactor worker listening on pipe {pipe}", options.PipeName);

        try
        {
            Task[] listeners = Enumerable.Range(0, PipeListenerCount)
                .Select(_ => RunListenerAsync(options.PipeName, engine, compactionSlots, shutdown, logger))
                .ToArray();
            await Task.WhenAll(listeners).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutdown requested
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Compactor worker terminated unexpectedly");
            return 1;
        }

        return 0;
    }

    private static async Task RunListenerAsync(
        string pipeName,
        WofCompactionEngine engine,
        SemaphoreSlim compactionSlots,
        CancellationTokenSource shutdown,
        ILogger logger)
    {
        CancellationToken token = shutdown.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                await HandleClientAsync(server, engine, compactionSlots, shutdown).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Compactor pipe request failed");
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream pipe,
        WofCompactionEngine engine,
        SemaphoreSlim compactionSlots,
        CancellationTokenSource shutdown)
    {
        using var reader = new StreamReader(pipe, _pipeEncoding, leaveOpen: true);

        string? line = await reader.ReadLineAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
            return;

        CompactionWorkerRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CompactionWorkerRequest>(line);
        }
        catch
        {
            request = null;
        }

        CompactionWorkerResponse response;
        if (request is null)
        {
            response = new CompactionWorkerResponse { Error = "Invalid request" };
        }
        else if (request.Command == CompactionWorkerCommand.Shutdown)
        {
            shutdown.Cancel();
            return;
        }
        else if (request.Command == CompactionWorkerCommand.Compact)
        {
            if (string.IsNullOrWhiteSpace(request.Path))
            {
                response = new CompactionWorkerResponse { Error = "A file path is required" };
            }
            else
            {
                await compactionSlots.WaitAsync(shutdown.Token).ConfigureAwait(false);
                try
                {
                    response = new CompactionWorkerResponse
                    {
                        Success = true,
                        Result = engine.Compact(request.Path)
                    };
                }
                finally
                {
                    compactionSlots.Release();
                }
            }
        }
        else
        {
            response = new CompactionWorkerResponse { Error = "Unknown request" };
        }

        using var writer = new StreamWriter(pipe, _pipeEncoding, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(response)).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    private static void MonitorParent(int parentProcessId, CancellationTokenSource shutdown)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentProcessId);
            parent.WaitForExit();
        }
        catch
        {
            // parent missing
        }
        finally
        {
            shutdown.Cancel();
        }
    }

    private static WorkerOptions? ParseOptions(string[] args, out string? error)
    {
        string filePath = string.Empty;
        bool isWine = false;
        LogLevel logLevel = LogLevel.Information;
        string pipeName = string.Empty;
        int? parentProcessId = null;

        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--file" when index + 1 < args.Length:
                    filePath = args[++index];
                    break;
                case "--pipe" when index + 1 < args.Length:
                    pipeName = args[++index];
                    break;
                case "--parent" when index + 1 < args.Length:
                    if (!int.TryParse(args[++index], out int processId))
                    {
                        error = "Parent process ID must be an integer";
                        return null;
                    }

                    parentProcessId = processId;
                    break;
                case "--wine":
                    isWine = true;
                    break;
                case "--verbose":
                    logLevel = LogLevel.Trace;
                    break;
                default:
                    error = $"Invalid argument: {args[index]}";
                    return null;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath) == string.IsNullOrWhiteSpace(pipeName))
        {
            error = "Specify exactly one file or pipe name";
            return null;
        }

        error = null;
        return new WorkerOptions
        {
            FilePath = filePath,
            IsWine = isWine,
            LogLevel = logLevel,
            PipeName = pipeName,
            ParentProcessId = parentProcessId
        };
    }

    private static void TrySetLowPriority()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // priority adjustment is optional
        }
    }
}
