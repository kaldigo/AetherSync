using Dalamud.Plugin;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;

namespace LightlessSync.FileCache;

internal sealed class PluginCompactorContext : ICompactorContext
{
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly AssetReadinessService _assetReadinessService;
    private readonly string _installationDirectory;

    public PluginCompactorContext(
        LightlessConfigService configService,
        DalamudUtilService dalamudUtilService,
        AssetReadinessService assetReadinessService,
        IDalamudPluginInterface pluginInterface)
    {
        _configService = configService;
        _dalamudUtilService = dalamudUtilService;
        _assetReadinessService = assetReadinessService;
        _installationDirectory = pluginInterface.AssemblyLocation.DirectoryName
            ?? throw new InvalidOperationException("plugin assembly directory is unavailable");
    }

    public string InstallationDirectory => _installationDirectory;
    public bool UseCompactor => _configService.Current.UseCompactor;
    public string CacheFolder => _configService.Current.CacheFolder;
    public bool IsWine => _dalamudUtilService.IsWine;
    public IAssetMutationLeaseCoordinator? MutationLeaseCoordinator => _assetReadinessService;
}
