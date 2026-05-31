using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LightlessSync.Services;

public sealed class PerformanceCollectorService : IHostedService
{
    private const string _counterSplit = "=>";
    private static readonly TimeSpan SlowCounterLogThreshold = TimeSpan.FromMilliseconds(50);
    private readonly ILogger<PerformanceCollectorService> _logger;
    private readonly LightlessConfigService _lightlessConfigService;
    public ConcurrentDictionary<string, RollingList<(TimeOnly, long)>> PerformanceCounters { get; } = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _periodicLogPruneTaskCts = new();

    public PerformanceCollectorService(ILogger<PerformanceCollectorService> logger, LightlessConfigService lightlessConfigService)
    {
        _logger = logger;
        _lightlessConfigService = lightlessConfigService;
    }

    public T LogPerformance<T>(object sender, LightlessInterpolatedStringHandler counterName, Func<T> func, int maxEntries = 10000)
    {
        if (!_lightlessConfigService.Current.LogPerformance) return func.Invoke();

        var cn = BuildCounterName(sender, counterName);
        var list = GetCounterList(cn, maxEntries);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            return func.Invoke();
        }
        finally
        {
            stopwatch.Stop();
            RecordCounterElapsed(cn, list, stopwatch.Elapsed);
        }
    }

    public Task LogPerformanceAsync(object sender, LightlessInterpolatedStringHandler counterName, Func<Task> func, int maxEntries = 10000)
    {
        return LogPerformanceAsync(sender, counterName.BuildMessage(), func, maxEntries);
    }

    private async Task LogPerformanceAsync(object sender, string counterName, Func<Task> func, int maxEntries)
    {
        if (!_lightlessConfigService.Current.LogPerformance)
        {
            await func.Invoke().ConfigureAwait(false);
            return;
        }

        var cn = BuildCounterName(sender, counterName);
        var list = GetCounterList(cn, maxEntries);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await func.Invoke().ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            RecordCounterElapsed(cn, list, stopwatch.Elapsed);
        }
    }

    public Task<T> LogPerformanceAsync<T>(object sender, LightlessInterpolatedStringHandler counterName, Func<Task<T>> func, int maxEntries = 10000)
    {
        return LogPerformanceAsync(sender, counterName.BuildMessage(), func, maxEntries);
    }

    private async Task<T> LogPerformanceAsync<T>(object sender, string counterName, Func<Task<T>> func, int maxEntries)
    {
        if (!_lightlessConfigService.Current.LogPerformance)
            return await func.Invoke().ConfigureAwait(false);

        var cn = BuildCounterName(sender, counterName);
        var list = GetCounterList(cn, maxEntries);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await func.Invoke().ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            RecordCounterElapsed(cn, list, stopwatch.Elapsed);
        }
    }

    public void LogPerformance(object sender, LightlessInterpolatedStringHandler counterName, Action act, int maxEntries = 10000)
    {
        if (!_lightlessConfigService.Current.LogPerformance) { act.Invoke(); return; }

        var cn = BuildCounterName(sender, counterName);
        var list = GetCounterList(cn, maxEntries);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            act.Invoke();
        }
        finally
        {
            stopwatch.Stop();
            RecordCounterElapsed(cn, list, stopwatch.Elapsed);
        }
    }

    private static string BuildCounterName(object sender, LightlessInterpolatedStringHandler counterName)
    {
        var owner = sender.GetType().Name;
        var counter = counterName.BuildMessage();
        return string.Concat(owner, _counterSplit, counter);
    }

    private static string BuildCounterName(object sender, string counterName)
    {
        var owner = sender.GetType().Name;
        return string.Concat(owner, _counterSplit, counterName);
    }

    private RollingList<(TimeOnly, long)> GetCounterList(string cn, int maxEntries)
    {
        if (!PerformanceCounters.TryGetValue(cn, out var list))
            list = PerformanceCounters[cn] = new(maxEntries);

        return list;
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
        _ = Task.Run(PeriodicLogPrune, _periodicLogPruneTaskCts.Token);
        _logger.LogInformation("Started PerformanceCollectorService");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _periodicLogPruneTaskCts.Cancel();
        _periodicLogPruneTaskCts.Dispose();
        return Task.CompletedTask;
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

        var data = PerformanceCounters.ToList();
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

    private async Task PeriodicLogPrune()
    {
        while (!_periodicLogPruneTaskCts.Token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMinutes(10), _periodicLogPruneTaskCts.Token).ConfigureAwait(false);

            foreach (var entries in PerformanceCounters.ToList())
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
}
