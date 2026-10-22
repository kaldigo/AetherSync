using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using System.Diagnostics;
using System.Threading.Channels;

namespace LightlessSync.Services;

public sealed class PenumbraTempCollectionJanitor : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly IpcManager _ipc;
    private readonly TempCollectionConfigService _config;
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Lock _stateLock = new();
    private readonly Lock _lifecycleLock = new();
    private readonly HashSet<Guid> _activeCollections = [];
    private readonly Dictionary<Guid, PairPenumbraSessionSnapshot> _inactiveCollections = [];
    private readonly SemaphoreSlim _cleanupLock = new(1, 1);
    private readonly Channel<byte> _inactiveCleanupSignal = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private Task? _cleanupTask;
    private Task? _stopTask;
    private readonly int _hostProcessId = Environment.ProcessId;
    private readonly DateTime _hostProcessStartedAtUtc = GetHostProcessStartedAtUtc();
    private int _cleanupStarted;
    private int _cleanupResourcesDisposed;
    private const int CleanupBatchSize = 5;
    private static readonly TimeSpan ProcessStartTimeTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StartupPruneDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupDelay = TimeSpan.FromHours(12);
    private static readonly TimeSpan InactiveCleanupRetryDelay = TimeSpan.FromSeconds(10);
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
        Task stopTask = EnsureCleanupStopped();
        await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task EnsureCleanupStopped()
    {
        lock (_lifecycleLock)
        {
            return _stopTask ??= StopCleanupCoreAsync(_cleanupTask);
        }
    }

    private async Task StopCleanupCoreAsync(Task? cleanupTask)
    {
        try
        {
            TouchActiveCurrentProcessEntries();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed updating active temp collection records during shutdown");
        }

        _inactiveCleanupSignal.Writer.TryComplete();
        await _cleanupCts.CancelAsync().ConfigureAwait(false);
        if (cleanupTask is not null)
        {
            await cleanupTask.ConfigureAwait(false);
        }
    }

    public void Register(Guid id)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Add(id);
            ReleaseInactiveCollection(id);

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

    private void ReleaseInactiveCollection(Guid id)
    {
        if (_inactiveCollections.Remove(id, out var collection))
        {
            collection.DisposeSources();
        }
    }

    public void Unregister(Guid id)
    {
        if (id == Guid.Empty) return;
        lock (_stateLock)
        {
            _activeCollections.Remove(id);
            ReleaseInactiveCollection(id);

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

    /// <summary>
    /// Takes ownership of a collection and its installed mod state until background deletion succeeds.
    /// Its saved record is kept for retries.
    /// </summary>
    internal void RelinquishCollectionForCleanupRetry(PairPenumbraSessionSnapshot collection)
    {
        var id = collection.CollectionId;
        if (id == Guid.Empty)
        {
            collection.DisposeSources();
            return;
        }

        lock (_stateLock)
        {
            if (Volatile.Read(ref _cleanupResourcesDisposed) != 0)
            {
                collection.DisposeSources();
                return;
            }

            _activeCollections.Remove(id);
            if (_inactiveCollections.TryGetValue(id, out var previous))
            {
                previous.DisposeSources(collection);
            }
            _inactiveCollections[id] = collection;
        }

        _inactiveCleanupSignal.Writer.TryWrite(0);
    }

    private void StartCleanupLoop()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) == 1)
            return;

        _cleanupTask = Task.WhenAll(
            RunPeriodicCleanupLoopAsync(_cleanupCts.Token),
            RunInactiveCleanupLoopAsync(_cleanupCts.Token));
    }

    private async Task RunPeriodicCleanupLoopAsync(CancellationToken token)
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

    private async Task RunInactiveCleanupLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await _inactiveCleanupSignal.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    return;
                }

                while (_inactiveCleanupSignal.Reader.TryRead(out _))
                {
                }

                await Task.Delay(InactiveCleanupRetryDelay, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    List<Guid> inactive = SnapshotInactiveCollections();
                    if (inactive.Count == 0)
                    {
                        break;
                    }

                    await WaitForPenumbraAsync(token).ConfigureAwait(false);
                    await RunCleanupPassAsync(inactive, token, "inactive").ConfigureAwait(false);
                    if (HasInactiveCollections())
                    {
                        await Task.Delay(InactiveCleanupRetryDelay, token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error cleaning inactive temp collections");
        }
    }

    private async Task RunPeriodicCleanupAsync(CancellationToken token)
    {
        var expired = PrepareEligibleCleanupRetries(DateTime.UtcNow);
        if (expired.Count == 0)
            return;

        await WaitForPenumbraAsync(token).ConfigureAwait(false);
        await RunCleanupPassAsync(expired, token, "orphaned").ConfigureAwait(false);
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

    internal IReadOnlyList<Guid> PrepareEligibleCleanupRetries(DateTime utcNow)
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

            var now = ToUtc(utcNow);
            changed |= EnsureEntryTimes(entries, now);
            changed |= RemovePreviousHostEntries(entries);

            var activeCollections = _activeCollections.ToHashSet();
            var cutoff = now - CleanupDelay;
            var eligible = entries
                .Where(entry => entry.Id != Guid.Empty &&
                                !activeCollections.Contains(entry.Id) &&
                                (_inactiveCollections.ContainsKey(entry.Id) ||
                                 (entry.LastSeenAtUtc != DateTime.MinValue && ToUtc(entry.LastSeenAtUtc) <= cutoff)))
                .Select(entry => entry.Id)
                .Distinct()
                .ToList();

            if (changed)
            {
                _config.Save();
            }

            return eligible;
        }
    }

    private async Task RunCleanupPassAsync(
        IReadOnlyList<Guid> collectionIds,
        CancellationToken token,
        string reason)
    {
        await _cleanupLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await CleanupCollectionsAsync(collectionIds, token, reason).ConfigureAwait(false);
        }
        finally
        {
            _cleanupLock.Release();
        }
    }

    private async Task CleanupCollectionsAsync(
        IReadOnlyList<Guid> collectionIds,
        CancellationToken token,
        string reason)
    {
        var appId = Guid.NewGuid();
        Logger.Log(
            string.Equals(reason, "inactive", StringComparison.Ordinal) ? LogLevel.Debug : LogLevel.Information,
            "Cleaning up {count} {reason} Lightless temp collections",
            collectionIds.Count,
            reason);

        List<Guid> removedIds = [];
        foreach (var id in collectionIds)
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
                // Orphan records survive a Lightless reload and identify collections
                // only by Penumbra's randomly generated GUID. This delete-only path
                // may therefore remove a collection from an older Penumbra session.
                // The checks above exclude collections owned by this Lightless run.
                var result = await _ipc.Penumbra.RemoveTemporaryCollectionAsync(Logger, appId, id).ConfigureAwait(false);
                if (result is not (PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing))
                {
                    Logger.LogDebug("Keeping {reason} temp collection {id} after cleanup returned {result}", reason, id, result);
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
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed removing {reason} temp collection {id}", reason, id);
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

                ReleaseInactiveCollection(id);
                removedFromConfig += RemoveEntry(entries, id);
            }

            if (changed || removedFromConfig > 0)
            {
                _config.Save();
            }
        }
    }

    private List<Guid> SnapshotInactiveCollections()
    {
        lock (_stateLock)
        {
            return _inactiveCollections.Keys
                .Where(id => !_activeCollections.Contains(id))
                .ToList();
        }
    }

    private bool HasInactiveCollections()
    {
        lock (_stateLock)
        {
            return _inactiveCollections.Count != 0;
        }
    }

    private bool RemovePreviousHostEntries(SnapshotList<OrphanableTempCollectionEntry> entries)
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

        Task stopTask = EnsureCleanupStopped();
        if (stopTask.IsCompleted)
        {
            DisposeCleanupResources();
        }
        else
        {
            _ = stopTask.ContinueWith(
                static (_, state) => ((PenumbraTempCollectionJanitor)state!).DisposeCleanupResources(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        base.Dispose(disposing);
    }

    private void DisposeCleanupResources()
    {
        if (Interlocked.Exchange(ref _cleanupResourcesDisposed, 1) != 0)
        {
            return;
        }

        lock (_stateLock)
        {
            foreach (PairPenumbraSessionSnapshot collection in _inactiveCollections.Values)
            {
                collection.DisposeSources();
            }
            _inactiveCollections.Clear();
        }

        _cleanupLock.Dispose();
        _cleanupCts.Dispose();
    }

    private static int RemoveEntry(SnapshotList<OrphanableTempCollectionEntry> entries, Guid id)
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

    private static bool EnsureEntryTimes(SnapshotList<OrphanableTempCollectionEntry> entries, DateTime now)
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

    private static SnapshotList<OrphanableTempCollectionEntry> EnsureEntriesList(TempCollectionConfig config, ref bool changed)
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
