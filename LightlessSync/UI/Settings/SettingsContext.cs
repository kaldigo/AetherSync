using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.Services;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.UI.Settings;

public sealed class SettingsContext
{
    public required ILogger Logger { get; init; }
    public required LightlessMediator Mediator { get; init; }
    public required UiSharedService UiShared { get; init; }
    public required LightlessConfigService ConfigService { get; init; }
    public required UiThemeConfigService ThemeConfigService { get; init; }
    public required ApiController ApiController { get; init; }
    public required PairUiService PairUiService { get; init; }
    public required BlacklistService BlacklistService { get; init; }
    public required ServerConfigurationManager ServerConfigurationManager { get; init; }
    public required PlayerPerformanceConfigService PlayerPerformanceConfigService { get; init; }
    public required PairProcessingLimiter PairProcessingLimiter { get; init; }
    public required EventAggregator EventAggregator { get; init; }
    public required PerformanceCollectorService PerformanceCollector { get; init; }
    public required FileUploadManager FileTransferManager { get; init; }
    public required FileTransferOrchestrator FileTransferOrchestrator { get; init; }
    public required ShardHealthTracker ShardHealthTracker { get; init; }
    public required FileCacheManager FileCacheManager { get; init; }
    public required FileCompactor FileCompactor { get; init; }
    public required BtrfsCompressionManager BtrfsCompressionManager { get; init; }
    public required IpcManager IpcManager { get; init; }
    public required IDalamudPluginInterface PluginInterface { get; init; }
    public required CacheMonitor CacheMonitor { get; init; }
    public required DalamudUtilService DalamudUtilService { get; init; }
    public required HttpClient HttpClient { get; init; }
    public required NameplateService NameplateService { get; init; }
    public required ActorObjectService ActorObjectService { get; init; }
    public required OptimizationSettingsPanel OptimizationSettingsPanel { get; init; }
    public required ConcurrentDictionary<GameObjectHandler, IReadOnlyDictionary<string, FileDownloadStatus>> CurrentDownloads { get; init; }
    public CharacterData? LastCreatedCharacterData { get; set; } // For Debug
}
