using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc.Penumbra;

public readonly record struct PenumbraTemporaryCollectionState(
    Guid CollectionId,
    int ObjectIndex,
    bool AssignCollection,
    Dictionary<string, string> ModPaths,
    string ManipulationData,
    bool UpdateState);

internal sealed class PenumbraTemporaryCollectionHandle(Guid collectionId, PenumbraRuntimeSession runtimeSession)
{
    public Guid CollectionId { get; } = collectionId;

    public bool IsCurrent(PenumbraRuntimeLifetime lifetime)
    {
        return lifetime.IsCurrent(runtimeSession);
    }

    public bool BelongsTo(PenumbraRuntimeSession session)
    {
        return ReferenceEquals(runtimeSession, session);
    }

    public bool TryRun(Action operation)
    {
        return runtimeSession.TryRun(operation);
    }

    public PenumbraRuntimeResult<T> Execute<T>(PenumbraRuntimeLifetime lifetime, Func<T> operation)
    {
        return lifetime.Execute(runtimeSession, _ => operation());
    }
}

public readonly record struct PenumbraTemporaryCollectionApplyResult(bool StateAcknowledged, bool AssignmentAcknowledged)
{
    public bool Succeeded => StateAcknowledged && AssignmentAcknowledged;
}

public sealed class PenumbraCollections(
    ILogger logger,
    IDalamudPluginInterface pluginInterface,
    DalamudUtilService dalamudUtil,
    LightlessMediator mediator) : PenumbraBase(logger, dalamudUtil, mediator)
{
    private static readonly TimeSpan TemporaryModApplyWarningThreshold = TimeSpan.FromMilliseconds(16);

    private readonly CreateTemporaryCollection _createNamedTemporaryCollection = new(pluginInterface);
    private readonly AssignTemporaryCollection _assignTemporaryCollection = new(pluginInterface);
    private readonly DeleteTemporaryCollection _removeTemporaryCollection = new(pluginInterface);
    private readonly AddTemporaryMod _addTemporaryMod = new(pluginInterface);
    private readonly GetCollectionForObject _getCollectionForObject = new(pluginInterface);

    public Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        return DalamudUtil.RunOnFrameworkThread(() => CreateTemporaryCollectionOnFrameworkThread(logger, uid));
    }

    internal Guid CreateTemporaryCollectionOnFrameworkThread(ILogger logger, string uid)
    {
        if (!IsAvailable)
        {
            return Guid.Empty;
        }

        var name = $"Lightless_{uid}";
        var createResult = _createNamedTemporaryCollection.Invoke(name, name, out var collectionId);
        logger.LogTrace("Creating Temp Collection {CollectionName}, GUID: {CollectionId}, Result: {Result}", name,
            collectionId, createResult);
        return collectionId;
    }

    public async Task<PenumbraApiEc?> RemoveTemporaryCollectionAsync(
        ILogger logger,
        Guid applicationId, Guid collectionId, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return null;
        }

        return await DalamudUtil
            .RunOnFrameworkThread(() => RemoveTemporaryCollectionOnFrameworkThread(logger, applicationId, collectionId),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal PenumbraApiEc? RemoveTemporaryCollectionOnFrameworkThread(ILogger logger, Guid applicationId, Guid collectionId)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return null;
        }

        logger.LogTrace("[{ApplicationId}] Removing temp collection for {CollectionId}", applicationId, collectionId);
        var result = _removeTemporaryCollection.Invoke(collectionId);
        logger.LogTrace("[{ApplicationId}] RemoveTemporaryCollection: {Result}", applicationId, result);
        return result;
    }

    public async Task<bool> ApplyTemporaryCollectionStateAsync(
        ILogger logger, Guid applicationId, PenumbraTemporaryCollectionState state)
    {
        if (!IsAvailable || state.CollectionId == Guid.Empty)
        {
            return false;
        }

        return await DalamudUtil
            .RunOnFrameworkThread(() =>
                ReconcileTemporaryCollectionStateOnFrameworkThread(logger, applicationId, state).Succeeded)
            .ConfigureAwait(false);
    }

    internal PenumbraTemporaryCollectionApplyResult ReconcileTemporaryCollectionStateOnFrameworkThread(ILogger logger,
        Guid applicationId, PenumbraTemporaryCollectionState state)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairPenumbraStateApply);
        if (!IsAvailable || state.CollectionId == Guid.Empty)
        {
            return default;
        }

        var stateAcknowledged = !state.UpdateState;
        if (!stateAcknowledged)
        {
            using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_state_inner"))
            using (LightlessProfiler.Measure(ProfileZone.PairPenumbraStateUpdate))
            {
                stateAcknowledged = ApplyTemporaryState(logger, applicationId, state.CollectionId, state.ModPaths,
                    state.ManipulationData);
            }
        }

        if (!stateAcknowledged || !state.AssignCollection)
        {
            return new PenumbraTemporaryCollectionApplyResult(stateAcknowledged, !state.AssignCollection);
        }

        PenumbraApiEc assignResult;
        using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_assign"))
        using (LightlessProfiler.Measure(ProfileZone.PairPenumbraCollectionAssign))
        {
            assignResult = _assignTemporaryCollection.Invoke(state.CollectionId, state.ObjectIndex, true);
        }

        logger.Log(assignResult == PenumbraApiEc.Success ? LogLevel.Trace : LogLevel.Warning,
            "[{ApplicationId}] Assign collection {CollectionId} to {ObjectIndex}: {Result}", applicationId,
            state.CollectionId, state.ObjectIndex, assignResult);
        return new PenumbraTemporaryCollectionApplyResult(true, assignResult == PenumbraApiEc.Success);
    }

    public async Task<( bool ObjectValid, bool IndividualSet, Guid CollectionId, string CollectionName )?>
        GetCollectionForObjectAsync(int objectIndex)
    {
        if (!IsAvailable)
        {
            return null;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
            {
                var result = _getCollectionForObject.Invoke(objectIndex);
                return (result.ObjectValid, result.IndividualSet, result.EffectiveCollection.Id,
                    result.EffectiveCollection.Name);
            })
            .ConfigureAwait(false);
    }

    private bool ApplyTemporaryState(
        ILogger logger,
        Guid applicationId,
        Guid collectionId, Dictionary<string, string> modPaths, string manipulationData)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var result = _addTemporaryMod.Invoke("LightlessChara", collectionId, modPaths, manipulationData, 0);

        var logLevel = result != PenumbraApiEc.Success || stopwatch.Elapsed >= TemporaryModApplyWarningThreshold
            ? LogLevel.Warning
            : LogLevel.Trace;
        logger.Log(
            logLevel,
            "[{ApplicationId}] Setting temp state for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Result: {Result}",
            applicationId,
            collectionId,
            stopwatch.Elapsed.TotalMilliseconds, modPaths.Count, result);
        return result == PenumbraApiEc.Success;
    }

}
