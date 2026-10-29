using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner.Snapshot;

namespace LightlessSync.Services.Intoner
{
    /// <summary>
    /// Applies client error handling to shared snapshot validation.
    /// Received snapshots must retain their original normalized bytes.
    /// </summary>
    internal static class IntonerLayoutSnapshotCodec
    {
        internal static (IntonerLayoutSnapshotDto Snapshot, byte[] Bytes) EncodeAndValidate(
            IntonerLayoutSnapshotDto snapshot, IntonerLayoutCapabilitiesDto capabilities)
        {
            try
            {
                var document = IntonerLayoutSnapshotSerializer.Encode(snapshot, capabilities);
                return (document.Snapshot, document.Bytes);
            }
            catch (IntonerLayoutSnapshotContractException exception)
            {
                throw new InvalidIntonerLayoutSnapshotException(exception.Message, exception);
            }
        }

        internal static IntonerLayoutSnapshotDocument DecodeAndValidate(byte[] snapshotBytes,
            IntonerLayoutCapabilitiesDto capabilities)
        {
            try
            {
                var document = IntonerLayoutSnapshotSerializer.Decode(snapshotBytes, capabilities);
                if (!snapshotBytes.AsSpan().SequenceEqual(document.Bytes))
                    throw new InvalidIntonerLayoutSnapshotException("The Intoner snapshot bytes are not in normalized form.");
                return document;
            }
            catch (Exception exception) when (exception is IntonerLayoutSnapshotContractException or NotSupportedException)
            {
                throw new InvalidIntonerLayoutSnapshotException(exception.Message, exception);
            }
        }
    }
}
