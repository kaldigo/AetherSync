using ASCF;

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

    public static bool MatchesExpectedHash(in ClientAscfResumeValidation local, string expectedHash)
    {
        var storedHash = local.Metadata.StoredHashes.GetHash(ClientAscfOptions.GetRawHashAlgorithm(expectedHash));
        return storedHash is null || HashEquals(storedHash, expectedHash);
    }

    private static bool HashEquals(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
