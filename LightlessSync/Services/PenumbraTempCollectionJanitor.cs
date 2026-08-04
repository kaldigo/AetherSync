using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using System.Diagnostics;

namespace LightlessSync.Services;

public sealed class PenumbraTempCollectionJanitor : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly IpcManager _ipc;
    private readonly TempCollectionConfigService _config;
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Lock _stateLock = new();
    private readonly HashSet<Guid> _activeCollections = [];
    private Task? _cleanupTask;
    private readonly int _hostProcessId = Environment.ProcessId;
    private readonly DateTime _hostProcessStartedAtUtc = GetHostProcessStartedAtUtc();
    private int _cleanupStarted;
    private const int CleanupBatchSize = 5;
    private static readonly TimeSpan ProcessStartTimeTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StartupPruneDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupDelay = TimeSpan.FromHours(12);
    private static readonly TimeSpan IpcRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupBatchDelay = TimeSpan.FromSeconds(2);

    public PenumbraTempCollectionJanitor(
        ILogger<PenumbraTempCollectionJanitor> logger,
        LightlessMediator mediator,
        IpcManager ipc,
        TempCollectionConfigService config) : base(logger, mediator)
    {
        _ipc = ipc;
        _config = config;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        StartCleanupLoop();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => StopCleanupAsync(cancellationToken);

    private async Task StopCleanupAsync(CancellationToken cancellationToken)
    {
        TouchActiveCurrentProcessEntries();
        await _cleanupCts.CancelAsync().ConfigureAwait(false);
        if (_cleanupTask is not null)
        {
            await _cleanupTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Register(Guid id)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Add(id);

            var changed = false;
            var config = _config.Current;
            var entries = EnsureEntriesList(config, ref changed);

            var now = DateTime.UtcNow;
            var existing = entries.FirstOrDefault(entry => entry.Id == id);
            if (existing is null)
            {
                entries.Add(new OrphanableTempCollectionEntry
                {
                    Id = id,
                    RegisteredAtUtc = now,
                    LastSeenAtUtc = now,
                    HostProcessId = _hostProcessId,
                    HostProcessStartedAtUtc = _hostProcessStartedAtUtc
                });
                changed = true;
            }
            else
            {
                changed |= MarkEntryCurrent(existing, now, refreshRegisteredAt: true);
            }

            if (changed)
            {
                _config.Save();
            }
        }
    }

    public void Unregister(Guid id)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Remove(id);

            var changed = false;
            var config = _config.Current;
            var entries = EnsureEntriesList(config, ref changed);
            changed |= RemoveEntry(entries, id) > 0;
            if (changed)
            {
                _config.Save();
            }
        }
    }

    public void MarkInactive(Guid id)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Remove(id);
        }
    }

    private void StartCleanupLoop()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) == 1)
            return;

        _cleanupTask = RunCleanupLoopAsync(_cleanupCts.Token);
    }

    private async Task RunCleanupLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(StartupPruneDelay, token).ConfigureAwait(false);
            PrunePreviousHostEntries();

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(CleanupDelay, token).ConfigureAwait(false);
                await RunPeriodicCleanupAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error cleaning orphaned temp collections");
        }
    }

    private async Task RunPeriodicCleanupAsync(CancellationToken token)
    {
        List<Guid> expired = PrepareExpiredSameProcessEntries();
        if (expired.Count == 0)
            return;

        await WaitForPenumbraAsync(token).ConfigureAwait(false);
        await CleanupExpiredSameProcessEntriesAsync(expired, token).ConfigureAwait(false);
    }

    private async Task WaitForPenumbraAsync(CancellationToken token)
    {
        while (!_ipc.Penumbra.APIAvailable)
        {
            await Task.Delay(IpcRetryDelay, token).ConfigureAwait(false);
        }
    }

    private void PrunePreviousHostEntries()
    {
        lock (_stateLock)
        {
            var config = _config.Current;
            var changed = false;
            var entries = EnsureEntriesList(config, ref changed);
            if (entries.Count == 0)
            {
                if (changed)
                {
                    _config.Save();
                }
                return;
            }

            changed |= EnsureEntryTimes(entries, DateTime.UtcNow);
            changed |= RemovePreviousHostEntries(entries);

            if (changed)
            {
                _config.Save();
            }
        }
    }

    private List<Guid> PrepareExpiredSameProcessEntries()
    {
        lock (_stateLock)
        {
            var config = _config.Current;
            var changed = false;
            var entries = EnsureEntriesList(config, ref changed);
            if (entries.Count == 0)
            {
                if (changed)
                {
                    _config.Save();
                }
                return [];
            }

            var now = DateTime.UtcNow;
            changed |= EnsureEntryTimes(entries, now);
            changed |= RemovePreviousHostEntries(entries);

            var activeCollections = _activeCollections.ToHashSet();
            var cutoff = now - CleanupDelay;
            var expired = entries
                .Where(entry => entry.Id != Guid.Empty
                    && !activeCollections.Contains(entry.Id)
                    && entry.LastSeenAtUtc != DateTime.MinValue
                    && ToUtc(entry.LastSeenAtUtc) <= cutoff)
                .Select(entry => entry.Id)
                .Distinct()
                .ToList();

            if (changed)
            {
                _config.Save();
            }

            return expired;
        }
    }

    private async Task CleanupExpiredSameProcessEntriesAsync(IReadOnlyList<Guid> expired, CancellationToken token)
    {
        var appId = Guid.NewGuid();
        Logger.LogInformation("Cleaning up {count} same process orphaned Lightless temp collections older than {delay}", expired.Count, CleanupDelay);

        List<Guid> removedIds = [];
        foreach (var id in expired)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            if (IsActiveCollection(id))
            {
                continue;
            }

            try
            {
                PenumbraApiEc? result = await _ipc.Penumbra.RemoveTemporaryCollectionAsync(Logger, appId, id).ConfigureAwait(false);
                if (result is not (PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing))
                {
                    Logger.LogDebug("Keeping orphaned temp collection {id} after cleanup returned {result}", id, result);
                    continue;
                }

                removedIds.Add(id);
                if (removedIds.Count % CleanupBatchSize == 0)
                {
                    try
                    {
                        await Task.Delay(CleanupBatchDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed removing orphaned temp collection {id}", id);
            }
        }

        if (removedIds.Count == 0)
        {
            return;
        }

        lock (_stateLock)
        {
            var config = _config.Current;
            var changed = false;
            var removedFromConfig = 0;
            var entries = EnsureEntriesList(config, ref changed);
            foreach (var id in removedIds)
            {
                if (_activeCollections.Contains(id))
                {
                    continue;
                }

                removedFromConfig += RemoveEntry(entries, id);
            }

            if (changed || removedFromConfig > 0)
            {
                _config.Save();
            }
        }
    }

    private bool RemovePreviousHostEntries(List<OrphanableTempCollectionEntry> entries)
    {
        var previousHostEntries = entries
            .Where(IsPreviousHostEntry)
            .Select(entry => entry.Id)
            .Distinct()
            .ToList();
        if (previousHostEntries.Count == 0)
        {
            return false;
        }

        Logger.LogInformation("Dropping {count} stale Lightless temp collection records from a previous game process", previousHostEntries.Count);
        foreach (var id in previousHostEntries)
        {
            RemoveEntry(entries, id);
        }

        return true;
    }

    private bool IsPreviousHostEntry(OrphanableTempCollectionEntry entry)
    {
        if (entry.HostProcessStartedAtUtc != DateTime.MinValue)
        {
            return entry.HostProcessId != _hostProcessId
                || !IsSameProcessStart(entry.HostProcessStartedAtUtc, _hostProcessStartedAtUtc);
        }

        return entry.RegisteredAtUtc != DateTime.MinValue
            && ToUtc(entry.RegisteredAtUtc) < _hostProcessStartedAtUtc - ProcessStartTimeTolerance;
    }

    private bool IsActiveCollection(Guid id)
    {
        lock (_stateLock)
        {
            return _activeCollections.Contains(id);
        }
    }

    private static bool IsSameProcessStart(DateTime left, DateTime right)
        => (ToUtc(left) - ToUtc(right)).Duration() <= ProcessStartTimeTolerance;

    private static DateTime ToUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    private static DateTime GetHostProcessStartedAtUtc()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        StopCleanupAsync(CancellationToken.None).GetAwaiter().GetResult();
        _cleanupCts.Dispose();
        base.Dispose(disposing);
    }

    private static int RemoveEntry(List<OrphanableTempCollectionEntry> entries, Guid id)
    {
        var removed = 0;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry is null)
            {
                entries.RemoveAt(i);
                removed++;
                continue;
            }

            if (entry.Id != id)
            {
                continue;
            }

            entries.RemoveAt(i);
            removed++;
        }

        return removed;
    }

    private void TouchActiveCurrentProcessEntries()
    {
        lock (_stateLock)
        {
            if (_activeCollections.Count == 0)
            {
                return;
            }

            var changed = false;
            var now = DateTime.UtcNow;
            var config = _config.Current;
            var entries = EnsureEntriesList(config, ref changed);
            foreach (var entry in entries)
            {
                if (entry is not null && _activeCollections.Contains(entry.Id))
                {
                    changed |= MarkEntryCurrent(entry, now, refreshRegisteredAt: false);
                }
            }

            if (changed)
            {
                _config.Save();
            }
        }
    }

    private bool MarkEntryCurrent(OrphanableTempCollectionEntry entry, DateTime now, bool refreshRegisteredAt)
    {
        var changed = false;
        if ((refreshRegisteredAt || entry.RegisteredAtUtc == DateTime.MinValue) && entry.RegisteredAtUtc != now)
        {
            entry.RegisteredAtUtc = now;
            changed = true;
        }

        if (entry.LastSeenAtUtc != now)
        {
            entry.LastSeenAtUtc = now;
            changed = true;
        }

        if (entry.HostProcessId != _hostProcessId)
        {
            entry.HostProcessId = _hostProcessId;
            changed = true;
        }

        if (!IsSameProcessStart(entry.HostProcessStartedAtUtc, _hostProcessStartedAtUtc))
        {
            entry.HostProcessStartedAtUtc = _hostProcessStartedAtUtc;
            changed = true;
        }

        return changed;
    }

    private static bool EnsureEntryTimes(List<OrphanableTempCollectionEntry> entries, DateTime now)
    {
        var changed = false;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry is null)
            {
                entries.RemoveAt(i);
                changed = true;
                continue;
            }

            if (entry.Id == Guid.Empty)
            {
                continue;
            }

            if (entry.RegisteredAtUtc == DateTime.MinValue)
            {
                entry.RegisteredAtUtc = now;
                changed = true;
            }

            if (entry.LastSeenAtUtc == DateTime.MinValue)
            {
                entry.LastSeenAtUtc = entry.RegisteredAtUtc != DateTime.MinValue
                    ? entry.RegisteredAtUtc
                    : now;
                changed = true;
            }
        }

        return changed;
    }

    private static List<OrphanableTempCollectionEntry> EnsureEntriesList(TempCollectionConfig config, ref bool changed)
    {
        var entries = config.OrphanableTempCollectionEntries;
        if (entries is null)
        {
            entries = [];
            config.OrphanableTempCollectionEntries = entries;
            changed = true;
            return entries;
        }

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry is null || entry.Id == Guid.Empty)
            {
                entries.RemoveAt(i);
                changed = true;
            }
        }

        return entries;
    }
}
