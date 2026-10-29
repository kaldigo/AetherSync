using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner.Snapshot;
using System.Collections.Immutable;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    /// <summary>
    /// Converts a checked snapshot into Intoner objects and collections using the supplied local paths.
    /// Does not download or pin files, or choose the source ID, session, or revision.
    /// </summary>
    internal static class IntonerLayoutSourceConverter
    {
        internal static ImmutableArray<IntonerApi.WorldObject> ReadObjects(IntonerLayoutSnapshotDto snapshot)
        {
            try
            {
                return IntonerApi.WorldObjectSerializer.Deserialize(snapshot.ObjectData,
                    new(snapshot.IntonerApiBreakingVersion, snapshot.IntonerApiFeatureVersion)).ToImmutableArray();
            }
            catch (NotSupportedException ex)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "This layout requires a different Intoner API version. Update Intoner and Lightless before loading it.", ex);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidIntonerLayoutSnapshotException("The Intoner layout contains invalid object data.", ex);
            }
        }

        internal static ImmutableArray<IntonerApi.TemporaryObjectCollection> ConvertCollections(
            IReadOnlyList<IntonerLayoutCollectionDto> collections, IReadOnlyDictionary<string, string> pathsByHash)
            => collections.Select(collection => ConvertCollection(collection, pathsByHash)).ToImmutableArray();

        private static IntonerApi.TemporaryObjectCollection ConvertCollection(IntonerLayoutCollectionDto collection,
            IReadOnlyDictionary<string, string> pathsByHash)
        {
            return new IntonerApi.TemporaryObjectCollection(collection.CollectionId, collection.Name,
                collection.Redirects.Select(redirect => new IntonerApi.TemporaryObjectCollectionRedirect(
                        redirect.RequestedGamePath, ConvertReplacement(redirect.Replacement, pathsByHash)))
                    .ToArray());
        }

        private static IntonerApi.TemporaryCollectionReplacement ConvertReplacement(
            IntonerLayoutCollectionReplacementDto replacement, IReadOnlyDictionary<string, string> pathsByHash)
        {
            return replacement.Kind switch
            {
                IntonerLayoutCollectionReplacementKind.GamePath => new IntonerApi.TemporaryCollectionReplacement
                {
                    Kind = IntonerApi.TemporaryCollectionReplacementKind.GamePath, Path = replacement.GamePath,
                },
                IntonerLayoutCollectionReplacementKind.LocalAsset => new IntonerApi.TemporaryCollectionReplacement
                {
                    Kind = IntonerApi.TemporaryCollectionReplacementKind.LocalFile,
                    Path = RequireResourcePath(replacement.Blake3Hash, pathsByHash),
                },
                _ => throw new InvalidDataException("The snapshot contains an unknown collection replacement kind."),
            };
        }

        private static string RequireResourcePath(string hash, IReadOnlyDictionary<string, string> pathsByHash)
        {
            return pathsByHash.TryGetValue(hash, out var path)
                ? path
                : throw new InvalidDataException($"Mod file {hash} is not available locally.");
        }
    }
}
