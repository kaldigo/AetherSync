using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace LightlessSync.Services;

public sealed class PerformanceCollectorService : IHostedService
{
    private const string _counterSplit = "=>";
    private static readonly TimeSpan SlowCounterLogThreshold = TimeSpan.FromMilliseconds(50);
    private readonly ILogger<PerformanceCollectorService> _logger;
    private readonly LightlessConfigService _lightlessConfigService;
    public ConcurrentDictionary<string, RollingList<(TimeOnly, long)>> PerformanceCounters { get; } = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _pruneCts = new();
    private Task? _pruneTask;

    public PerformanceCollectorService(ILogger<PerformanceCollectorService> logger, LightlessConfigService lightlessConfigService)
    {
        _logger = logger;
        _lightlessConfigService = lightlessConfigService;
    }

    internal bool IsLoggingEnabled => _lightlessConfigService.Current.LogPerformance;
    internal bool IsCollectionEnabled => IsLoggingEnabled || LightlessProfiler.IsActive;

    public T LogPerformance<T>(
        object sender,
        [InterpolatedStringHandlerArgument("")]
        LightlessInterpolatedStringHandler counterName,
        Func<T> func,
        int maxEntries = 10000)
    {
        if (!IsCollectionEnabled)
            return func.Invoke();

        return Measure(BuildCounterName(sender, counterName), maxEntries, func);
    }

    public Task LogPerformanceAsync(
        object sender,
        [InterpolatedStringHandlerArgument("")]
        LightlessInterpolatedStringHandler counterName,
        Func<Task> func,
        int maxEntries = 10000)
    {
        if (!IsCollectionEnabled)
            return func.Invoke();

        return MeasureAsync(BuildCounterName(sender, counterName), maxEntries, func);
    }

    public Task<T> LogPerformanceAsync<T>(
        object sender,
        [InterpolatedStringHandlerArgument("")]
        LightlessInterpolatedStringHandler counterName,
        Func<Task<T>> func,
        int maxEntries = 10000)
    {
        if (!IsCollectionEnabled)
            return func.Invoke();

        return MeasureAsync(BuildCounterName(sender, counterName), maxEntries, func);
    }

    public void LogPerformance(
        object sender,
        [InterpolatedStringHandlerArgument("")]
        LightlessInterpolatedStringHandler counterName,
        Action act,
        int maxEntries = 10000)
    {
        if (!IsCollectionEnabled) { act.Invoke(); return; }

        Measure(BuildCounterName(sender, counterName), maxEntries, act);
    }

    internal void LogPerformance(string counterName, Action act, int maxEntries = 10000)
    {
        if (!IsCollectionEnabled) { act.Invoke(); return; }

        Measure(counterName, maxEntries, act);
    }

    private T Measure<T>(string counterName, int maxEntries, Func<T> func)
    {
        if (!IsLoggingEnabled)
            return InvokeProfiled(counterName, func);

        var list = GetCounterList(counterName, maxEntries);
        var stopwatch = OperationTimingProfile.StartStopwatch();
        try
        {
            return InvokeProfiled(counterName, func);
        }
        finally
        {
            RecordCounterElapsed(counterName, list, stopwatch.Elapsed);
        }
    }

    private void Measure(string counterName, int maxEntries, Action act)
    {
        if (!IsLoggingEnabled)
        {
            InvokeProfiled(counterName, act);
            return;
        }

        var list = GetCounterList(counterName, maxEntries);
        var stopwatch = OperationTimingProfile.StartStopwatch();
        try
        {
            InvokeProfiled(counterName, act);
        }
        finally
        {
            RecordCounterElapsed(counterName, list, stopwatch.Elapsed);
        }
    }

