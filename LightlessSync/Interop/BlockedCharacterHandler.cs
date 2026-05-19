using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using ClientObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace LightlessSync.Interop;

public unsafe class BlockedCharacterHandler
{
    private sealed record CharaData(ulong AccId, ulong ContentId);
    private readonly Dictionary<CharaData, bool> _blockedCharacterCache = new();

    private readonly ILogger<BlockedCharacterHandler> _logger;

    public BlockedCharacterHandler(ILogger<BlockedCharacterHandler> logger)
    {
        _logger = logger;
    }

    private CharaData? TryGetIdsFromPlayerPointer(nint ptr, ushort objectIndex)
    {
        if (ptr == nint.Zero || objectIndex >= GposeIndexUtils.GposeCameraIndex)
            return null;

        if (!NativeGameObjectUtils.TryGetGameObjectByIndex(objectIndex, ptr, out var gameObject)
            || gameObject->ObjectKind != ClientObjectKind.Pc)
        {
            return null;
        }

        var castChar = (BattleChara*)gameObject;
        return new(castChar->Character.AccountId, castChar->Character.ContentId);
    }

    public bool IsCharacterBlocked(nint ptr, ushort objectIndex, out bool firstTime)
    {
        firstTime = false;
        var combined = TryGetIdsFromPlayerPointer(ptr, objectIndex);
        if (combined == null)
            return false;

        if (_blockedCharacterCache.TryGetValue(combined, out var isBlocked))
            return isBlocked;

        firstTime = true;
        var blockStatus = InfoProxyBlacklist.Instance()->GetBlockResultType(combined.AccId, combined.ContentId);
        _logger.LogTrace("CharaPtr {ptr} is BlockStatus: {status}", ptr, blockStatus);
        if ((int)blockStatus == 0)
            return false;
        return _blockedCharacterCache[combined] = blockStatus != InfoProxyBlacklist.BlockResultType.NotBlocked;
    }
}
