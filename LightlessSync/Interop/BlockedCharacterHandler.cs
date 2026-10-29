using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using ClientObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace LightlessSync.Interop;

public sealed unsafe class BlockedCharacterHandler
{
    private const int NativeBlacklistResultTtlMs = 1000;
    private const int NativeBlacklistPruneIntervalMs = 30000;
    private const int NativeBlacklistPruneMinEntries = 512;

    private readonly record struct CharacterIds(ulong AccountId, ulong ContentId);
    private readonly record struct BlockStatusCacheEntry(bool IsBlocked, long RefreshAfterTick, bool ReportedBlocked);

    private readonly Dictionary<CharacterIds, BlockStatusCacheEntry> _blockedCharacterCache = new();

    private readonly ILogger<BlockedCharacterHandler> _logger;
    private readonly ActorObjectService _actors;
    private long _nextNativeBlacklistPruneTick;

    public BlockedCharacterHandler(ILogger<BlockedCharacterHandler> logger, ActorObjectService actors)
    {
        _logger = logger;
        _actors = actors;
    }

    private bool TryGetIdsFromPlayerPointer(nint ptr, ushort objectIndex, out CharacterIds data)
    {
        data = default;
        if (ptr == nint.Zero || objectIndex >= GposeIndexUtils.GposeCameraIndex)
            return false;

        if (!_actors.TryGetLiveActor(objectIndex, ptr, out var gameObject)
            || gameObject->ObjectKind != ClientObjectKind.Pc)
        {
            return false;
        }

        var castChar = (BattleChara*)gameObject;
        data = new CharacterIds(castChar->Character.AccountId, castChar->Character.ContentId);
        return true;
    }

    public bool IsCharacterBlocked(nint ptr, ushort objectIndex, out bool firstTime)
        => IsCharacterBlocked(ptr, objectIndex, out firstTime, out _);

    public bool IsCharacterBlocked(nint ptr, ushort objectIndex, out bool firstTime, out bool cacheHit)
    {
        firstTime = false;
        cacheHit = false;
        if (!TryGetIdsFromPlayerPointer(ptr, objectIndex, out var ids))
            return false;

        var now = Environment.TickCount64;
        PruneExpiredUnblockedEntries(now);
        _blockedCharacterCache.TryGetValue(ids, out var cached);
        if (cached.RefreshAfterTick > now)
        {
            cacheHit = true;
            return cached.IsBlocked;
        }

        var blockStatus = InfoProxyBlacklist.Instance()->GetBlockResultType(ids.AccountId, ids.ContentId);
        var isBlocked = blockStatus != InfoProxyBlacklist.BlockResultType.NotBlocked;
        if (isBlocked)
            _logger.LogTrace("CharaPtr {ptr} is BlockStatus: {status}", ptr, blockStatus);

        firstTime = isBlocked && !cached.ReportedBlocked;
        _blockedCharacterCache[ids] = new BlockStatusCacheEntry(
            isBlocked,
            now + NativeBlacklistResultTtlMs,
            cached.ReportedBlocked || isBlocked);

        return isBlocked;
    }

    private void PruneExpiredUnblockedEntries(long now)
    {
        if (_blockedCharacterCache.Count < NativeBlacklistPruneMinEntries
            || _nextNativeBlacklistPruneTick > now)
        {
            return;
        }

        _nextNativeBlacklistPruneTick = now + NativeBlacklistPruneIntervalMs;

        List<CharacterIds>? expiredEntries = null;
        foreach (var (data, entry) in _blockedCharacterCache)
        {
            if (entry.IsBlocked || entry.ReportedBlocked || entry.RefreshAfterTick > now)
                continue;

            (expiredEntries ??= []).Add(data);
        }

        if (expiredEntries == null)
            return;

        foreach (var data in expiredEntries)
            _blockedCharacterCache.Remove(data);
    }
}
