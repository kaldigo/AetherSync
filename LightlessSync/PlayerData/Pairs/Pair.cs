using Dalamud.Game.Gui.ContextMenu;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     runtime pair model that owns its handler
/// </summary>
public class Pair
{
    private readonly PairHandlerFactory _cachedPlayerFactory;
    private readonly SemaphoreSlim _creationSemaphore = new(1, 1);
    private readonly ILogger<Pair> _logger;
    private readonly LightlessMediator _mediator;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ConcurrentDictionary<string, byte> _forceOriginalTextureHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _forceOriginalModelHashes = new(StringComparer.OrdinalIgnoreCase);
    private long _originalAssetOverrideVersion;

    private CancellationTokenSource _applicationCts = new();
    private OnlineUserIdentDto? _onlineUserIdentDto;
    private IPairHandler? _cachedPlayer;

    private const int _lightlessPrefixColor = 708;

    public Pair(
        ILogger<Pair> logger,
        UserFullPairDto userPair,
        PairHandlerFactory cachedPlayerFactory,
        LightlessMediator mediator,
        ServerConfigurationManager serverConfigurationManager)
    {
        _logger = logger;
        UserPair = userPair;
        _cachedPlayerFactory = cachedPlayerFactory;
        _mediator = mediator;
        _serverConfigurationManager = serverConfigurationManager;
    }

    public bool HasCachedPlayer => _cachedPlayer != null && !string.IsNullOrEmpty(_cachedPlayer.PlayerName) && _onlineUserIdentDto != null;
    public IndividualPairStatus IndividualPairStatus => UserPair.IndividualPairStatus;
    public bool IsDirectlyPaired => IndividualPairStatus != IndividualPairStatus.None;
    public bool IsOneSidedPair => IndividualPairStatus == IndividualPairStatus.OneSided;
    public bool IsOnline => _cachedPlayer != null;
    public bool IsPaired => IndividualPairStatus == IndividualPairStatus.Bidirectional || UserPair.Groups.Any();
    public bool IsPaused => UserPair.OwnPermissions.IsPaused();
    public bool IsVisible => _cachedPlayer?.IsVisible ?? false;
    public CharacterData? LastReceivedCharacterData { get; private set; }
    public string? PlayerName => _cachedPlayer?.PlayerName ?? string.Empty;
    public nint PlayerCharacter => _cachedPlayer?.PlayerCharacter ?? nint.Zero;
    public long LastAppliedDataBytes => _cachedPlayer?.LastAppliedDataBytes ?? -1;
    public long LastAppliedDataTris => _cachedPlayer?.LastAppliedDataTris ?? -1;
    public long LastAppliedApproximateEffectiveTris => _cachedPlayer?.LastAppliedApproximateEffectiveTris ?? -1;
    public long LastAppliedApproximateVRAMBytes => _cachedPlayer?.LastAppliedApproximateVRAMBytes ?? -1;
    public long LastAppliedApproximateEffectiveVRAMBytes => _cachedPlayer?.LastAppliedApproximateEffectiveVRAMBytes ?? -1;
    public string Ident => _onlineUserIdentDto?.Ident ?? string.Empty;
    public uint PlayerCharacterId => _cachedPlayer?.PlayerCharacterId ?? uint.MaxValue;
    public PairUniqueIdentifier UniqueIdent => new(UserData.UID);
    public UserData UserData => UserPair.User;
    public UserFullPairDto UserPair { get; set; }
    internal IPairHandler? Handler => _cachedPlayer;
    public long OriginalAssetOverrideVersion => Interlocked.Read(ref _originalAssetOverrideVersion);

    public bool ShouldUseOriginalAsset(string hash, string gamePath)
    {
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(gamePath))
        {
            return false;
        }

        if (AssetPathClassifier.IsTexturePath(gamePath))
        {
            return ShouldUseOriginalTexture(hash);
        }

        if (AssetPathClassifier.IsModelPath(gamePath))
        {
            return ShouldUseOriginalModel(hash);
        }

