using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Methods used during the process of realizing Penumbra data. Useful for tests.
/// </summary>
internal interface IPenumbraRealization
{
    bool IsCollectionCurrent(PenumbraTemporaryCollectionHandle handle);

    Task<PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>> CreateTemporaryCollectionAsync(string collectionName);

    Task RunFrameworkTransactionAsync(Action action);

    PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult> ReconcileOnFrameworkThread(
        PenumbraTemporaryCollectionHandle handle, Guid applicationId, PenumbraTemporaryCollectionState state);

    Task<PenumbraRuntimeResult<PenumbraApiEc?>> ReleaseAsync(PenumbraTemporaryCollectionHandle handle,
        Guid applicationId);

    void RegisterJanitor(Guid collectionId);

    void UnregisterJanitor(Guid collectionId);

    void RelinquishJanitor(PairPenumbraSessionSnapshot collection);
}

internal sealed class PenumbraRealization(
    IpcCallerPenumbra ipc,
    DalamudUtilService dalamudUtil,
    PenumbraTempCollectionJanitor janitor,
    ILogger<PenumbraRealization> logger) : IPenumbraRealization
{
    public bool IsCollectionCurrent(PenumbraTemporaryCollectionHandle handle)
    {
        return ipc.IsTemporaryCollectionCurrent(handle);
    }

    public Task<PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>> CreateTemporaryCollectionAsync(
        string collectionName)
    {
        return ipc.CreateTemporaryCollectionForCurrentRuntimeAsync(logger, collectionName);
    }

    public Task RunFrameworkTransactionAsync(Action action)
    {
        return dalamudUtil.RunOnFrameworkAsync(action);
    }

    public PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult> ReconcileOnFrameworkThread(
        PenumbraTemporaryCollectionHandle handle, Guid applicationId, PenumbraTemporaryCollectionState state)
    {
        return ipc.ReconcileTemporaryCollectionStateForHandleOnFrameworkThread(logger, handle, applicationId, state);
    }

    public Task<PenumbraRuntimeResult<PenumbraApiEc?>> ReleaseAsync(PenumbraTemporaryCollectionHandle handle,
        Guid applicationId)
    {
        return ipc.RemoveTemporaryCollectionForHandleAsync(logger, handle, applicationId);
    }

    public void RegisterJanitor(Guid collectionId)
    {
        janitor.Register(collectionId);
    }

    public void UnregisterJanitor(Guid collectionId)
    {
        janitor.Unregister(collectionId);
    }

    public void RelinquishJanitor(PairPenumbraSessionSnapshot collection)
    {
        janitor.RelinquishCollectionForCleanupRetry(collection);
    }
}