    private async Task<T> MeasureAsync<T>(string counterName, int maxEntries, Func<Task<T>> func)
    {
        bool logResult = IsLoggingEnabled;
        var list = logResult ? GetCounterList(counterName, maxEntries) : null;
        var stopwatch = logResult ? OperationTimingProfile.StartStopwatch() : default;
        try
        {
            return await InvokeProfiled(counterName, func).ConfigureAwait(false);
        }
        finally
        {
            if (list is not null)
                RecordCounterElapsed(counterName, list, stopwatch.Elapsed);
        }
    }

    private async Task MeasureAsync(string counterName, int maxEntries, Func<Task> func)
    {
        bool logResult = IsLoggingEnabled;
        var list = logResult ? GetCounterList(counterName, maxEntries) : null;
        var stopwatch = logResult ? OperationTimingProfile.StartStopwatch() : default;
        try
        {
            await InvokeProfiled(counterName, func).ConfigureAwait(false);
        }
        finally
        {
            if (list is not null)
                RecordCounterElapsed(counterName, list, stopwatch.Elapsed);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T InvokeProfiled<T>(string counterName, Func<T> func)
    {
        using var profile = LightlessProfiler.Measure(counterName);
        return func.Invoke();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvokeProfiled(string counterName, Action act)
    {
        using var profile = LightlessProfiler.Measure(counterName);
        act.Invoke();
    }

    private static string BuildCounterName(object sender, LightlessInterpolatedStringHandler counterName)
    {
        var owner = sender.GetType().Name;
        var counter = counterName.BuildMessage();
        return string.Concat(owner, _counterSplit, counter);
    }

    internal static string BuildCounterName(object sender, string counterName)
    {
        var owner = sender.GetType().Name;
        return string.Concat(owner, _counterSplit, counterName);
    }

    private RollingList<(TimeOnly, long)> GetCounterList(string cn, int maxEntries)
    {
        return PerformanceCounters.GetOrAdd(cn, static (_, count) => new RollingList<(TimeOnly, long)>(count), maxEntries);
    }

    private void RecordCounterElapsed(string cn, RollingList<(TimeOnly, long)> list, TimeSpan elapsed)
    {
#if DEBUG
        if (elapsed > TimeSpan.FromMilliseconds(10))
            _logger.LogWarning(">10ms spike on {counterName}: {time}", cn, elapsed);
#endif
        if (elapsed >= SlowCounterLogThreshold)
        {
            _logger.LogDebug("Slow performance counter {counterName}: {elapsedMs:0.###}ms", cn, elapsed.TotalMilliseconds);
        }

        list.Add((TimeOnly.FromDateTime(DateTime.Now), elapsed.Ticks));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting PerformanceCollectorService");
        _pruneTask = RunPruneLoopAsync(_pruneCts.Token);
        _logger.LogInformation("Started PerformanceCollectorService");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _pruneCts.CancelAsync().ConfigureAwait(false);
        if (_pruneTask is not null)
        {
            await _pruneTask.ConfigureAwait(false);
        }

        _pruneCts.Dispose();
    }

    internal void PrintPerformanceStats(int limitBySeconds = 0)
    {
        if (!_lightlessConfigService.Current.LogPerformance)
        {
            _logger.LogWarning("Performance counters are disabled");
        }

        var text = GetPerformanceStatsText(limitBySeconds);
        _logger.LogInformation("{perf}", text);
    }

    internal string GetPerformanceStatsText(int limitBySeconds = 0)
    {
        StringBuilder sb = new();
        if (limitBySeconds > 0)
        {
            sb.AppendLine($"Performance Metrics over the past {limitBySeconds} seconds of each counter");
        }
        else
        {
            sb.AppendLine("Performance metrics over total lifetime of each counter");
        }

        var data = PerformanceCounters.Snapshot();
        if (data.Count == 0)
        {
            sb.AppendLine("No performance counters recorded.");
            return sb.ToString();
        }

        var longestCounterName = data.OrderByDescending(d => d.Key.Length).First().Key.Length + 2;
        sb.Append("-Last".PadRight(15, '-'));
        sb.Append('|');
        sb.Append("-Max".PadRight(15, '-'));
        sb.Append('|');
        sb.Append("-Average".PadRight(15, '-'));
        sb.Append('|');
        sb.Append("-Last Update".PadRight(15, '-'));
        sb.Append('|');
        sb.Append("-Entries".PadRight(10, '-'));
        sb.Append('|');
        sb.Append("-Counter Name".PadRight(longestCounterName, '-'));
        sb.AppendLine();

        var orderedData = data.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var previousCaller = SplitCounterKey(orderedData[0].Key).Owner;
        foreach (var entry in orderedData)
        {
            var newCaller = SplitCounterKey(entry.Key).Owner;
            if (!string.Equals(previousCaller, newCaller, StringComparison.Ordinal))
            {
                DrawSeparator(sb, longestCounterName);
            }

            var snapshot = entry.Value.Snapshot();
            var pastEntries = limitBySeconds > 0
                ? snapshot.Where(e => e.Item1.AddMinutes(limitBySeconds / 60.0d) >= TimeOnly.FromDateTime(DateTime.Now)).ToList()
                : snapshot;

            if (pastEntries.Any())
            {
                sb.Append((" " + TimeSpan.FromTicks(pastEntries.LastOrDefault() == default ? 0 : pastEntries[^1].Item2).TotalMilliseconds.ToString("0.00000", CultureInfo.InvariantCulture)).PadRight(15));
                sb.Append('|');
                sb.Append((" " + TimeSpan.FromTicks(pastEntries.Max(m => m.Item2)).TotalMilliseconds.ToString("0.00000", CultureInfo.InvariantCulture)).PadRight(15));
                sb.Append('|');
                sb.Append((" " + TimeSpan.FromTicks((long)pastEntries.Average(m => m.Item2)).TotalMilliseconds.ToString("0.00000", CultureInfo.InvariantCulture)).PadRight(15));
                sb.Append('|');
                sb.Append((" " + (pastEntries.LastOrDefault() == default ? "-" : pastEntries[^1].Item1.ToString("HH:mm:ss.ffff", CultureInfo.InvariantCulture))).PadRight(15, ' '));
                sb.Append('|');
                sb.Append((" " + pastEntries.Count).PadRight(10));
                sb.Append('|');
                sb.Append(' ').Append(entry.Key);
                sb.AppendLine();
            }

            previousCaller = newCaller;
        }

        DrawSeparator(sb, longestCounterName);
        return sb.ToString();
    }

    private static (string Owner, string Counter) SplitCounterKey(string cn)
    {
        var parts = cn.Split(_counterSplit, 2, StringSplitOptions.None);
        return (parts[0], parts.Length > 1 ? parts[1] : string.Empty);
    }

    private static void DrawSeparator(StringBuilder sb, int longestCounterName)
    {
        sb.Append("".PadRight(15, '-'));
        sb.Append('+');
        sb.Append("".PadRight(15, '-'));
        sb.Append('+');
        sb.Append("".PadRight(15, '-'));
        sb.Append('+');
        sb.Append("".PadRight(15, '-'));
        sb.Append('+');
        sb.Append("".PadRight(10, '-'));
        sb.Append('+');
        sb.Append("".PadRight(longestCounterName, '-'));
        sb.AppendLine();
    }

    private async Task RunPruneLoopAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(10), token).ConfigureAwait(false);

                foreach (var entries in PerformanceCounters.Snapshot())
                {
                    try
                    {
                        if (!entries.Value.TryGetLast(out var last))
                        {
                            continue;
                        }

                        if (last.Item1.AddMinutes(10) < TimeOnly.FromDateTime(DateTime.Now) && !PerformanceCounters.TryRemove(entries.Key, out _))
                        {
                            _logger.LogDebug("Could not remove performance counter {counter}", entries.Key);
                        }
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning(e, "Error removing performance counter {counter}", entries.Key);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}
