using ASCF;
using LightlessSync.API.Dto.Files;

namespace LightlessSync.FileFormats.Ascf;

internal readonly record struct ClientAscfResumeValidation(
    AscfFileMetadata Metadata,
    AscfPartialValidationResult Partial)
{
    public long ResumeOffset => Partial.NextEncodedOffset;
}

internal static class ClientAscfResumeValidator
{
    public static async Task<ClientAscfResumeValidation> ValidateLocalAsync(
        string path,
        CancellationToken token)
    {
        var partial = await AscfFileReader
            .ValidatePartialFileAsync(path, ClientAscfOptions.Reader, token)
            .ConfigureAwait(false);
        if (!partial.HeaderValid || partial.IsCorrupt)
        {
            throw new InvalidDataException("The partial ASCF download is invalid.");
        }

        var metadata = await AscfFileReader
            .ReadPartialMetadataAsync(path, ClientAscfOptions.Reader, token)
            .ConfigureAwait(false);
        return new ClientAscfResumeValidation(metadata, partial);
    }

    public static bool MatchesRemote(
        in ClientAscfResumeValidation local,
        AscfResumeDto remote,
        string expectedHash)
    {
        var metadata = local.Metadata;
        var partial = local.Partial;
        var hashes = metadata.StoredHashes;

        return remote.StreamId != Guid.Empty
            && remote.StreamId == metadata.StreamId
            && remote.RawSize == metadata.RawSize
            && remote.EncodedSize == metadata.EncodedSize
            && remote.RawChunkSize == metadata.RawChunkSize
            && remote.ChunkCount == metadata.ChunkCount
            && HashEquals(remote.Blake3Hash, hashes.Blake3)
            && HashEquals(remote.StorageHash, hashes.Blake3)
            && HashEquals(remote.Sha1Hash, hashes.Sha1)
            && HashEquals(remote.Hash, expectedHash)
            && ExpectedHashMatchesStoredHash(expectedHash, hashes)
            && remote.RequestedEncodedBytes == partial.NextEncodedOffset
            && remote.NextChunkIndex == partial.NextChunkIndex
            && remote.NextEncodedOffset == partial.NextEncodedOffset
            && remote.NextRawOffset == partial.NextRawOffset
            && remote.IsComplete == partial.IsComplete
            && (remote.IsComplete || remote.CanResume);
    }

    private static bool ExpectedHashMatchesStoredHash(string expectedHash, AscfRawHashes hashes)
    {
        var storedHash = hashes.GetHash(ClientAscfOptions.GetRawHashAlgorithm(expectedHash));
        return storedHash is null || HashEquals(storedHash, expectedHash);
    }

    private static bool HashEquals(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
