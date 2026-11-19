using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.UI.ServerInfoBar;

internal sealed class ServerInfoBarService(IAddonLifecycle lifecycle, IFramework framework, IGameGui gameGui,
    IDtrBar bar, LightlessConfigService config, IEnumerable<IServerInfoBarEntry> entries, ILogger<ServerInfoBarService> logger)
    : IHostedService, IDisposable
{
    private const string AddonName = "_DTR";
    private readonly (IServerInfoBarEntry Entry, long RetryAfter)[] _entries = entries.Select(static entry => (entry, 0L)).ToArray();
    private readonly Lock _lock = new();
    private bool _running;
    private bool _entriesUsed;
    private Task? _stop;
    private string? _folder;
    private Task<bool>? _folderCheck;
    private long _nextFolderCheck;
    private bool _folderExists;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (!_running && _stop is null)
            {
                lifecycle.RegisterListener(AddonEvent.PostDraw, AddonName, OnDraw);
                _running = true;
            }
        }
        return Task.CompletedTask;
    }

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        lock (_lock)
        {
            if (!_running || !framework.IsInFrameworkUpdateThread || FrameworkUnloadUtility.IsUnloadActive(framework))
                return;

            var current = config.Current;
            bool? ready = null;
            long now = Environment.TickCount64;
            foreach (ref var slot in _entries.AsSpan())
            {
                var entry = slot.Entry;
                if (now < slot.RetryAfter)
                    continue;
                try
                {
                    if (entry.IsEnabled(current) && (ready ??= HasValidSetup(current, now)))
                    {
                        _entriesUsed = true;
                        entry.Update(bar, args.Addon, current);
                    }
                    else
                        entry.Hide(args.Addon);
                    slot.RetryAfter = 0;
                }
                catch (Exception ex)
                {
                    if (slot.RetryAfter == 0)
                        logger.LogWarning(ex, "Could not update server info bar entry {Title}", entry.Title);
                    slot.RetryAfter = now + 1000;
                }
            }
        }
    }

    private bool HasValidSetup(LightlessConfig current, long now)
    {
        if (current.SetupPending || !current.HasConfiguredStorage())
            return false;

        string path = current.CacheFolder;
        if (_folderCheck is { IsCompletedSuccessfully: true } completed)
        {
            _folderExists = completed.Result;
            _folderCheck = null;
            _nextFolderCheck = now + 1000;
        }
        bool sameFolder = string.Equals(path, _folder, StringComparison.Ordinal);
        if (_folderCheck is null && (!sameFolder || now >= _nextFolderCheck))
        {
            _folderExists &= sameFolder;
            _folder = path;
            _folderCheck = CheckFolderAsync(path);
        }
        return sameFolder && _folderExists;
    }

    private static Task<bool> CheckFolderAsync(string path) => Task.Run(() => Directory.Exists(path));

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_stop is not null)
                return _stop;
            if (!_running)
                return _stop = Task.CompletedTask;

            _running = false;
            lifecycle.UnregisterListener(AddonEvent.PostDraw, AddonName, OnDraw);
            return _stop = _entriesUsed ? ReleaseEntriesAsync(cancellationToken) : Task.CompletedTask;
        }
    }

    private async Task ReleaseEntriesAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!cancellationToken.IsCancellationRequested && !FrameworkUnloadUtility.IsUnloadActive(framework))
            {
                await FrameworkThreadUtility.TryRunAsync(framework, () =>
                {
                    if (framework.IsFrameworkUnloading)
                        return;
                    var addon = gameGui.GetAddonByName(AddonName);
                    CleanUpEntries(entry => entry.Hide(addon));
                }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || FrameworkUnloadUtility.IsUnloadActive(framework))
        {
            // The game can start exiting after the callback is queued.
        }
        finally
        {
            CleanUpEntries(static entry => entry.Remove());
        }
    }

    private void CleanUpEntries(Action<IServerInfoBarEntry> action)
    {
        foreach (var (entry, _) in _entries)
        {
            try
            {
                action(entry);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not clean up server info bar entry {Title}", entry.Title);
            }
        }
    }

    public void Dispose()
    {
        // Direct disposal must release managed entries without waiting for another game frame.
        _ = StopAsync(new CancellationToken(canceled: true));
    }
}
