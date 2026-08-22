namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Creates cleanup runners for players and owned objects. Player cleanup
/// includes Penumbra; owned-object cleanup only restores plugin state.
/// </summary>
internal sealed class PairIntegrationCleanupFactory
{
    private readonly IPluginStateCleanup[] _pluginRestorers;
    private readonly PenumbraIntegration _penumbra;

    public PairIntegrationCleanupFactory(IntegrationRegistry registry) : this(registry.Penumbra,
        registry.PluginStateCleanups)
    {
    }

    internal PairIntegrationCleanupFactory(PenumbraIntegration penumbra,
        IEnumerable<IPluginStateCleanup> pluginRestorers)
    {
        _penumbra = penumbra;
        _pluginRestorers = pluginRestorers.ToArray();
    }

    public PairIntegrationCleanupRunner CreatePlayerRunner()
    {
        return new PairIntegrationCleanupRunner(_penumbra, _pluginRestorers);
    }

    public PairIntegrationCleanupRunner CreateOwnedObjectRunner()
    {
        return new PairIntegrationCleanupRunner(null, _pluginRestorers);
    }
}
