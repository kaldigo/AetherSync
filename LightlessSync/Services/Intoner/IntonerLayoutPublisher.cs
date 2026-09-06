using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;
using MessagePack;
using System.Collections.Immutable;
using System.Security.Cryptography;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed class IntonerSavedLayoutChangedException(string message) : InvalidOperationException(message);

    internal sealed class PreparedIntonerPublication
    {
        internal PreparedIntonerPublication(ApiConnectionSession session, IntonerLayoutPublicationBindingConfig binding,
            long localSavedLayoutRevision, long expectedServerPublicationRevision, string name, string? description,
            Guid operationId, PreparedIntonerLayoutSnapshot snapshot,
            ImmutableArray<IntonerApi.TemporarySourceBuildDiagnostic> buildDiagnostics)
        {
            Session = session;
            Binding = binding;
            LocalSavedLayoutRevision = localSavedLayoutRevision;
            ExpectedServerPublicationRevision = expectedServerPublicationRevision;
            Name = name;
            Description = description;
            OperationId = operationId;
            Snapshot = snapshot;
            BuildDiagnostics = buildDiagnostics;
        }

        internal ApiConnectionSession Session { get; }
        internal IntonerLayoutPublicationBindingConfig Binding { get; }
        internal IntonerLayoutPublicationTargetDto Target => Binding.Target;
        internal Guid OperationId { get; }
        internal PreparedIntonerLayoutSnapshot Snapshot { get; }

        internal Guid LocalSavedLayoutId => Binding.LocalSavedLayoutId;
        internal long LocalSavedLayoutRevision { get; }
        internal long ExpectedServerPublicationRevision { get; }
        internal string Name { get; }
        internal string? Description { get; }
        internal string SnapshotSha256 => Snapshot.SnapshotSha256;
        internal int ObjectCount => Snapshot.ObjectCount;
        internal int ResourceCount => Snapshot.ResourceHashes.Length;
        internal long TotalResourceBytes => Snapshot.TotalResourceBytes;
        internal int LocationCount => Snapshot.LocationCount;
        internal ImmutableArray<IntonerLayoutLocationDto> AuthoredLocations => Snapshot.AuthoredLocations;
        internal ImmutableArray<IntonerApi.TemporarySourceBuildDiagnostic> BuildDiagnostics { get; }
    }

    internal sealed class PreparedIntonerLayoutSnapshot
    {
        internal PreparedIntonerLayoutSnapshot(byte[] normalizedBytes, string snapshotSha256, string[] resourceHashes,
            int objectCount, long totalResourceBytes, int locationCount,
            ImmutableArray<IntonerLayoutLocationDto> authoredLocations)
        {
            NormalizedBytes = normalizedBytes;
            SnapshotSha256 = snapshotSha256;
            ResourceHashes = resourceHashes;
            ObjectCount = objectCount;
            TotalResourceBytes = totalResourceBytes;
            LocationCount = locationCount;
            AuthoredLocations = authoredLocations;
        }

        internal byte[] NormalizedBytes { get; }
        internal string SnapshotSha256 { get; }
        internal string[] ResourceHashes { get; }
        internal int ObjectCount { get; }
        internal long TotalResourceBytes { get; }
        internal int LocationCount { get; }
        internal ImmutableArray<IntonerLayoutLocationDto> AuthoredLocations { get; }
    }

    /// <summary>
    /// Builds publication previews from Intoner saved layouts and uploads their content.
    /// Both manual and automatic publishing use this workflow.
    /// </summary>
    internal sealed class IntonerLayoutPublisher(
        IIntonerIpcAdapter intoner,
        FileCacheManager fileCache,
        FileUploadManager uploads,
        IntonerLayoutSnapshotClient snapshotClient,
        IntonerLayoutCatalogService catalog,
        IntonerLayoutConfigService configuration,
        ApiController apiController)
    {
        private readonly record struct IndexedLocalResource(string Hash, long RawBytes);

        private static readonly MessagePackSerializerOptions MessagePackOptions =
            MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

        private readonly SemaphoreSlim _mutationGate = new(1, 1);

        public IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot> GetSavedLayouts()
        {
            return intoner.GetSavedLayouts();
        }

        public async Task<IntonerLayoutPublicationMutationResultDto> PublishAsync(ApiConnectionSession session,
            IntonerLayoutPublicationBindingConfig binding, long expectedServerPublicationRevision, string? description,
            CancellationToken cancellationToken)
        {
            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
            var token = operationCts.Token;
            await _mutationGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var prepared = await PrepareAsync(session, binding, expectedServerPublicationRevision, description, token)
                    .ConfigureAwait(false);
                return await PublishPreparedCoreAsync(prepared, token).ConfigureAwait(false);
            }
            finally
            {
                _mutationGate.Release();
            }
        }

        /// <summary>
        /// Builds and validates a preview. Doesn't upload or change things server-side.
        /// </summary>
        internal Task<PreparedIntonerPublication> PrepareAsync(ApiConnectionSession session,
            IntonerLayoutPublicationBindingConfig binding, long expectedServerPublicationRevision, string? description,
            CancellationToken cancellationToken)
        {
            // Perform build off-framework-thread
            return Task.Run(
                () => PrepareCoreAsync(session, binding, expectedServerPublicationRevision, description, cancellationToken),
                cancellationToken);
        }

        private async Task<PreparedIntonerPublication> PrepareCoreAsync(ApiConnectionSession session,
            IntonerLayoutPublicationBindingConfig binding, long expectedServerPublicationRevision, string? description,
            CancellationToken cancellationToken)
        {
            var target = binding.Target;
            var localSavedLayoutId = binding.LocalSavedLayoutId;
            if (localSavedLayoutId == Guid.Empty)
            {
                throw new ArgumentException("A saved Intoner layout must be selected.", nameof(binding));
            }

            if (expectedServerPublicationRevision < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(expectedServerPublicationRevision));
            }

            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
            var token = operationCts.Token;
            token.ThrowIfCancellationRequested();
            RequireCurrentBinding(session, binding);
            var capabilities = session.Connection.ServerCapabilities.IntonerLayouts;
            var unavailableReason = snapshotClient.GetUnavailableReason(session);
            if (unavailableReason is not null)
            {
                throw new IntonerLayoutException(unavailableReason);
            }

            var layoutResult = intoner.GetSavedLayout(localSavedLayoutId);
            var layout = RequireCall(layoutResult, "read the selected Intoner layout") ??
                         throw new InvalidOperationException("The selected Intoner layout no longer exists.");

            var operationId = Guid.NewGuid();
            var buildRequest = new IntonerApi.TemporarySourceBuildRequest($"Lightless.Publish.{operationId:N}",
                Guid.NewGuid(), layout.Name, 1, layout.Content.Objects.Select(static item => item.Object).ToArray());
            var buildCall = await intoner.BuildTemporarySourceAsync(buildRequest, token).ConfigureAwait(false);
            var build = RequireCall(buildCall, "build the selected Intoner layout") ??
                        throw new InvalidOperationException("Intoner returned no source build result.");
            if (!build.IsSuccess || build.Source is null)
            {
                throw new InvalidOperationException(build.Message.Length == 0
                    ? "Intoner could not build the selected layout."
                    : build.Message);
            }

            if (!SameHost(layoutResult.Availability, buildCall.Availability))
            {
                throw new InvalidOperationException("Intoner restarted while the selected layout was being built.");
            }

            var confirmation = RequireCall(intoner.GetSavedLayout(localSavedLayoutId),
                "revalidate the selected Intoner layout");
            if (confirmation is null || confirmation.Revision != layout.Revision)
            {
                throw new IntonerSavedLayoutChangedException(
                    "The selected Intoner layout changed while it was being built. Please publish again.");
            }

            var prepared = BuildSnapshot(build, buildCall.Availability, capabilities, token);
            token.ThrowIfCancellationRequested();
            RequireCurrentBinding(session, binding);
            return new PreparedIntonerPublication(session, binding, layout.Revision, expectedServerPublicationRevision,
                NormalizeName(layout.Name, capabilities.MaxNameCharacters),
                NormalizeDescription(target, description, capabilities.MaxDescriptionCharacters), operationId, prepared,
                build.Diagnostics.ToImmutableArray());
        }

        internal async Task<IntonerLayoutPublicationMutationResultDto> PublishPreparedAsync(
            PreparedIntonerPublication prepared, CancellationToken cancellationToken)
        {
            using var operationCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, prepared.Session.Lifetime);
            await _mutationGate.WaitAsync(operationCts.Token).ConfigureAwait(false);
            try
            {
                return await PublishPreparedCoreAsync(prepared, operationCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _mutationGate.Release();
            }
        }

        private async Task<IntonerLayoutPublicationMutationResultDto> PublishPreparedCoreAsync(
            PreparedIntonerPublication prepared, CancellationToken token)
        {
            var session = prepared.Session;
            token.ThrowIfCancellationRequested();
            RequireCurrentBinding(session, prepared.Binding);

            var layoutCall = intoner.GetSavedLayout(prepared.LocalSavedLayoutId);
            var layout = RequireCall(layoutCall, "revalidate the prepared Intoner layout");
            if (layout is null || layout.Revision != prepared.LocalSavedLayoutRevision)
            {
                throw new IntonerSavedLayoutChangedException(
                    "The selected Intoner layout changed after this publication was prepared. Please build a new preview.");
            }

            token.ThrowIfCancellationRequested();
            var uploadResults = await uploads.EnsureHashesUploadedAsync(prepared.Snapshot.ResourceHashes, [], token)
                .ConfigureAwait(false);
            var failedUpload = prepared.Snapshot.ResourceHashes.FirstOrDefault(hash =>
                !uploadResults.TryGetValue(hash, out var status) || status != FileTransferStatus.Ready);
            if (failedUpload is not null)
            {
                var status = uploadResults.TryGetValue(failedUpload, out var observed)
                    ? observed.ToString()
                    : "missing result";
                throw new InvalidOperationException($"Mod file {failedUpload} was not uploaded ({status}).");
            }

            token.ThrowIfCancellationRequested();
            RequireCurrentBinding(session, prepared.Binding);
            var request = new IntonerLayoutPublishRequestDto(prepared.OperationId,
                prepared.ExpectedServerPublicationRevision, prepared.Name, prepared.Description,
                prepared.Snapshot.NormalizedBytes);
            IntonerLayoutPublicationMutationResultDto result;
            try
            {
                result = await snapshotClient.PublishAsync(session, prepared.Target, request, token).ConfigureAwait(false);
            }
            finally
            {
                InvalidatePublication(session, prepared.Target);
            }

            if (result.Status == IntonerLayoutPublicationMutationStatus.Success)
            {
                configuration.RecordPublication(session.ServiceUri, session.Connection.User.UID, prepared.Target,
                    prepared.LocalSavedLayoutId, prepared.LocalSavedLayoutRevision, prepared.Snapshot.SnapshotSha256,
                    result.CurrentPublicationRevision);
            }

            return result;
        }

        public async Task<IntonerLayoutPublicationMutationResultDto> UnpublishAsync(ApiConnectionSession session,
            IntonerLayoutPublicationTargetDto target, long expectedServerPublicationRevision,
            CancellationToken cancellationToken)
        {
            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Lifetime);
            await _mutationGate.WaitAsync(operationCts.Token).ConfigureAwait(false);
            try
            {
                if (!apiController.IsCurrentConnectionSession(session))
                {
                    throw new IntonerLayoutException("The active Lightless service changed. Please unpublish again.");
                }

                try
                {
                    return await snapshotClient
                        .UnpublishAsync(session, target, expectedServerPublicationRevision, operationCts.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    InvalidatePublication(session, target);
                }
            }
            finally
            {
                _mutationGate.Release();
            }
        }

        private void InvalidatePublication(ApiConnectionSession session, IntonerLayoutPublicationTargetDto target)
        {
            catalog.Invalidate(session, [
                target.Kind == IntonerLayoutPublicationTargetKind.Personal
                    ? new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, session.Connection.User.UID)
                    : new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, target.GroupGID!),
            ]);
        }

        private void RequireCurrentBinding(ApiConnectionSession session, IntonerLayoutPublicationBindingConfig binding)
        {
            if (configuration.GetBinding(session.ServiceUri, session.Connection.User.UID, binding.Target) != binding)
            {
                throw new IntonerSavedLayoutChangedException(
                    "The selected Intoner layout or its last publication changed. Please prepare the publication again.");
            }

            if (!apiController.IsCurrentConnectionSession(session))
            {
                throw new IntonerLayoutException(
                    "The active Lightless service changed. Please prepare the publication again.");
            }
        }

        private PreparedIntonerLayoutSnapshot BuildSnapshot(IntonerApi.TemporarySourceBuildResult build,
            IntonerApi.IntonerApiAvailability availability, IntonerLayoutCapabilitiesDto capabilities,
            CancellationToken token)
        {
            var source = build.Source!;
            var localPaths = source.Collections.SelectMany(static collection => collection.Redirects)
                .Where(static redirect =>
                    redirect.Replacement.Kind == IntonerApi.TemporaryCollectionReplacementKind.LocalFile)
                .Select(static redirect => NormalizeLocalPath(redirect.Replacement.Path))
                .ToHashSet(LocalPathComparer);
            var localResources = ResolveLocalResources(localPaths, token);

            var resourcesByHash = new Dictionary<string, IntonerLayoutResourceDto>(StringComparer.Ordinal);
            foreach (var resource in localResources.Values)
            {
                resourcesByHash.TryAdd(resource.Hash, new IntonerLayoutResourceDto(resource.Hash, resource.RawBytes));
            }

            var collections = new List<IntonerLayoutCollectionDto>(source.Collections.Count);
            foreach (var collection in source.Collections)
            {
                var redirects = new List<IntonerLayoutCollectionRedirectDto>(collection.Redirects.Count);
                foreach (var redirect in collection.Redirects)
                {
                    redirects.Add(new IntonerLayoutCollectionRedirectDto(redirect.RequestedPath,
                        ToSnapshotReplacement(redirect.Replacement, localResources)));
                }

                collections.Add(new IntonerLayoutCollectionDto(collection.CollectionId, collection.Name, redirects));
            }

            var version = availability.Info?.Version ??
                          throw new InvalidOperationException(
                              "Intoner did not report an API version for the completed source build.");
            var objectData = MessagePackSerializer.Serialize(source.Objects.ToArray(), MessagePackOptions);
            var authoredLocations = source.Objects.Select(static item => item.CreatedIn)
                .DistinctBy(static location => (location.WorldId, location.TerritoryId, location.DivisionId, location.WardId,
                    location.HouseId, location.RoomId))
                .Select(static location => new IntonerLayoutLocationDto(location.WorldId, location.WorldName,
                    location.TerritoryId, location.TerritoryName, location.DivisionId, location.WardId, location.HouseId,
                    location.RoomId))
                .ToList();
            var snapshot = new IntonerLayoutSnapshotDto(IntonerLayoutSnapshotDto.CurrentFormatVersion,
                version.Breaking, version.Feature, source.Objects.Count, objectData, authoredLocations, collections,
                resourcesByHash.Values.ToList());
            var (normalized, normalizedBytes) = IntonerLayoutSnapshotCodec.EncodeAndValidate(snapshot, capabilities);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(normalizedBytes));
            var resourceHashes = normalized.Resources.Select(static resource => resource.Blake3Hash).ToArray();
            var normalizedLocations = normalized.Locations.ToImmutableArray();

            return new PreparedIntonerLayoutSnapshot(normalizedBytes, sha256, resourceHashes, normalized.ObjectCount,
                normalized.Resources.Sum(static resource => resource.RawBytes), normalizedLocations.Length,
                normalizedLocations);
        }

        private static IntonerLayoutCollectionReplacementDto ToSnapshotReplacement(
            IntonerApi.TemporaryCollectionReplacement replacement,
            IReadOnlyDictionary<string, IndexedLocalResource> localResources)
        {
            switch (replacement.Kind)
            {
                case IntonerApi.TemporaryCollectionReplacementKind.GamePath:
                    return new IntonerLayoutCollectionReplacementDto(IntonerLayoutCollectionReplacementKind.GamePath,
                        replacement.Path, string.Empty);
                case IntonerApi.TemporaryCollectionReplacementKind.LocalFile:
                    {
                        var path = NormalizeLocalPath(replacement.Path);
                        var resource = localResources[path];
                        return new IntonerLayoutCollectionReplacementDto(IntonerLayoutCollectionReplacementKind.LocalAsset,
                            string.Empty, resource.Hash);
                    }
                default:
                    throw new InvalidDataException("Intoner returned an unsupported collection replacement kind.");
            }
        }

        private IReadOnlyDictionary<string, IndexedLocalResource> ResolveLocalResources(IReadOnlyCollection<string> paths,
            CancellationToken token)
        {
            var orderedPaths = paths.Order(LocalPathComparer).ToArray();
            var hashesByPath = fileCache.GetFileHashesByPaths(orderedPaths, token);
            var resources = new Dictionary<string, IndexedLocalResource>(orderedPaths.Length, LocalPathComparer);
            foreach (var path in orderedPaths)
            {
                if (!hashesByPath.TryGetValue(path, out var hash) ||
                    !FileCacheKey.TryNormalizeHash(hash, out var normalizedHash) ||
                    normalizedHash.Length != IntonerLayoutSnapshotNormalizer.Blake3HexLength)
                {
                    throw new IOException($"Lightless could not resolve the Intoner mod file '{path}' to a BLAKE3 hash.");
                }

                var indexedFile = fileCache.GetFileCacheByHash(normalizedHash);
                if (indexedFile?.Size is not long rawBytes)
                {
                    throw new IOException($"The indexed Intoner mod file '{path}' is no longer available.");
                }

                resources.Add(path, new IndexedLocalResource(normalizedHash, rawBytes));
            }

            return resources;
        }

        private static T? RequireCall<T>(IntonerIpcCallResult<T> result, string operation)
        {
            return result.IsSuccess
                ? result.Value
                : throw new InvalidOperationException(result.Message.Length == 0
                    ? $"Intoner is unavailable and could not {operation}."
                    : $"Intoner could not {operation}: {result.Message}");
        }

        private static bool SameHost(IntonerApi.IntonerApiAvailability left, IntonerApi.IntonerApiAvailability right)
        {
            return left.IsAvailable && right.IsAvailable && left.Info!.InstanceId == right.Info!.InstanceId;
        }

        private static string NormalizeLocalPath(string path)
        {
            return Path.GetFullPath(path.Trim());
        }

        private static StringComparer LocalPathComparer =>
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static string NormalizeName(string value, int maximumCharacters)
        {
            var name = value.Trim();
            if (name.Length == 0 || maximumCharacters <= 0 || name.Length > maximumCharacters)
            {
                throw new InvalidOperationException("The selected Intoner layout name exceeds the server limit.");
            }

            return name;
        }

        private static string? NormalizeDescription(IntonerLayoutPublicationTargetDto target, string? description,
            int maximumCharacters)
        {
            if (target.Kind == IntonerLayoutPublicationTargetKind.Personal)
            {
                return null;
            }

            var normalized = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (normalized is not null && (maximumCharacters <= 0 || normalized.Length > maximumCharacters))
            {
                throw new InvalidOperationException("The Intoner layout description exceeds the server limit.");
            }

            return normalized;
        }
    }
}