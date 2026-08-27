using Dalamud.Game.ClientState.Objects.Types;
using K4os.Compression.LZ4.Legacy;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using System.Collections.Concurrent;
using System.Text;

namespace LightlessSync.Services;

internal sealed partial class CharaDataManager : DisposableMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly CharaDataConfigService _configService;
    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly GposeActorService _gposeActors;
    private readonly CharaDataFileHandler _fileHandler;
    private readonly IpcManager _ipcManager;
    private readonly ConcurrentDictionary<string, CharaDataMetaInfoExtendedDto?> _metaInfoCache = [];
    private readonly List<CharaDataMetaInfoExtendedDto> _nearbyData = [];
    private readonly CharaDataNearbyManager _nearbyManager;
    private readonly CharaDataCharacterHandler _characterHandler;
    private readonly PairUiService _pairUiService;
    private readonly Dictionary<string, CharaDataFullExtendedDto> _ownCharaData = [];
    private readonly Dictionary<string, Task> _sharedMetaInfoTimeoutTasks = [];
    private readonly Dictionary<UserData, List<CharaDataMetaInfoExtendedDto>> _sharedWithYouData = [];
    private readonly Dictionary<string, CharaDataExtendedUpdateDto> _updateDtos = [];
    private CancellationTokenSource _applicationCts = new();
    private CancellationTokenSource _charaDataCreateCts = new();
    private CancellationTokenSource _connectCts = new();
    private CancellationTokenSource _getAllDataCts = new();
    private CancellationTokenSource _getSharedDataCts = new();
    private CancellationTokenSource _uploadCts = new();

    internal CharaDataManager(ILogger<CharaDataManager> logger, ApiController apiController,
        CharaDataFileHandler charaDataFileHandler,
        LightlessMediator lightlessMediator, IpcManager ipcManager, DalamudUtilService dalamudUtilService,
        GposeActorService gposeActors,
        ActorDrawReadinessService actorDrawReadiness,
        CharaDataConfigService charaDataConfigService, CharaDataNearbyManager charaDataNearbyManager,
        CharaDataCharacterHandler charaDataCharacterHandler, PairUiService pairUiService) : base(logger, lightlessMediator)
    {
        _apiController = apiController;
        _fileHandler = charaDataFileHandler;
        _ipcManager = ipcManager;
        _dalamudUtilService = dalamudUtilService;
        _gposeActors = gposeActors;
        _actorDrawReadiness = actorDrawReadiness;
        _configService = charaDataConfigService;
        _nearbyManager = charaDataNearbyManager;
        _characterHandler = charaDataCharacterHandler;
        _pairUiService = pairUiService;
        lightlessMediator.Subscribe<ConnectedMessage>(this, (msg) =>
        {
            _connectCts?.Cancel();
            _connectCts?.Dispose();
            _connectCts = new();
            _ownCharaData.Clear();
            _metaInfoCache.Clear();
            _sharedWithYouData.Clear();
            _updateDtos.Clear();
            Initialized = false;
            MaxCreatableCharaData = string.IsNullOrEmpty(msg.Connection.User.Alias)
                ? msg.Connection.ServerInfo.MaxCharaData
                : msg.Connection.ServerInfo.MaxCharaDataVanity;
            if (_configService.Current.DownloadMcdDataOnConnection)
            {
                var token = _connectCts.Token;
                _ = GetAllData(token);
                _ = GetAllSharedData(token);
            }
        });
        lightlessMediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            _connectCts.Cancel();
            _ownCharaData.Clear();
            _metaInfoCache.Clear();
            _sharedWithYouData.Clear();
            _updateDtos.Clear();
            Initialized = false;
        });
    }

    public Task? AttachingPoseTask { get; private set; }
    public Task? CharaUpdateTask { get; set; }
    public string DataApplicationProgress { get; private set; } = string.Empty;
    public Task? DataApplicationTask { get; private set; }
    public Task<(string Output, bool Success)>? DataCreationTask { get; private set; }
    public Task? DataGetTimeoutTask { get; private set; }
    public Task<(string Result, bool Success)>? DownloadMetaInfoTask { get; private set; }
    public Task<List<CharaDataFullExtendedDto>>? GetAllDataTask { get; private set; }
    public Task<List<CharaDataMetaInfoDto>>? GetSharedWithYouTask { get; private set; }
    public Task? GetSharedWithYouTimeoutTask { get; private set; }
    public IEnumerable<HandledCharaDataEntry> HandledCharaData => _characterHandler.GetHandledCharaData();
    public bool Initialized { get; private set; }
    public CharaDataMetaInfoExtendedDto? LastDownloadedMetaInfo { get; private set; }
    public Task<(LightlessCharaFileHeader LoadedFile, long ExpectedLength)>? LoadedMcdfHeader { get; private set; }
    public int MaxCreatableCharaData { get; private set; }
    public Task? McdfApplicationTask { get; private set; }
    public List<CharaDataMetaInfoExtendedDto> NearbyData => _nearbyData;
    public IDictionary<string, CharaDataFullExtendedDto> OwnCharaData => _ownCharaData;
    public IDictionary<UserData, List<CharaDataMetaInfoExtendedDto>> SharedWithYouData => _sharedWithYouData;
    public Task? UiBlockingComputation { get; private set; }
    public ValueProgress<string>? UploadProgress { get; private set; }
    public Task<(string Output, bool Success)>? UploadTask { get; set; }
    public bool BrioAvailable => _ipcManager.Brio.APIAvailable;

    public Task ApplyCharaData(CharaDataDownloadDto dataDownloadDto, ActorIdentity actor,
        bool spawnedByLightless = false)
    {
        return UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            CharaDataMetaInfoDto metaInfo = new(dataDownloadDto.Id, dataDownloadDto.Uploader)
            {
                CanBeDownloaded = true,
                Description = $"Data from {dataDownloadDto.Uploader.AliasOrUID} for {dataDownloadDto.Id}",
                UpdatedDate = dataDownloadDto.UpdatedDate,
            };

            await DownloadAndApplyDataAsync(actor, dataDownloadDto, metaInfo, false, spawnedByLightless).ConfigureAwait(false);
        });
    }

    public Task ApplyCharaData(CharaDataMetaInfoDto dataMetaInfoDto, ActorIdentity actor,
        bool spawnedByLightless = false)
    {
        return UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            var download = await _apiController.CharaDataDownload(dataMetaInfoDto.Uploader.UID + ":" + dataMetaInfoDto.Id).ConfigureAwait(false);
            if (download == null)
            {
                DataApplicationTask = null;
                return;
            }

            await DownloadAndApplyDataAsync(actor, download, dataMetaInfoDto, false, spawnedByLightless).ConfigureAwait(false);
        });
    }

    public Task ApplyCharaDataToGposeTarget(CharaDataMetaInfoDto dataMetaInfoDto)
    {
        return UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            var target = await _gposeActors.GetTargetAsync().ConfigureAwait(false);
            if (target == null) return;

            var download = await _apiController.CharaDataDownload(dataMetaInfoDto.Uploader.UID + ":" + dataMetaInfoDto.Id).ConfigureAwait(false);
            if (download == null)
            {
                DataApplicationTask = null;
                return;
            }

            await DownloadAndApplyDataAsync(target.Value, download, dataMetaInfoDto, false).ConfigureAwait(false);
        });
    }

    public async Task ApplyOwnDataToGposeTarget(CharaDataFullExtendedDto dataDto)
    {
        var target = await _gposeActors.GetTargetAsync().ConfigureAwait(false);
        if (target == null) return;
        CharaDataDownloadDto downloadDto = new(dataDto.Id, dataDto.Uploader)
        {
            CustomizeData = dataDto.CustomizeData,
            Description = dataDto.Description,
            FileGamePaths = dataDto.FileGamePaths,
            GlamourerData = dataDto.GlamourerData,
            FileSwaps = dataDto.FileSwaps,
            ManipulationData = dataDto.ManipulationData,
            UpdatedDate = dataDto.UpdatedDate
        };

        CharaDataMetaInfoDto metaInfoDto = new(dataDto.Id, dataDto.Uploader)
        {
            CanBeDownloaded = true,
            Description = dataDto.Description,
            PoseData = dataDto.PoseData,
            UpdatedDate = dataDto.UpdatedDate,
        };

        UiBlockingComputation = DataApplicationTask = DownloadAndApplyDataAsync(target.Value, downloadDto, metaInfoDto, false);
    }

    internal Task ApplyPoseData(PoseEntry pose, ActorIdentity target)
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            if (string.IsNullOrEmpty(pose.PoseData)) return;
            var address = await _gposeActors.ResolveAddressAsync(target).ConfigureAwait(false);
            if (address == nint.Zero) return;

            var poseJson = Encoding.UTF8.GetString(LZ4Wrapper.Unwrap(Convert.FromBase64String(pose.PoseData)));
            if (!string.IsNullOrEmpty(poseJson))
                await _ipcManager.Brio.SetPoseAsync(address, poseJson).ConfigureAwait(false);
        });
    }

    public Task ApplyPoseDataToGPoseTarget(PoseEntry pose)
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            var target = await _gposeActors.GetTargetAsync().ConfigureAwait(false);
            if (target is { } actor)
                await ApplyPoseData(pose, actor).ConfigureAwait(false);
        });
    }

    internal Task ApplyWorldDataToTarget(PoseEntry pose, ActorIdentity target)
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            if (pose.WorldData is not { } worldData) return;
            var address = await _gposeActors.ResolveAddressAsync(target).ConfigureAwait(false);
            if (address != nint.Zero)
                await _ipcManager.Brio.ApplyTransformAsync(address, worldData).ConfigureAwait(false);
        });
    }

    public Task ApplyWorldDataToGPoseTarget(PoseEntry pose)
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            var target = await _gposeActors.GetTargetAsync().ConfigureAwait(false);
            if (target is { } actor)
                await ApplyWorldDataToTarget(pose, actor).ConfigureAwait(false);
        });
    }

    public void AttachWorldData(PoseEntry pose, CharaDataExtendedUpdateDto updateDto)
    {
        AttachingPoseTask = Task.Run(async () =>
        {
            ICharacter? playerChar = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
            if (playerChar == null) return;
            var address = playerChar.Address;
            if (_dalamudUtilService.IsInGpose)
            {
                var mirror = await _gposeActors.FindGposeMirrorAsync(playerChar.Name.TextValue).ConfigureAwait(false);
                if (mirror is not { } actor) return;
                address = await _gposeActors.ResolveAddressAsync(actor).ConfigureAwait(false);
            }
            if (address == nint.Zero) return;
            var worldData = await _ipcManager.Brio.GetTransformAsync(address).ConfigureAwait(false);
            if (worldData == default) return;

            Logger.LogTrace("Attaching World data {data}", worldData);

            worldData.LocationInfo = _dalamudUtilService.GetMapData();

            Logger.LogTrace("World data serialized: {data}", worldData);

            pose.WorldData = worldData;

            updateDto.UpdatePoseList();
        });
    }

    public void CancelDataApplication()
    {
        _applicationCts.Cancel();
    }

    public void CancelUpload()
    {
        _uploadCts.Cancel();
    }

    public void CreateCharaDataEntry(CancellationToken cancelToken)
    {
        UiBlockingComputation = DataCreationTask = Task.Run(async () =>
        {
            try
            {
                var result = await _apiController.CharaDataCreate().ConfigureAwait(false);
                if (result == null)
                    return ("Failed to create character data, see log for more information", false);

                await AddOrUpdateDto(result).ConfigureAwait(false);

                return ("Created Character Data", true);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to create character data");
                return ("Failed to create character data, see log for more information", false);
            }
            finally
            {
                _ = ClearDataCreationTaskAfterDelayAsync(cancelToken);
            }
        });
    }

    private async Task ClearDataCreationTaskAfterDelayAsync(CancellationToken cancellationToken)
    {
        _charaDataCreateCts = _charaDataCreateCts.CancelRecreate();
        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _charaDataCreateCts.Token,
            cancellationToken);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), delayCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (delayCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            DataCreationTask = null;
        }
    }

    public async Task DeleteCharaData(CharaDataFullExtendedDto dto)
    {
        var ret = await _apiController.CharaDataDelete(dto.Id).ConfigureAwait(false);
        if (ret)
        {
            _ownCharaData.Remove(dto.Id);
            _metaInfoCache.Remove(dto.FullId, out _);
        }
        DistributeMetaInfo();
    }

    public void DownloadMetaInfo(string importCode, bool store = true)
    {
        DownloadMetaInfoTask = Task.Run(async () =>
        {
            try
            {
                if (store)
                {
                    LastDownloadedMetaInfo = null;
                }
                var metaInfo = await _apiController.CharaDataGetMetainfo(importCode).ConfigureAwait(false);
                _sharedMetaInfoTimeoutTasks[importCode] = Task.Delay(TimeSpan.FromSeconds(10));
                if (metaInfo == null)
                {
                    _metaInfoCache[importCode] = null;
                    return ("Failed to download meta info for this code. Check if the code is valid and you have rights to access it.", false);
                }
                await CacheData(metaInfo).ConfigureAwait(false);
                if (store)
                {
                    LastDownloadedMetaInfo = await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService).ConfigureAwait(false);
                }
                return ("Ok", true);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to download character data metadata for {ImportCode}", importCode);
                return ("Failed to download character data metadata, see log for more information", false);
            }
            finally
            {
                if (!store)
                    DownloadMetaInfoTask = null;
            }
        });
    }

    public async Task GetAllData(CancellationToken cancelToken)
    {
        _getAllDataCts = _getAllDataCts.CancelRecreate();
        var refreshToken = _getAllDataCts.Token;
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken, refreshToken);
        var operationToken = operationCts.Token;
        var requestTask = Task.Run(async () =>
        {
            var result = await _apiController.CharaDataGetOwn().ConfigureAwait(false);
            operationToken.ThrowIfCancellationRequested();

            if (result.Any())
            {
                DataGetTimeoutTask = CreateRefreshTimeoutTask(refreshToken, cancelToken);
            }

            return result.OrderBy(u => u.CreatedDate).Select(k => new CharaDataFullExtendedDto(k)).ToList();
        });
        UiBlockingComputation = GetAllDataTask = requestTask;

        try
        {
            var result = await requestTask.ConfigureAwait(false);
            List<(CharaDataFullExtendedDto Data, CharaDataMetaInfoExtendedDto MetaInfo)> stagedData = new(result.Count);
            foreach (var item in result)
            {
                operationToken.ThrowIfCancellationRequested();
                var metaInfo = await CreateMetaInfo(item).ConfigureAwait(false);
                operationToken.ThrowIfCancellationRequested();
                stagedData.Add((item, metaInfo));
            }

            await _dalamudUtilService.RunOnFrameworkThread(
                () => CommitOwnDataRefresh(stagedData), operationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancelToken.IsCancellationRequested || refreshToken.IsCancellationRequested)
        {
            Logger.LogDebug("Cancelled character data refresh");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh character data");
        }
        finally
        {
            if (ReferenceEquals(GetAllDataTask, requestTask))
            {
                GetAllDataTask = null;
            }
        }
    }

    public async Task GetAllSharedData(CancellationToken token)
    {
        Logger.LogDebug("Getting Shared with You Data");

        _getSharedDataCts = _getSharedDataCts.CancelRecreate();
        var refreshToken = _getSharedDataCts.Token;
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(token, refreshToken);
        var operationToken = operationCts.Token;
        var requestTask = _apiController.CharaDataGetShared();
        UiBlockingComputation = GetSharedWithYouTask = requestTask;
        GetSharedWithYouTimeoutTask = CreateRefreshTimeoutTask(refreshToken, token);

        try
        {
            var result = await requestTask.ConfigureAwait(false);
            operationToken.ThrowIfCancellationRequested();

            var snapshot = _pairUiService.GetSnapshot();
            Dictionary<UserData, List<CharaDataMetaInfoExtendedDto>> stagedData = [];
            foreach (var grouping in result.GroupBy(r => r.Uploader))
            {
                operationToken.ThrowIfCancellationRequested();
                snapshot.PairsByUid.TryGetValue(grouping.Key.UID, out var pair);
                if (pair?.IsPaused ?? false) continue;
                List<CharaDataMetaInfoExtendedDto> newList = new();
                foreach (var item in grouping)
                {
                    var extended = await CharaDataMetaInfoExtendedDto.Create(item, _dalamudUtilService).ConfigureAwait(false);
                    operationToken.ThrowIfCancellationRequested();
                    newList.Add(extended);
                }
                stagedData[grouping.Key] = newList;
            }

            await _dalamudUtilService.RunOnFrameworkThread(
                () => CommitSharedDataRefresh(stagedData), operationToken).ConfigureAwait(false);

            Logger.LogDebug("Finished getting Shared with You Data");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || refreshToken.IsCancellationRequested)
        {
            Logger.LogDebug("Cancelled shared character data refresh");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh shared character data");
        }
        finally
        {
            if (ReferenceEquals(GetSharedWithYouTask, requestTask))
            {
                GetSharedWithYouTask = null;
            }
        }
    }

    public CharaDataExtendedUpdateDto? GetUpdateDto(string id)
    {
        if (_updateDtos.TryGetValue(id, out var dto))
            return dto;
        return null;
    }

    public bool IsInTimeout(string key)
    {
        if (!_sharedMetaInfoTimeoutTasks.TryGetValue(key, out var task)) return false;
        return !task?.IsCompleted ?? false;
    }

    public void LoadMcdf(string filePath)
    {
        LoadedMcdfHeader = _fileHandler.LoadCharaFileHeader(filePath);
    }

    public async Task McdfApplyToTargetAsync(nint address)
    {
        var target = await _gposeActors.FindActorAsync(address).ConfigureAwait(false);
        if (target is { } actor)
            await McdfApplyToTarget(actor).ConfigureAwait(false);
    }

    private Task McdfApplyToTarget(ActorIdentity target, bool spawnedByLightless = false)
    {
        if (LoadedMcdfHeader == null || !LoadedMcdfHeader.IsCompletedSuccessfully)
            return Task.CompletedTask;

        List<string> actuallyExtractedFiles = [];

        return UiBlockingComputation = McdfApplicationTask = Task.Run(async () =>
        {
            Guid applicationId = Guid.NewGuid();
            try
            {
                using GameObjectHandler? tempHandler = await _characterHandler.TryCreateGameObjectHandler(target).ConfigureAwait(false);
                if (tempHandler == null) return;
                if (spawnedByLightless)
                {
                    await WaitForSpawnedActorAsync(tempHandler, applicationId, CancellationToken.None).ConfigureAwait(false);
                }
                bool isSelf = await IsLocalPlayerActor(target).ConfigureAwait(false);

                long expectedExtractedSize = LoadedMcdfHeader.Result.ExpectedLength;
                var charaFile = LoadedMcdfHeader.Result.LoadedFile;
                DataApplicationProgress = "Extracting MCDF data";

                var extractedFiles = _fileHandler.McdfExtractFiles(charaFile, expectedExtractedSize, actuallyExtractedFiles);

                foreach (var entry in charaFile.CharaFileData.FileSwaps.SelectMany(k => k.GamePaths, (k, p) => new KeyValuePair<string, string>(p, k.FileSwapPath)))
                {
                    extractedFiles[entry.Key] = entry.Value;
                }

                DataApplicationProgress = "Applying MCDF data";

                var extended = await CharaDataMetaInfoExtendedDto.Create(new(charaFile.FilePath, new UserData(string.Empty)), _dalamudUtilService)
                    .ConfigureAwait(false);
                await ApplyDataAsync(applicationId, target, tempHandler, isSelf, false,
                    spawnedByLightless, extended,
                    extractedFiles, charaFile.CharaFileData.ManipulationData, charaFile.CharaFileData.GlamourerData,
                    charaFile.CharaFileData.CustomizePlusData, CancellationToken.None,
                    _configService.Current.ReleaseMcdfCollectionAfterApply).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to extract MCDF");
                throw;
            }
            finally
            {
                // delete extracted files
                foreach (var file in actuallyExtractedFiles)
                {
                    File.Delete(file);
                }
            }
        });
    }

    public async Task McdfApplyToGposeTarget()
    {
        var target = await _gposeActors.GetTargetAsync().ConfigureAwait(false);
        if (target is { } actor)
            await McdfApplyToTarget(actor).ConfigureAwait(false);
    }

    public void SaveLightlessCharaFile(string description, string filePath)
    {
        UiBlockingComputation = Task.Run(async () => await _fileHandler.SaveCharaFileAsync(description, filePath).ConfigureAwait(false));
    }

    public void SetAppearanceData(string dtoId)
    {
        var hasDto = _ownCharaData.TryGetValue(dtoId, out var dto);
        if (!hasDto || dto == null) return;

        var hasUpdateDto = _updateDtos.TryGetValue(dtoId, out var updateDto);
        if (!hasUpdateDto || updateDto == null) return;

        UiBlockingComputation = Task.Run(async () =>
        {
            await _fileHandler.UpdateCharaDataAsync(updateDto).ConfigureAwait(false);
        });
    }

    public Task<HandledCharaDataEntry?> SpawnAndApplyData(CharaDataDownloadDto charaDataDownloadDto)
        => SpawnAndApplyData(actor => ApplyCharaData(charaDataDownloadDto, actor, spawnedByLightless: true));

    public Task<HandledCharaDataEntry?> SpawnAndApplyData(CharaDataMetaInfoDto charaDataMetaInfoDto)
        => SpawnAndApplyData(actor => ApplyCharaData(charaDataMetaInfoDto, actor, spawnedByLightless: true));

    private Task<HandledCharaDataEntry?> SpawnAndApplyData(Func<ActorIdentity, Task> apply)
    {
        var task = Task.Run(async () =>
        {
            var newActor = await _ipcManager.Brio.SpawnActorAsync().ConfigureAwait(false);
            if (newActor == nint.Zero) return null;

            HandledCharaDataEntry? handled = null;
            try
            {
                var actor = await _gposeActors.FindGposeActorAsync(newActor).ConfigureAwait(false);
                if (actor == null) return null;

                await apply(actor.Value).ConfigureAwait(false);
                handled = _characterHandler.GetHandledChara(actor.Value);
                return handled;
            }
            finally
            {
                if (handled == null)
                    await _ipcManager.Brio.DespawnActorAsync(newActor).ConfigureAwait(false);
            }
        });
        UiBlockingComputation = task;
        return task;
    }

    private async Task<CharaDataMetaInfoExtendedDto> CacheData(CharaDataFullExtendedDto ownCharaData)
    {
        var extended = await CreateMetaInfo(ownCharaData).ConfigureAwait(false);
        _metaInfoCache[extended.FullId] = extended;
        DistributeMetaInfo();

        return extended;
    }

    private Task<CharaDataMetaInfoExtendedDto> CreateMetaInfo(CharaDataFullExtendedDto ownCharaData)
    {
        var metaInfo = new CharaDataMetaInfoDto(ownCharaData.Id, ownCharaData.Uploader)
        {
            Description = ownCharaData.Description,
            UpdatedDate = ownCharaData.UpdatedDate,
            CanBeDownloaded = !string.IsNullOrEmpty(ownCharaData.GlamourerData) && (ownCharaData.OriginalFiles.Count == ownCharaData.FileGamePaths.Count),
            PoseData = ownCharaData.PoseData,
        };

        return CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService, isOwnData: true);
    }

    private async Task<CharaDataMetaInfoExtendedDto> CacheData(CharaDataMetaInfoDto metaInfo, bool isOwnData = false)
    {
        var extended = await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService, isOwnData).ConfigureAwait(false);
        _metaInfoCache[extended.FullId] = extended;
        DistributeMetaInfo();

        return extended;
    }

    private void CommitOwnDataRefresh(
        IReadOnlyList<(CharaDataFullExtendedDto Data, CharaDataMetaInfoExtendedDto MetaInfo)> stagedData)
    {
        foreach (var data in _ownCharaData.Values)
        {
            _metaInfoCache.Remove(data.FullId, out _);
        }

        _ownCharaData.Clear();
        _updateDtos.Clear();
        foreach (var item in stagedData)
        {
            _ownCharaData[item.Data.Id] = item.Data;
            _updateDtos[item.Data.Id] = new(new(item.Data.Id), item.Data);
            _metaInfoCache[item.MetaInfo.FullId] = item.MetaInfo;
        }

        Initialized = true;
        DistributeMetaInfo();
    }

    private void CommitSharedDataRefresh(
        IReadOnlyDictionary<UserData, List<CharaDataMetaInfoExtendedDto>> stagedData)
    {
        foreach (var data in _sharedWithYouData.Values.SelectMany(static entries => entries))
        {
            _metaInfoCache.Remove(data.FullId, out _);
        }

        _sharedWithYouData.Clear();
        foreach (var group in stagedData)
        {
            _sharedWithYouData[group.Key] = group.Value;
            foreach (var data in group.Value)
            {
                _metaInfoCache[data.FullId] = data;
            }
        }

        DistributeMetaInfo();
    }

    private static async Task CreateRefreshTimeoutTask(CancellationToken refreshToken, CancellationToken callerToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(refreshToken, callerToken);
        try
        {
#if !DEBUG
            await Task.Delay(TimeSpan.FromMinutes(1), timeoutCts.Token).ConfigureAwait(false);
#else
            await Task.Delay(TimeSpan.FromSeconds(5), timeoutCts.Token).ConfigureAwait(false);
#endif
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
        }
    }

    private readonly Lock _distributionLock = new();

    private void DistributeMetaInfo()
    {
        lock (_distributionLock)
        {
            _nearbyManager.UpdateSharedData(_metaInfoCache.ToDictionary());
            _characterHandler.UpdateHandledData(_metaInfoCache.ToDictionary());
        }
    }

    public bool TryGetMetaInfo(string key, out CharaDataMetaInfoExtendedDto? metaInfo)
    {
        return _metaInfoCache.TryGetValue(key, out metaInfo);
    }

    public void UploadAllCharaData()
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            foreach (var updateDto in _updateDtos.Values.Where(u => u.HasChanges))
            {
                CharaUpdateTask = CharaUpdateAsync(updateDto);
                await CharaUpdateTask.ConfigureAwait(false);
            }
        });
    }

    public void UploadCharaData(string id)
    {
        var hasUpdateDto = _updateDtos.TryGetValue(id, out var updateDto);
        if (!hasUpdateDto || updateDto == null) return;

        UiBlockingComputation = CharaUpdateTask = CharaUpdateAsync(updateDto);
    }

    public void UploadMissingFiles(string id)
    {
        var hasDto = _ownCharaData.TryGetValue(id, out var dto);
        if (!hasDto || dto == null) return;

        UiBlockingComputation = UploadTask = RestoreThenUpload(dto);
    }

    private async Task<(string Output, bool Success)> RestoreThenUpload(CharaDataFullExtendedDto dto)
    {
        var newDto = await _apiController.CharaDataAttemptRestore(dto.Id).ConfigureAwait(false);
        if (newDto == null)
        {
            _ownCharaData.Remove(dto.Id);
            _metaInfoCache.Remove(dto.FullId, out _);
            UiBlockingComputation = null;
            return ("No such DTO found", false);
        }

        await AddOrUpdateDto(newDto).ConfigureAwait(false);
        _ = _ownCharaData.TryGetValue(dto.Id, out var extendedDto);

        if (!extendedDto!.HasMissingFiles)
        {
            UiBlockingComputation = null;
            return ("Restored successfully", true);
        }

        var missingFileList = extendedDto!.MissingFiles.ToList();
        var result = await UploadFiles(missingFileList, async () =>
        {
            var newFilePaths = CharaDataFileHandler.NormalizeFileGamePathEntries(dto.FileGamePaths.Concat(missingFileList));
            CharaDataUpdateDto updateDto = new(dto.Id)
            {
                FileGamePaths = newFilePaths
            };
            var res = await _apiController.CharaDataUpdate(updateDto).ConfigureAwait(false);
            await AddOrUpdateDto(res).ConfigureAwait(false);
        }).ConfigureAwait(false);

        UiBlockingComputation = null;
        return result;
    }

    internal void ApplyDataToSelf(CharaDataFullExtendedDto dataDto)
    {
        CharaDataDownloadDto downloadDto = new(dataDto.Id, dataDto.Uploader)
        {
            CustomizeData = dataDto.CustomizeData,
            Description = dataDto.Description,
            FileGamePaths = dataDto.FileGamePaths,
            GlamourerData = dataDto.GlamourerData,
            FileSwaps = dataDto.FileSwaps,
            ManipulationData = dataDto.ManipulationData,
            UpdatedDate = dataDto.UpdatedDate
        };

        CharaDataMetaInfoDto metaInfoDto = new(dataDto.Id, dataDto.Uploader)
        {
            CanBeDownloaded = true,
            Description = dataDto.Description,
            PoseData = dataDto.PoseData,
            UpdatedDate = dataDto.UpdatedDate,
        };

        UiBlockingComputation = DataApplicationTask = Task.Run(async () =>
        {
            var player = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
            if (player == null) return;

            var actor = _dalamudUtilService.IsInGpose
                ? await _gposeActors.FindGposeMirrorAsync(player.Name.TextValue).ConfigureAwait(false)
                : await _gposeActors.FindActorAsync(player.Address).ConfigureAwait(false);
            if (actor is { } target)
                await DownloadAndApplyDataAsync(target, downloadDto, metaInfoDto).ConfigureAwait(false);
        });
    }

    internal void AttachPoseData(PoseEntry pose, CharaDataExtendedUpdateDto updateDto)
    {
        AttachingPoseTask = Task.Run(async () =>
        {
            ICharacter? playerChar = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
            if (playerChar == null) return;
            var address = playerChar.Address;
            if (_dalamudUtilService.IsInGpose)
            {
                var mirror = await _gposeActors.FindGposeMirrorAsync(playerChar.Name.TextValue).ConfigureAwait(false);
                if (mirror is not { } actor) return;
                address = await _gposeActors.ResolveAddressAsync(actor).ConfigureAwait(false);
            }
            if (address == nint.Zero) return;
            var poseData = await _ipcManager.Brio.GetPoseAsync(address).ConfigureAwait(false);
            if (poseData == null) return;

            var compressedByteData = LZ4Wrapper.WrapHC(Encoding.UTF8.GetBytes(poseData));
            pose.PoseData = Convert.ToBase64String(compressedByteData);
            updateDto.UpdatePoseList();
        });
    }

    internal Task McdfSpawnApplyToGposeTarget()
    {
        return UiBlockingComputation = Task.Run(async () =>
        {
            var newActor = await _ipcManager.Brio.SpawnActorAsync().ConfigureAwait(false);
            if (newActor == nint.Zero) return;
            var actor = await _gposeActors.FindGposeActorAsync(newActor).ConfigureAwait(false);
            if (actor is not { } target) return;
            await _dalamudUtilService.RunOnFrameworkThread(() => _gposeActors.SetTarget(target)).ConfigureAwait(false);

            await McdfApplyToTarget(target, spawnedByLightless: true).ConfigureAwait(false);
        });
    }

    internal void ApplyFullPoseDataToTarget(PoseEntry value, ActorIdentity actor)
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            await ApplyPoseData(value, actor).ConfigureAwait(false);
            await ApplyWorldDataToTarget(value, actor).ConfigureAwait(false);
        });
    }

    internal void ApplyFullPoseDataToGposeTarget(PoseEntry value)
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            var target = await _gposeActors.GetTargetAsync().ConfigureAwait(false);
            if (target is { } actor)
            {
                await ApplyPoseData(value, actor).ConfigureAwait(false);
                await ApplyWorldDataToTarget(value, actor).ConfigureAwait(false);
            }
        });
    }

    internal void SpawnAndApplyWorldTransform(CharaDataMetaInfoDto metaInfo, PoseEntry value)
    {
        UiBlockingComputation = Task.Run(async () =>
        {
            var actor = await SpawnAndApplyData(metaInfo).ConfigureAwait(false);
            if (actor == null) return;
            await ApplyPoseData(value, actor.Actor).ConfigureAwait(false);
            await ApplyWorldDataToTarget(value, actor.Actor).ConfigureAwait(false);
        });
    }

    internal void TargetGposeActor(HandledCharaDataEntry actor)
        => _gposeActors.SetTarget(actor.Actor);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _getAllDataCts?.Cancel();
            _getAllDataCts?.Dispose();
            _getSharedDataCts?.Cancel();
            _getSharedDataCts?.Dispose();
            _charaDataCreateCts?.Cancel();
            _charaDataCreateCts?.Dispose();
            _uploadCts?.Cancel();
            _uploadCts?.Dispose();
            _applicationCts.Cancel();
            _applicationCts.Dispose();
            _connectCts?.Cancel();
            _connectCts?.Dispose();
        }
    }

    private async Task AddOrUpdateDto(CharaDataFullDto? dto)
    {
        if (dto == null) return;

        _ownCharaData[dto.Id] = new(dto);
        _updateDtos[dto.Id] = new(new(dto.Id), _ownCharaData[dto.Id]);

        await CacheData(_ownCharaData[dto.Id]).ConfigureAwait(false);
    }

    private async Task ApplyDataAsync(Guid applicationId, ActorIdentity actor, GameObjectHandler tempHandler,
        bool isSelf, bool autoRevert, bool spawnedByLightless,
        CharaDataMetaInfoExtendedDto metaInfo, Dictionary<string, string> modPaths, string? manipData, string? glamourerData, string? customizeData,
        CancellationToken token, bool releasePenumbraCollectionAfterApply)
    {
        Guid? cPlusId = null;
        Guid penumbraCollection = Guid.Empty;
        bool collectionRetained = false;
        bool glamourerApplied = false;
        try
        {
            DataApplicationProgress = "Reverting previous Application";

            Logger.LogTrace("[{appId}] Reverting chara {chara}", applicationId, tempHandler.Name);
            await _characterHandler.RevertHandledChara(actor).ConfigureAwait(false);

            Logger.LogTrace("[{appId}] Applying data in Penumbra", applicationId);

            DataApplicationProgress = "Applying Penumbra information";
            penumbraCollection = await _ipcManager.Penumbra.CreateTemporaryCollectionAsync(Logger, metaInfo.Uploader.UID + metaInfo.Id).ConfigureAwait(false);
            var objectIndex = await _dalamudUtilService
                .RunOnFrameworkThread(() => tempHandler.GetGameObject()?.ObjectIndex)
                .ConfigureAwait(false);
            if (objectIndex == null)
                throw new InvalidOperationException("GPose target became unavailable before Penumbra application");

            var penumbraApplied = await _ipcManager.Penumbra.ApplyTemporaryCollectionStateAsync(
                Logger,
                applicationId,
                new PenumbraTemporaryCollectionState(
                    penumbraCollection,
                    objectIndex.Value,
                    AssignCollection: true,
                    ModPaths: modPaths,
                    ManipulationData: manipData ?? string.Empty,
                    UpdateState: true),
                token).ConfigureAwait(false);
            if (!penumbraApplied)
                throw new InvalidOperationException("Penumbra temporary collection could not be applied");

            Logger.LogTrace("[{appId}] Applying Glamourer data and Redrawing", applicationId);
            DataApplicationProgress = "Applying Glamourer and redrawing Character";
            glamourerApplied = true;
            await _ipcManager.Glamourer.ApplyAllAsync(Logger, tempHandler, glamourerData, applicationId, token).ConfigureAwait(false);
            await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, token).ConfigureAwait(false);
            await _actorDrawReadiness
                .WaitUntilNotDrawingAsync(
                    Logger,
                    tempHandler,
                    applicationId,
                    ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(5000),
                    token)
                .ConfigureAwait(false);

            if (releasePenumbraCollectionAfterApply)
            {
                DataApplicationProgress = "Restoring actor Penumbra collection";
                Logger.LogTrace("[{appId}] Releasing character data temporary collection", applicationId);
                var removeResult = await _ipcManager.Penumbra
                    .RemoveTemporaryCollectionAsync(Logger, applicationId, penumbraCollection, token)
                    .ConfigureAwait(false);
                if (removeResult is PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing)
                {
                    penumbraCollection = Guid.Empty;
                }
                else
                {
                    Logger.LogWarning(
                        "[{appId}] Could not release character data temporary collection after apply: {result}",
                        applicationId,
                        removeResult);
                }
            }

            DataApplicationProgress = "Applying Customize+ data";
            Logger.LogTrace("[{appId}] Appplying C+ data", applicationId);

            if (!string.IsNullOrEmpty(customizeData))
            {
                cPlusId = await _ipcManager.CustomizePlus.SetBodyScaleAsync(tempHandler.Address, customizeData).ConfigureAwait(false);
            }
            else
            {
                cPlusId = await _ipcManager.CustomizePlus.SetBodyScaleAsync(tempHandler.Address, Convert.ToBase64String(Encoding.UTF8.GetBytes("{}"))).ConfigureAwait(false);
            }

            if (autoRevert)
            {
                Logger.LogTrace("[{appId}] Starting wait for auto revert", applicationId);

                int i = 15;
                while (i > 0)
                {
                    DataApplicationProgress = $"All data applied. Reverting automatically in {i} seconds.";
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    i--;
                }
            }
            else
            {
                Logger.LogTrace("[{appId}] Adding {name} to handled objects", applicationId, tempHandler.Name);

                _characterHandler.AddHandledChara(new HandledCharaDataEntry(
                    actor, isSelf, cPlusId, penumbraCollection, metaInfo, spawnedByLightless));
                collectionRetained = true;
            }
        }
        finally
        {
            if (token.IsCancellationRequested)
                DataApplicationProgress = "Application aborted. Reverting Character...";
            else if (autoRevert)
                DataApplicationProgress = "Application finished. Reverting Character...";
            if (autoRevert || !collectionRetained)
            {
                await _characterHandler.RevertChara(
                    actor, cPlusId, penumbraCollection, glamourerApplied).ConfigureAwait(false);
            }

            if (!_dalamudUtilService.IsInGpose)
                Mediator.Publish(new HaltCharaDataCreation(Resume: true));

            if (metaInfo != null && _configService.Current.FavoriteCodes.TryGetValue(metaInfo.Uploader.UID + ":" + metaInfo.Id, out var favorite) && favorite != null)
            {
                favorite.LastDownloaded = DateTime.UtcNow;
                _configService.Save();
            }

            DataApplicationTask = null;
            DataApplicationProgress = string.Empty;
        }
    }

    private async Task CharaUpdateAsync(CharaDataExtendedUpdateDto updateDto)
    {
        Logger.LogDebug("Uploading Chara Data to Server");
        var baseUpdateDto = updateDto.BaseDto;
        if (baseUpdateDto.FileGamePaths != null)
        {
            Logger.LogDebug("Detected file path changes, starting file upload");

            UploadTask = UploadFiles(baseUpdateDto.FileGamePaths);
            var result = await UploadTask.ConfigureAwait(false);
            if (!result.Success)
            {
                return;
            }
        }

        Logger.LogDebug("Pushing update dto to server: {data}", baseUpdateDto);

        var res = await _apiController.CharaDataUpdate(baseUpdateDto).ConfigureAwait(false);
        await AddOrUpdateDto(res).ConfigureAwait(false);
    }

    private async Task DownloadAndApplyDataAsync(ActorIdentity target, CharaDataDownloadDto charaDataDownloadDto,
        CharaDataMetaInfoDto metaInfo, bool autoRevert = true, bool spawnedByLightless = false)
    {
        _applicationCts = _applicationCts.CancelRecreate();
        var token = _applicationCts.Token;
        using GameObjectHandler? tempHandler = await _characterHandler.TryCreateGameObjectHandler(target).ConfigureAwait(false);
        if (tempHandler == null) return;

        var applicationId = Guid.NewGuid();

        bool isSelf = await IsLocalPlayerActor(target).ConfigureAwait(false);

        DataApplicationProgress = "Checking local files";

        Logger.LogTrace("[{appId}] Computing local missing files", applicationId);

        _fileHandler.ComputeMissingFiles(charaDataDownloadDto, out Dictionary<string, string> modPaths, out List<FileReplacementData> missingFiles);

        Logger.LogTrace("[{appId}] Computing local missing files", applicationId);

        if (missingFiles.Any())
        {
            try
            {
                DataApplicationProgress = "Downloading Missing Files. Please be patient.";
                await _fileHandler.DownloadFilesAsync(tempHandler, missingFiles, modPaths, token).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                DataApplicationProgress = "Failed to download one or more files. Aborting.";
                DataApplicationTask = null;
                return;
            }
            catch (OperationCanceledException)
            {
                DataApplicationProgress = "Application aborted.";
                DataApplicationTask = null;
                return;
            }
        }

        if (!_dalamudUtilService.IsInGpose)
            Mediator.Publish(new HaltCharaDataCreation());

        if (spawnedByLightless)
        {
            await WaitForSpawnedActorAsync(tempHandler, applicationId, token).ConfigureAwait(false);
        }

        var extendedMetaInfo = await CacheData(metaInfo).ConfigureAwait(false);

        await ApplyDataAsync(applicationId, target, tempHandler, isSelf, autoRevert, spawnedByLightless,
            extendedMetaInfo, modPaths, charaDataDownloadDto.ManipulationData, charaDataDownloadDto.GlamourerData,
            charaDataDownloadDto.CustomizeData, token,
            !autoRevert && _configService.Current.ReleaseMcdoCollectionAfterApply).ConfigureAwait(false);
    }

    private Task<bool> WaitForSpawnedActorAsync(GameObjectHandler handler, Guid applicationId, CancellationToken token)
        => _actorDrawReadiness.WaitUntilNotDrawingAsync(
            Logger,
            handler,
            applicationId,
            ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(5000),
            token);

    private async Task<bool> IsLocalPlayerActor(ActorIdentity target)
    {
        var player = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
        if (player == null) return false;

        var localActor = _dalamudUtilService.IsInGpose
            ? await _gposeActors.FindGposeMirrorAsync(player.Name.TextValue).ConfigureAwait(false)
            : await _gposeActors.FindActorAsync(player.Address).ConfigureAwait(false);
        return localActor is { } actor
            && actor.TableIndex == target.TableIndex
            && actor.Address == target.Address;
    }

    public async Task<(string Result, bool Success)> UploadFiles(List<GamePathEntry> missingFileList, Func<Task>? postUpload = null)
    {
        UploadProgress = new ValueProgress<string>();
        try
        {
            _uploadCts = _uploadCts.CancelRecreate();
            var uploadHashes = missingFileList
                .Select(static entry => entry.HashOrFileSwap.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var missingFiles = await _fileHandler.UploadFiles(uploadHashes, UploadProgress, _uploadCts.Token).ConfigureAwait(false);
            if (missingFiles.Count != 0)
            {
                Logger.LogInformation("Failed to upload {files}", string.Join(", ", missingFiles));
                return ($"Upload failed: {missingFiles.Count} missing or forbidden to upload local files.", false);
            }

            if (postUpload != null)
                await postUpload.Invoke().ConfigureAwait(false);

            return ("Upload sucessful", true);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during upload");
            if (ex is OperationCanceledException)
            {
                return ("Upload Cancelled", false);
            }
            return ("Error in upload, see log for more details", false);
        }
        finally
        {
            UiBlockingComputation = null;
        }
    }

    public void RevertChara(HandledCharaDataEntry? handled)
    {
        UiBlockingComputation = _characterHandler.RevertHandledChara(handled);
    }

    internal HandledCharaDataEntry? GetHandledChara(ActorIdentity actor)
        => _characterHandler.GetHandledChara(actor);

    internal async Task ReleaseCharaAsync(HandledCharaDataEntry handled)
    {
        var released = await _characterHandler.RevertHandledChara(handled).ConfigureAwait(false);
        if (!released || !handled.SpawnedByLightless)
            return;

        var address = await _gposeActors.ResolveAddressAsync(handled.Actor).ConfigureAwait(false);
        if (address != nint.Zero)
            await _ipcManager.Brio.DespawnActorAsync(address).ConfigureAwait(false);
    }

    internal void RemoveChara(HandledCharaDataEntry handled)
    {
        UiBlockingComputation = Task.Run(() => ReleaseCharaAsync(handled));
    }
}
