using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc.Penumbra;

public readonly record struct PenumbraTemporaryCollectionState(
    Guid CollectionId,
    int ObjectIndex,
    bool AssignCollection,
    Dictionary<string, string>? ModPaths,
    bool UpdateModPaths,
    string? ManipulationData,
    bool UpdateManipulationData);

public sealed class PenumbraCollections : PenumbraBase
{
    private static readonly TimeSpan TemporaryModApplyWarningThreshold = TimeSpan.FromMilliseconds(16);

    private readonly CreateTemporaryCollection _createNamedTemporaryCollection;
    private readonly AssignTemporaryCollection _assignTemporaryCollection;
    private readonly DeleteTemporaryCollection _removeTemporaryCollection;
    private readonly AddTemporaryMod _addTemporaryMod;
    private readonly GetCollectionForObject _getCollectionForObject;

    public PenumbraCollections(
        ILogger logger,
        IDalamudPluginInterface pluginInterface,
        DalamudUtilService dalamudUtil,
        LightlessMediator mediator) : base(logger, pluginInterface, dalamudUtil, mediator)
    {
        _createNamedTemporaryCollection = new CreateTemporaryCollection(pluginInterface);
        _assignTemporaryCollection = new AssignTemporaryCollection(pluginInterface);
        _removeTemporaryCollection = new DeleteTemporaryCollection(pluginInterface);
        _addTemporaryMod = new AddTemporaryMod(pluginInterface);
        _getCollectionForObject = new GetCollectionForObject(pluginInterface);
    }

    public override string Name => "Penumbra.Collections";

    public async Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        if (!IsAvailable)
        {
            return Guid.Empty;
        }

        var (collectionId, _) = await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var name = $"Lightless_{uid}";
            var createResult = _createNamedTemporaryCollection.Invoke(name, name, out var tempCollectionId);
            logger.LogTrace("Creating Temp Collection {CollectionName}, GUID: {CollectionId}, Result: {Result}", name, tempCollectionId, createResult);
            return (tempCollectionId, name);
        }).ConfigureAwait(false);

        return collectionId;
    }

    public async Task<PenumbraApiEc?> RemoveTemporaryCollectionAsync(ILogger logger, Guid applicationId, Guid collectionId)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return null;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
        {
            logger.LogTrace("[{ApplicationId}] Removing temp collection for {CollectionId}", applicationId, collectionId);
            var result = _removeTemporaryCollection.Invoke(collectionId);
            logger.LogTrace("[{ApplicationId}] RemoveTemporaryCollection: {Result}", applicationId, result);
            return result;
        }).ConfigureAwait(false);
    }

    public async Task<bool> ApplyTemporaryCollectionStateAsync(
        ILogger logger,
        Guid applicationId,
        PenumbraTemporaryCollectionState state)
    {
        if (!IsAvailable || state.CollectionId == Guid.Empty)
        {
            return false;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
        {
            if (state.AssignCollection)
            {
                PenumbraApiEc assignResult;
                using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_assign"))
                {
                    assignResult = _assignTemporaryCollection.Invoke(state.CollectionId, state.ObjectIndex, forceAssignment: true);
                }

                logger.Log(
                    assignResult == PenumbraApiEc.Success ? LogLevel.Trace : LogLevel.Warning,
                    "[{ApplicationId}] Assign collection {CollectionId} to {ObjectIndex}: {Result}",
                    applicationId,
                    state.CollectionId,
                    state.ObjectIndex,
                    assignResult);
                if (assignResult != PenumbraApiEc.Success)
                {
                    return false;
                }
            }

            if (state.UpdateModPaths)
            {
                using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_files_inner"))
                {
                    if (!ApplyTemporaryMod(
                        logger,
                        applicationId,
                        state.CollectionId,
                        "LightlessChara_Files",
                        state.ModPaths ?? [],
                        string.Empty,
                        "files"))
                    {
                        return false;
                    }
                }
            }

            if (state.UpdateManipulationData)
            {
                using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_meta_inner"))
                {
                    if (!ApplyTemporaryMod(
                        logger,
                        applicationId,
                        state.CollectionId,
                        "LightlessChara_Meta",
                        [],
                        state.ManipulationData ?? string.Empty,
                        "meta"))
                    {
                        return false;
                    }
                }
            }

            return true;
        }).ConfigureAwait(false);
    }

    public async Task<(bool ObjectValid, bool IndividualSet, Guid CollectionId, string CollectionName)?> GetCollectionForObjectAsync(int objectIndex)
    {
        if (!IsAvailable)
        {
            return null;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var result = _getCollectionForObject.Invoke(objectIndex);
            return (result.ObjectValid, result.IndividualSet, result.EffectiveCollection.Id, result.EffectiveCollection.Name);
        }).ConfigureAwait(false);
    }

    private bool ApplyTemporaryMod(
        ILogger logger,
        Guid applicationId,
        Guid collectionId,
        string modName,
        Dictionary<string, string> modPaths,
        string manipulationData,
        string label)
    {
        var stopwatch = OperationTimingProfile.StartStopwatch();
        var result = _addTemporaryMod.Invoke(modName, collectionId, modPaths, manipulationData, 0);

        var logLevel = result != PenumbraApiEc.Success || stopwatch.Elapsed >= TemporaryModApplyWarningThreshold
            ? LogLevel.Warning
            : LogLevel.Trace;
        logger.Log(
            logLevel,
            "[{ApplicationId}] Setting temp {Label} mod for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Result: {Result}",
            applicationId,
            label,
            collectionId,
            stopwatch.Elapsed.TotalMilliseconds,
            modPaths.Count,
            result);
        return result == PenumbraApiEc.Success;
    }

    protected override void HandleStateChange(IpcConnectionState previous, IpcConnectionState current)
    {
    }
}
