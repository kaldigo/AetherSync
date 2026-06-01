using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using System.Diagnostics;

namespace LightlessSync.Interop.Ipc.Penumbra;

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

    public async Task AssignTemporaryCollectionAsync(ILogger logger, Guid collectionId, int objectIndex)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return;
        }

        await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var result = _assignTemporaryCollection.Invoke(collectionId, objectIndex, forceAssignment: true);
            logger.LogTrace("Assigning Temp Collection {CollectionId} to index {ObjectIndex}, Success: {Result}", collectionId, objectIndex, result);
            return result;
        }).ConfigureAwait(false);
    }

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

    public async Task SetTemporaryModsAsync(ILogger logger, Guid applicationId, Guid collectionId, Dictionary<string, string> modPaths)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return;
        }

        await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            var addResult = _addTemporaryMod.Invoke("LightlessChara_Files", collectionId, modPaths, string.Empty, 0);
            stopwatch.Stop();

            if (stopwatch.Elapsed >= TemporaryModApplyWarningThreshold)
            {
                logger.LogWarning(
                    "[{ApplicationId}] Setting temp files mod for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Success: {Result}",
                    applicationId,
                    collectionId,
                    stopwatch.Elapsed.TotalMilliseconds,
                    modPaths.Count,
                    addResult);
            }
            else
            {
                logger.LogTrace(
                    "[{ApplicationId}] Setting temp files mod for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Success: {Result}",
                    applicationId,
                    collectionId,
                    stopwatch.Elapsed.TotalMilliseconds,
                    modPaths.Count,
                    addResult);
            }
        }).ConfigureAwait(false);
    }

    public async Task ApplyTemporaryFilesForObjectAsync(
        ILogger logger,
        Guid applicationId,
        Guid collectionId,
        int objectIndex,
        Dictionary<string, string> modPaths,
        bool updateModPaths)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return;
        }

        await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var assignResult = _assignTemporaryCollection.Invoke(collectionId, objectIndex, forceAssignment: true);
            logger.LogTrace("[{ApplicationId}] Assign collection {CollectionId} to {ObjectIndex} before temp files apply: {Result}",
                applicationId,
                collectionId,
                objectIndex,
                assignResult);

            if (!updateModPaths)
            {
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            var addResult = _addTemporaryMod.Invoke("LightlessChara_Files", collectionId, modPaths, string.Empty, 0);
            stopwatch.Stop();

            if (stopwatch.Elapsed >= TemporaryModApplyWarningThreshold)
            {
                logger.LogWarning(
                    "[{ApplicationId}] Setting temp files mod for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Success: {Result}",
                    applicationId,
                    collectionId,
                    stopwatch.Elapsed.TotalMilliseconds,
                    modPaths.Count,
                    addResult);
            }
            else
            {
                logger.LogTrace(
                    "[{ApplicationId}] Setting temp files mod for {CollectionId} took {ElapsedMs:0.###}ms for {PathCount} paths, Success: {Result}",
                    applicationId,
                    collectionId,
                    stopwatch.Elapsed.TotalMilliseconds,
                    modPaths.Count,
                    addResult);
            }
        }).ConfigureAwait(false);
    }

    public async Task SetManipulationDataAsync(ILogger logger, Guid applicationId, Guid collectionId, string manipulationData)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return;
        }

        await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var result = _addTemporaryMod.Invoke("LightlessChara_Meta", collectionId, [], manipulationData, 0);
            logger.LogTrace("[{ApplicationId}] Setting temp meta mod for {CollectionId}, Success: {Result}", applicationId, collectionId, result);
        }).ConfigureAwait(false);
    }

    public async Task<bool> ApplyManipulationDataForHandlerAsync(
        ILogger logger,
        Guid applicationId,
        Guid collectionId,
        string manipulationData,
        GameObjectHandler handler,
        int? assignedObjectIndex,
        bool updateManipulationData)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return false;
        }

        return await DalamudUtil.RunOnFrameworkThread(() =>
        {
            var gameObject = handler.GetGameObject();
            if (gameObject is null)
            {
                logger.LogTrace("[{ApplicationId}] Skipping manipulation apply for {Handler}: game object unavailable",
                    applicationId,
                    handler);
                return false;
            }

            var objectIndex = gameObject.ObjectIndex;
            if (!assignedObjectIndex.HasValue || assignedObjectIndex.Value != objectIndex)
            {
                var assignResult = _assignTemporaryCollection.Invoke(collectionId, objectIndex, forceAssignment: true);
                logger.LogTrace("[{ApplicationId}] Assign collection {CollectionId} to {ObjectIndex} before temp meta apply: {Result}",
                    applicationId,
                    collectionId,
                    objectIndex,
                    assignResult);
            }

            if (!updateManipulationData)
            {
                logger.LogTrace("[{ApplicationId}] Skipping temp meta mod for {CollectionId}: data already applied",
                    applicationId,
                    collectionId);
                return true;
            }

            var result = _addTemporaryMod.Invoke("LightlessChara_Meta", collectionId, [], manipulationData, 0);
            logger.LogTrace("[{ApplicationId}] Setting temp meta mod for {CollectionId}, Success: {Result}", applicationId, collectionId, result);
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

    /// <summary>
    /// Applies a batch of collection changes, including assignment, mod setting, and manipulation data, in a single operation to minimize IPC overhead and ensure consistency.
    /// </summary>
    /// <param name="logger">The logger to use for tracing the batch operations.</param>
    /// <param name="applicationId">The application ID for logging purposes.</param>
    /// <param name="collectionId">The ID of the collection to apply changes to.</param>
    /// <param name="objectIndex">The index of the object to assign the collection to.</param>
    /// <param name="modPaths">A dictionary of mod paths to set for the collection.</param>
    /// <param name="manipulationData">The manipulation data to set for the collection.</param>
    /// <returns>Task Completion Status</returns>
    public async Task ApplyCollectionBatchAsync(
        ILogger logger,
        Guid applicationId,
        Guid collectionId,
        int objectIndex,
        Dictionary<string, string> modPaths,
        string manipulationData)
    {
        if (!IsAvailable || collectionId == Guid.Empty)
        {
            return;
        }

        await DalamudUtil.RunOnFrameworkThread(async () =>
        {
            var assignResult = _assignTemporaryCollection.Invoke(collectionId, objectIndex, forceAssignment: true);
            logger.LogTrace("[{ApplicationId}] Batch: assign collection {CollectionId} to {ObjectIndex}: {Result}", applicationId, collectionId, objectIndex, assignResult);

            var filesResult = _addTemporaryMod.Invoke("LightlessChara_Files", collectionId, modPaths, string.Empty, 0);
            logger.LogTrace("[{ApplicationId}] Batch: set files mod for {CollectionId}: {Result}", applicationId, collectionId, filesResult);

            var metaResult = _addTemporaryMod.Invoke("LightlessChara_Meta", collectionId, [], manipulationData, 0);
            logger.LogTrace("[{ApplicationId}] Batch: set meta mod for {CollectionId}: {Result}", applicationId, collectionId, metaResult);

            await Task.CompletedTask.ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    protected override void HandleStateChange(IpcConnectionState previous, IpcConnectionState current)
    {
    }
}
