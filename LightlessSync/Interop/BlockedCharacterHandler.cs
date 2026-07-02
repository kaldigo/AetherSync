using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using ClientObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace LightlessSync.Interop;

public unsafe class BlockedCharacterHandler
{
    private const int BlockStatusCacheDurationMs = 1000;
    private const int BlockStatusCacheCleanupIntervalMs = 30000;
    private const int BlockStatusCacheCleanupMinEntries = 512;

    private readonly record struct CharaData(ulong AccId, ulong ContentId);
    private readonly record struct BlockStatusCacheEntry(bool IsBlocked, long RefreshAfterTick, bool ReportedBlocked);

    private readonly Dictionary<CharaData, BlockStatusCacheEntry> _blockedCharacterCache = new();

    private readonly ILogger<BlockedCharacterHandler> _logger;
    private long _nextBlockStatusCacheCleanupTick;

    public BlockedCharacterHandler(ILogger<BlockedCharacterHandler> logger)
    {
        _logger = logger;
    }

    private bool TryGetIdsFromPlayerPointer(nint ptr, ushort objectIndex, out CharaData data)
    {
        data = default;
        if (ptr == nint.Zero || objectIndex >= GposeIndexUtils.GposeCameraIndex)
            return false;

        if (!NativeGameObjectUtils.TryGetGameObjectByIndex(objectIndex, ptr, out var gameObject)
            || gameObject->ObjectKind != ClientObjectKind.Pc)
        {
            return false;
        }

        var castChar = (BattleChara*)gameObject;
        data = new CharaData(castChar->Character.AccountId, castChar->Character.ContentId);
        return true;
    }

    public bool IsCharacterBlocked(nint ptr, ushort objectIndex, out bool firstTime)
        => IsCharacterBlocked(ptr, objectIndex, out firstTime, out _);

    public bool IsCharacterBlocked(nint ptr, ushort objectIndex, out bool firstTime, out bool cacheHit)
    {
        firstTime = false;
        cacheHit = false;
        if (!TryGetIdsFromPlayerPointer(ptr, objectIndex, out var combined))
            return false;

        var now = Environment.TickCount64;
        PruneExpiredNotBlockedEntries(now);
        _blockedCharacterCache.TryGetValue(combined, out var cached);
        if (cached.RefreshAfterTick > now)
        {
            cacheHit = true;
            return cached.IsBlocked;
        }

        var blockStatus = InfoProxyBlacklist.Instance()->GetBlockResultType(combined.AccId, combined.ContentId);
        var isBlocked = blockStatus != InfoProxyBlacklist.BlockResultType.NotBlocked;
        if (isBlocked)
            _logger.LogTrace("CharaPtr {ptr} is BlockStatus: {status}", ptr, blockStatus);

        firstTime = isBlocked && !cached.ReportedBlocked;
        _blockedCharacterCache[combined] = new BlockStatusCacheEntry(
            isBlocked,
            now + BlockStatusCacheDurationMs,
            cached.ReportedBlocked || isBlocked);

        return isBlocked;
    }

    private void PruneExpiredNotBlockedEntries(long now)
    {
        if (_blockedCharacterCache.Count < BlockStatusCacheCleanupMinEntries
            || _nextBlockStatusCacheCleanupTick > now)
        {
            return;
        }

        _nextBlockStatusCacheCleanupTick = now + BlockStatusCacheCleanupIntervalMs;

        List<CharaData>? expiredEntries = null;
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
