using Blake3;
using LightlessSync.Utils;
using System.Security.Cryptography;

namespace LightlessSync.FileFormats.Shared;

internal static class FileContentHash
{
    public static string ComputeBufferHash(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
    {
        switch (algo)
        {
            case Crypto.HashAlgo.Blake3:
                using (var hasher = Hasher.New())
                {
                    hasher.Update(data);
                    return hasher.Finalize().ToString();
                }
            case Crypto.HashAlgo.Sha1:
                return Convert.ToHexString(SHA1.HashData(data));
            default:
                throw new ArgumentOutOfRangeException(nameof(algo), algo, null);
        }
    }

    public static async Task<string> ComputeStreamHashAsync(Stream stream, byte[] buffer, long remaining, Crypto.HashAlgo algo, CancellationToken token)
    {
        return algo switch
        {
            Crypto.HashAlgo.Blake3 => await ComputeBlake3FromStreamAsync(stream, buffer, remaining, token).ConfigureAwait(false),
            Crypto.HashAlgo.Sha1 => await ComputeSha1FromStreamAsync(stream, buffer, remaining, token).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null)
        };
    }

    private static async Task<string> ComputeBlake3FromStreamAsync(Stream stream, byte[] buffer, long remaining, CancellationToken token)
    {
        using var hasher = Hasher.New();
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            hasher.Update(buffer.AsSpan(0, read));
            remaining -= read;
        }

        return hasher.Finalize().ToString();
    }

    private static async Task<string> ComputeSha1FromStreamAsync(Stream stream, byte[] buffer, long remaining, CancellationToken token)
    {
        using var sha1 = SHA1.Create();
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            sha1.TransformBlock(buffer, 0, read, outputBuffer: null, 0);
            remaining -= read;
        }

        sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha1.Hash!);
    }
}
