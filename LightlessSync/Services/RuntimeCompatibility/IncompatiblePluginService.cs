using LightlessSync.API.Dto;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.RuntimeCompatibility;

public sealed class IncompatiblePluginService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly Lazy<ApiController>       _api;
    private readonly PluginCompatibilitySource _source;
    private int _connectionGeneration;
    private volatile IReadOnlyList<string> _currentNames = BuildBaselineNames();

    public IReadOnlyList<string> CurrentIncompatiblePluginNames => _currentNames;

    internal IncompatiblePluginService(
        ILogger<IncompatiblePluginService> logger,
        LightlessMediator mediator,
        Lazy<ApiController> api,
        PluginCompatibilitySource source)
        : base(logger, mediator)
    {
        _api    = api;
        _source = source;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Mediator.Subscribe<ConnectedMessage>(this, _ => RefreshForConnection());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => ResetToBaseline());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    private void RefreshForConnection()
    {
        var generation = Interlocked.Increment(ref _connectionGeneration);
        _ = RefreshFromServerAsync(generation);
    }

    private async Task RefreshFromServerAsync(int generation)
    {
        var api = _api.Value;
        if (!api.IsConnected)
        {
            return;
        }

        var nonce = IncompatiblePluginListVerifier.CreateNonce();

        SignedIncompatiblePluginListDto response;
        try
        {
            response = await api.GetIncompatiblePlugins(nonce).ConfigureAwait(false);
        }
        catch (Exception ex) when (!api.IsConnected)
        {
            Logger.LogDebug(ex, "Incompatible plugin refresh stopped because the connection closed.");
            return;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to fetch incompatible plugin definitions from server; keeping current definitions.");
            return;
        }

        if (Volatile.Read(ref _connectionGeneration) != generation || !api.IsConnected)
        {
            return;
        }

        if (!IncompatiblePluginListVerifier.Verify(response, nonce))
        {
            Logger.LogWarning("Incompatible plugin list failed signature verification; suspending syncing until a valid, signed list is received.");
            _source.SetVerificationFailure();
            return;
        }

        _currentNames = BuildNames(response.Plugins);
        _source.UpdateDefinitions(MergeWithBaseline(response.Plugins));
        Logger.LogInformation("Refreshed incompatible plugin definitions from server: {count} server entries merged onto baseline", response.Plugins.Count);
    }

    private void ResetToBaseline()
    {
        Interlocked.Increment(ref _connectionGeneration);
        _currentNames = BuildBaselineNames();
        _source.UpdateDefinitions(PluginCompatibilityDefinitions.Baseline);
    }

    private static IReadOnlyList<string> BuildBaselineNames()
        => PluginCompatibilityDefinitions.Baseline.Select(DefinitionDisplayName).ToList();

    private static IReadOnlyList<string> BuildNames(IReadOnlyList<IncompatiblePluginDto> serverEntries)
    {
        var names = new List<string>(PluginCompatibilityDefinitions.Baseline.Select(DefinitionDisplayName));

        foreach (var entry in serverEntries)
        {
            var name = FirstNonEmpty(entry.PluginName, entry.PluginInternalName, entry.RepositoryUrl);
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }

        return names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string DefinitionDisplayName(PluginCompatibilityDefinition definition)
        => definition.InternalNames.Count > 0 ? definition.InternalNames[0] : definition.Id;

    private static string FirstNonEmpty(params string[] values)
        => Array.Find(values, value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static IReadOnlyList<PluginCompatibilityDefinition> MergeWithBaseline(IReadOnlyList<IncompatiblePluginDto> serverEntries)
    {
        var merged = new List<PluginCompatibilityDefinition>(PluginCompatibilityDefinitions.Baseline);

        foreach (var entry in serverEntries)
        {
            string[] internalNames = string.IsNullOrWhiteSpace(entry.PluginInternalName)
                ? []
                : [entry.PluginInternalName];

            string[] repositoryUrls = string.IsNullOrWhiteSpace(entry.RepositoryUrl)
                ? []
                : [entry.RepositoryUrl.TrimEnd('/')];

            if (internalNames.Length == 0 && repositoryUrls.Length == 0)
            {
                continue;
            }

            var reason = string.IsNullOrWhiteSpace(entry.DescriptionOrReason)
                ? $"{entry.PluginName} is not compatible with syncing"
                : entry.DescriptionOrReason;

            var id = entry.Uuid != Guid.Empty
                ? entry.Uuid.ToString()
                : (string.IsNullOrWhiteSpace(entry.PluginInternalName) ? entry.RepositoryUrl : entry.PluginInternalName);

            merged.Add(new PluginCompatibilityDefinition(id, reason, internalNames, repositoryUrls));
        }

        return merged;
    }
}