        return false;
    }

    public bool ShouldUseOriginalTexture(string hash)
        => !string.IsNullOrWhiteSpace(hash) && _forceOriginalTextureHashes.ContainsKey(hash);

    public bool ShouldUseOriginalModel(string hash)
        => !string.IsNullOrWhiteSpace(hash) && _forceOriginalModelHashes.ContainsKey(hash);

    public void SetUseOriginalTextureOverrides(IEnumerable<string> hashes, bool useOriginal)
        => SetUseOriginalOverrides(_forceOriginalTextureHashes, hashes, useOriginal, ref _originalAssetOverrideVersion);

    public void SetUseOriginalModelOverrides(IEnumerable<string> hashes, bool useOriginal)
        => SetUseOriginalOverrides(_forceOriginalModelHashes, hashes, useOriginal, ref _originalAssetOverrideVersion);

    private static void SetUseOriginalOverrides(ConcurrentDictionary<string, byte> store, IEnumerable<string> hashes, bool useOriginal, ref long overrideVersion)
    {
        var changed = false;
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            if (useOriginal)
            {
                changed |= store.TryAdd(hash, 1);
            }
            else
            {
                changed |= store.TryRemove(hash, out _);
            }
        }

        if (changed)
        {
            Interlocked.Increment(ref overrideVersion);
        }
    }

    public void AddContextMenu(IMenuOpenedArgs args)
    {
        if (_cachedPlayer == null || (args.Target is not MenuTargetDefault target) || target.TargetObjectId != _cachedPlayer.PlayerCharacterId || IsPaused)
        {
            return;
        }

        if (!IsPaused)
        {
            UiSharedService.AddContextMenuItem(args, name: "Open Profile", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
            {
                _mediator.Publish(new ProfileOpenStandaloneMessage(this));
                return Task.CompletedTask;
            });

            UiSharedService.AddContextMenuItem(args, name: "Reapply last data", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
            {
                ApplyLastReceivedData(forced: true);
                return Task.CompletedTask;
            });
        }

        UiSharedService.AddContextMenuItem(args, name: "Change Permissions", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
        {
            _mediator.Publish(new OpenPermissionWindow(this));
            return Task.CompletedTask;
        });

        UiSharedService.AddContextMenuItem(args, name: "Cycle Pause State", prefixChar: 'L', colorMenuItem: _lightlessPrefixColor, onClick: () =>
        {
            _mediator.Publish(new CyclePauseMessage(UserData));
            return Task.CompletedTask;
        });
    }

    public void ApplyData(OnlineUserCharaDataDto data)
    {
        _applicationCts = _applicationCts.CancelRecreate();
        LastReceivedCharacterData = data.CharaData;

        if (_cachedPlayer == null)
        {
            _logger.LogDebug("Received Data for {uid} but CachedPlayer does not exist, waiting", data.User.UID);
            _ = Task.Run(async () =>
            {
                using var timeoutCts = new CancellationTokenSource();
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
                var appToken = _applicationCts.Token;
                using var combined = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, appToken);
                while (_cachedPlayer == null && !combined.Token.IsCancellationRequested)
                {
                    await Task.Delay(250, combined.Token).ConfigureAwait(false);
                }

                if (!combined.IsCancellationRequested)
                {
                    _logger.LogDebug("Applying delayed data for {uid}", data.User.UID);
                    if (_cachedPlayer != null && LastReceivedCharacterData is not null)
                    {
                        _cachedPlayer.ApplyData(LastReceivedCharacterData.DeepClone());
                    }
                }
            });
            return;
        }

        _cachedPlayer.ApplyData(data.CharaData);
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        if (_cachedPlayer == null)
        {
            return;
        }

        if (_cachedPlayer.LastReceivedCharacterData is null && LastReceivedCharacterData is not null)
        {
            if (!forced)
            {
                _cachedPlayer.ApplyData(LastReceivedCharacterData.DeepClone());
                return;
            }

            _cachedPlayer.LoadCachedCharacterData(LastReceivedCharacterData.DeepClone());
        }

        _cachedPlayer.ApplyLastReceivedData(forced);
    }

    public void CreateCachedPlayer(OnlineUserIdentDto? dto = null)
    {
        try
        {
            _creationSemaphore.Wait();

            if (_cachedPlayer != null)
            {
                return;
            }

            if (dto == null && _onlineUserIdentDto == null)
            {
                _cachedPlayer?.Dispose();
                _cachedPlayer = null;
                return;
            }

            if (dto != null)
            {
                _onlineUserIdentDto = dto;
            }

            if (string.IsNullOrWhiteSpace(_onlineUserIdentDto?.Ident))
            {
                return;
            }

            _cachedPlayer?.Dispose();
            _cachedPlayer = _cachedPlayerFactory.Create(this);
        }
        finally
        {
            _creationSemaphore.Release();
        }
    }

    public string? GetNote()
    {
        return _serverConfigurationManager.GetNoteForUid(UserData.UID);
    }

    public string GetPlayerNameHash()
    {
        return _cachedPlayer?.PlayerNameHash ?? string.Empty;
    }

    public bool HasAnyConnection()
    {
        return UserPair.Groups.Any() || UserPair.IndividualPairStatus != IndividualPairStatus.None;
    }

    public void MarkOffline(bool wait = true)
    {
        try
        {
            if (wait)
            {
                _creationSemaphore.Wait();
            }

            var player = _cachedPlayer;
            _cachedPlayer = null;
            player?.Dispose();
            _onlineUserIdentDto = null;
        }
        finally
        {
            if (wait)
            {
                _creationSemaphore.Release();
            }
        }
    }

    public void SetNote(string note)
    {
        _serverConfigurationManager.SetNoteForUid(UserData.UID, note);
    }

    internal void SetIsUploading()
    {
        _cachedPlayer?.SetUploading(uploading: true);
    }

    public PairDebugInfo GetDebugInfo()
    {
        var handler = _cachedPlayer;
        if (handler is null)
        {
            return PairDebugInfo.Empty;
        }

        return new PairDebugInfo(
            true,
            handler.Initialized,
            handler.IsVisible,
            handler.ScheduledForDeletion,
            handler.LastDataReceivedAt,
            handler.LastApplyAttemptAt,
            handler.LastSuccessfulApplyAt,
            handler.LastDownloadCancelReason,
            handler.LastDownloadCancelAt,
            handler.LastFailureReason,
            handler.LastBlockingConditions,
            handler.IsApplying,
            handler.IsDownloading,
            handler.PendingDownloadCount,
            handler.ForbiddenDownloadCount,
            handler.MissingCriticalMods,
            handler.MissingNonCriticalMods,
            handler.MissingForbiddenMods,
            handler.GetVisibilityDebugInfo());
    }

}
