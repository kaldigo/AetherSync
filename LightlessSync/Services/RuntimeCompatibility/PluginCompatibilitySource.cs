using Dalamud.Plugin;

namespace LightlessSync.Services.RuntimeCompatibility;

internal sealed class PluginCompatibilitySource : IRuntimeCompatibilitySource, IDisposable
{
    private readonly IDalamudPluginInterface        _pluginInterface;
    private readonly PluginCompatibilityDefinition  _definition;
    private readonly Lock                           _stateLock = new();

    private string? _blockReason;
    private int _disposed;

    internal PluginCompatibilitySource(
        IDalamudPluginInterface pluginInterface,
        PluginCompatibilityDefinition definition)
    {
        _pluginInterface = pluginInterface;
        _definition      = definition;
        _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        Refresh(notify: false);
    }

    public event Action<IRuntimeCompatibilitySource>? Changed;

    public string Id => _definition.Id;
    public string? BlockReason => Volatile.Read(ref _blockReason);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        Changed = null;
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs _)
        => Refresh(notify: true);

    private void Refresh(bool notify)
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var next = _pluginInterface.InstalledPlugins.Any(IsConflictingPlugin) ? _definition.Reason : null;
            if (string.Equals(_blockReason, next, StringComparison.Ordinal))
            {
                return;
            }

            Volatile.Write(ref _blockReason, next);
        }

        if (notify)
        {
            Changed?.Invoke(this);
        }
    }

    private bool IsConflictingPlugin(IExposedPlugin plugin)
    {
        if (!plugin.IsLoaded)
        {
            return false;
        }

        if (_definition.InternalNames.Contains(plugin.InternalName, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var repositoryUrl = plugin.Manifest.RepoUrl?.TrimEnd('/');
        return repositoryUrl is not null
            && _definition.RepositoryUrls.Contains(repositoryUrl, StringComparer.OrdinalIgnoreCase);
    }
}
