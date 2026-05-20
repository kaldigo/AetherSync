using System.Buffers;
using LightlessSync.FileFormats.Lz4;

namespace LightlessSync.FileFormats.Lls2;

internal static class Lls2ChunkCompressor
{
    private const int MaxWorkerCount = 4;

    private static readonly int WorkerCount = GetWorkerCount();
    private static readonly SemaphoreSlim WorkerSlots = new(WorkerCount, WorkerCount);

    public static int MaxInFlightChunks => WorkerCount;

    public static async Task<Task<EncodedChunk>> StartAsync(
        byte[] rawBuffer,
        int rawLength,
        int maxCompressedSize,
        CancellationToken token)
    {
        await WorkerSlots.WaitAsync(token).ConfigureAwait(false);

        try
        {
            return Task.Run(() =>
            {
                try
                {
                    return Encode(rawBuffer, rawLength, maxCompressedSize);
                }
                finally
                {
                    WorkerSlots.Release();
                }
            });
        }
        catch
        {
            WorkerSlots.Release();
            throw;
        }
    }

    private static EncodedChunk Encode(byte[] rawBuffer, int rawLength, int maxCompressedSize)
    {
        var compressedBuffer = ArrayPool<byte>.Shared.Rent(maxCompressedSize);
        try
        {
            var encoded = Lz4BlockCodec.EncodeWithFastCheck(rawBuffer.AsSpan(0, rawLength), compressedBuffer.AsSpan(0, maxCompressedSize));
            if (encoded.StoresRaw)
            {
                ArrayPool<byte>.Shared.Return(compressedBuffer);
                return new EncodedChunk(rawLength, rawLength, rawBuffer);
            }

            ArrayPool<byte>.Shared.Return(rawBuffer);
            return new EncodedChunk(rawLength, encoded.StoredLength, compressedBuffer);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(compressedBuffer);
            ArrayPool<byte>.Shared.Return(rawBuffer);
            throw;
        }
    }

    private static int GetWorkerCount()
    {
        var processorCount = Math.Max(1, Environment.ProcessorCount);
        return Math.Clamp(processorCount / 2, 1, MaxWorkerCount);
    }

    public sealed class EncodedChunk : IDisposable
    {
        private byte[] _payloadBuffer;

        public EncodedChunk(int rawLength, int storedLength, byte[] payloadBuffer)
        {
            RawLength = rawLength;
            StoredLength = storedLength;
            _payloadBuffer = payloadBuffer;
        }

        public int RawLength { get; }
        public int StoredLength { get; }
        public Memory<byte> Payload => _payloadBuffer.AsMemory(0, StoredLength);

        public void Dispose()
        {
            if (_payloadBuffer.Length == 0)
            {
                return;
            }

            ArrayPool<byte>.Shared.Return(_payloadBuffer);
            _payloadBuffer = Array.Empty<byte>();
        }
    }
}
