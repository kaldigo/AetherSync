using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Handlers;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> shared visual ipc helpers for small apply or revert operations </summary>
internal static class PairVisualApplyHelper
{
    public static Task ApplyGlamourerOrRevertAsync(
        ILogger logger,
        IpcManager ipcManager,
        GameObjectHandler handler,
        string? glamourerData,
        Guid applicationId,
        CancellationToken token)
    {
        return string.IsNullOrEmpty(glamourerData)
            ? ipcManager.Glamourer.RevertAsync(logger, handler, applicationId, token)
            : ipcManager.Glamourer.ApplyAllAsync(logger, handler, glamourerData, applicationId, token);
    }

    public static Task ApplyGlamourerOrRevertDirectAsync(
        ILogger logger,
        IpcManager ipcManager,
        GameObjectHandler handler,
        string? glamourerData,
        Guid applicationId,
        CancellationToken token,
        int? objectIndex)
    {
        if (TryGetObjectIndex(objectIndex, out var index))
        {
            return ApplyOwnedGlamourerOrRevertAsync(logger, ipcManager, index, glamourerData, applicationId, token);
        }

        return string.IsNullOrEmpty(glamourerData)
            ? ipcManager.Glamourer.RevertDirectAsync(logger, handler, applicationId, token)
            : ipcManager.Glamourer.ApplyAllDirectAsync(logger, handler, glamourerData, applicationId, token);
    }

    public static Task ApplyOwnedGlamourerOrRevertAsync(
        ILogger logger,
        IpcManager ipcManager,
        ushort objectIndex,
        string? glamourerData,
        Guid applicationId,
        CancellationToken token)
    {
        return string.IsNullOrEmpty(glamourerData)
            ? ipcManager.Glamourer.RevertByObjectIndexAsync(logger, objectIndex, applicationId, token)
            : ipcManager.Glamourer.ApplyAllByObjectIndexAsync(logger, objectIndex, glamourerData, applicationId, token);
    }

    public static async Task<Guid?> ApplyCustomizeOrRevertAsync(
        IpcManager ipcManager,
        nint address,
        string? customizeData,
        Guid? currentCustomizeId)
    {
        if (!string.IsNullOrEmpty(customizeData))
        {
            return await ipcManager.CustomizePlus.SetBodyScaleAsync(address, customizeData).ConfigureAwait(false);
        }

        if (currentCustomizeId.HasValue)
        {
            await ipcManager.CustomizePlus.RevertByIdAsync(currentCustomizeId.Value).ConfigureAwait(false);
        }

        return null;
    }

    private static bool TryGetObjectIndex(int? objectIndex, out ushort index)
    {
        index = 0;
        if (objectIndex is not { } value || value is < 0 or > ushort.MaxValue)
        {
            return false;
        }

        index = (ushort)value;
        return true;
    }
}
