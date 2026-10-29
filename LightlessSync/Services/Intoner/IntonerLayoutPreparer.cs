using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using System.Collections.Immutable;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal abstract record IntonerLayoutPreparationResult
    {
        internal sealed record Success(PreparedIntonerLayout Layout) : IntonerLayoutPreparationResult;

        internal sealed record Failure(string Message, bool Retryable) : IntonerLayoutPreparationResult;
    }

    internal interface IIntonerLayoutPreparer
    {
        Task<IntonerLayoutPreparationResult> PrepareAsync(IntonerLayoutActivationKeyDto activationKey,
            IntonerLayoutSummaryDto summary, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A layout ready to pass to Intoner. Keeps its mod files in the cache until disposed.
    /// Do not dispose it while Intoner still uses those files.
    /// </summary>
    internal sealed class PreparedIntonerLayout : IDisposable
    {
        private FileResourceMaterialization? _resources;

        internal PreparedIntonerLayout(IntonerLayoutRefDto layoutRef, string name,
            ImmutableArray<IntonerApi.WorldObject> objects, ImmutableArray<IntonerApi.TemporaryObjectCollection> collections,
            FileResourceMaterialization resources)
        {
            LayoutRef = layoutRef;
            Name = name;
            Objects = objects;
            Collections = collections;
            _resources = resources;
        }

        internal IntonerLayoutRefDto LayoutRef { get; }
        internal string Name { get; }
        internal ImmutableArray<IntonerApi.WorldObject> Objects { get; }
        internal ImmutableArray<IntonerApi.TemporaryObjectCollection> Collections { get; }

        internal IntonerApi.TemporarySourceApplyRequest CreateSource(string sourceId, Guid sessionId, long revision)
        {
            return new IntonerApi.TemporarySourceApplyRequest(sourceId, sessionId, Name, revision, Objects, Collections);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _resources, null)?.Dispose();
        }
    }

    /// <summary>
    /// Downloads the published layout and any missing mod files, then fills in their local paths.
    /// </summary>
    internal sealed class IntonerLayoutPreparer(IntonerLayoutSnapshotClient snapshots, FileResourceMaterializer resources)
        : IIntonerLayoutPreparer
    {
        public async Task<IntonerLayoutPreparationResult> PrepareAsync(IntonerLayoutActivationKeyDto activationKey,
            IntonerLayoutSummaryDto summary, CancellationToken cancellationToken)
        {
            IntonerLayoutSnapshotDto snapshot;
            ImmutableArray<IntonerApi.WorldObject> objects;
            try
            {
                snapshot = await snapshots.DownloadAsync(summary.LayoutRef, cancellationToken).ConfigureAwait(false);
                objects = IntonerLayoutSourceConverter.ReadObjects(snapshot);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ClassifySnapshotDownloadFailure(ex);
            }

            var ownerUid = activationKey.Kind == IntonerLayoutActivationKind.Pair ? activationKey.Id : null;
            var priority = activationKey.Kind == IntonerLayoutActivationKind.Pair
                ? DownloadPriority.High
                : DownloadPriority.Normal;
            FileResourceMaterialization? files;
            try
            {
                files = await resources.MaterializeAsync(
                        snapshot.Resources.Select(static resource => resource.Blake3Hash), ownerUid, priority,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return new IntonerLayoutPreparationResult.Failure("The Intoner layout's mod files could not be downloaded.",
                    true);
            }

            try
            {
                if (!files.IsComplete)
                {
                    var failures = files.StatusByHash
                        .Where(static item => item.Value != FileResourceMaterializationStatus.Ready)
                        .Select(static item => $"{item.Key} ({item.Value})");
                    var message = $"The Intoner layout has unavailable mod files: {string.Join(", ", failures)}";
                    var forbidden = files.StatusByHash.Values.Any(static status =>
                        status == FileResourceMaterializationStatus.Forbidden);
                    return new IntonerLayoutPreparationResult.Failure(message, !forbidden);
                }

                var collections = IntonerLayoutSourceConverter.ConvertCollections(snapshot.Collections, files.PathsByHash);

                var prepared = new PreparedIntonerLayout(summary.LayoutRef, summary.Name, objects, collections, files);
                files = null;
                return new IntonerLayoutPreparationResult.Success(prepared);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                return new IntonerLayoutPreparationResult.Failure(
                    "The Intoner layout snapshot could not be converted into a temporary source.", false);
            }
            catch (Exception ex)
            {
                return new IntonerLayoutPreparationResult.Failure(ex.Message, true);
            }
            finally
            {
                files?.Dispose();
            }
        }

        internal static IntonerLayoutPreparationResult.Failure ClassifySnapshotDownloadFailure(Exception exception)
        {
            return new IntonerLayoutPreparationResult.Failure(exception.Message,
                exception is not InvalidIntonerLayoutSnapshotException);
        }
    }
}
