using Dalamud.Plugin;

namespace LightlessSync.Services.RuntimeCompatibility;

internal sealed class PluginCompatibilitySource : IRuntimeCompatibilitySource, IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Lock                    _stateLock = new();

    private const string VerificationFailureReason =
        "Could not verify the incompatible plugin list from the server (possible tampering)";

    private IReadOnlyList<PluginCompatibilityDefinition> _definitions;
    private string? _blockReason;
    private bool _verificationFailed;
    private int _disposed;

    internal PluginCompatibilitySource(IDalamudPluginInterface pluginInterface)
    {
        _pluginInterface = pluginInterface;
        _definitions     = PluginCompatibilityDefinitions.Baseline;
        _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        Refresh(notify: false);
    }

    public event Action<IRuntimeCompatibilitySource>? Changed;

    public string Id => "plugin-compatibility";
    public string? BlockReason => Volatile.Read(ref _blockReason);

    internal void UpdateDefinitions(IReadOnlyList<PluginCompatibilityDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _definitions = definitions;
            _verificationFailed = false;
        }

        Refresh(notify: true);
    }

    internal void SetVerificationFailure()
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _verificationFailed = true;
        }

        Refresh(notify: true);
    }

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

            var next = ResolveBlockReason();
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

    private string? ResolveBlockReason()
    {
        List<string>? reasons = null;

        if (_verificationFailed)
        {
            reasons = [VerificationFailureReason];
        }

        var installed = _pluginInterface.InstalledPlugins;

        foreach (var definition in _definitions)
        {
            if (!installed.Any(plugin => IsConflictingPlugin(plugin, definition)))
            {
                continue;
            }

            reasons ??= [];
            if (!reasons.Contains(definition.Reason, StringComparer.Ordinal))
            {
                reasons.Add(definition.Reason);
            }
        }

        return reasons is { Count: > 0 } ? string.Join("; ", reasons) : null;
    }

    private static bool IsConflictingPlugin(IExposedPlugin plugin, PluginCompatibilityDefinition definition)
    {
        if (!plugin.IsLoaded)
        {
            return false;
        }

        if (definition.InternalNames.Contains(plugin.InternalName, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var repositoryUrl = plugin.Manifest.RepoUrl?.TrimEnd('/');
        return repositoryUrl is not null
            && definition.RepositoryUrls.Contains(repositoryUrl, StringComparer.OrdinalIgnoreCase);
    }
}
