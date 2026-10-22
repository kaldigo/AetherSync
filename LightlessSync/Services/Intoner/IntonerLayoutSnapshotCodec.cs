using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner.Snapshot;
using MessagePack;

namespace LightlessSync.Services.Intoner
{
    /// <summary>
    /// Reads and writes the snapshot. Checks encoded sizes before deserializing,
    /// then validates the fields, limits, and normalized encoding.
    /// Does not handle HTTP or convert the snapshot into Intoner objects.
    /// </summary>
    internal static class IntonerLayoutSnapshotCodec
    {
        private static readonly MessagePackSerializerOptions MessagePackOptions =
            MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

        internal static (IntonerLayoutSnapshotDto Snapshot, byte[] Bytes) EncodeAndValidate(
            IntonerLayoutSnapshotDto snapshot, IntonerLayoutCapabilitiesDto capabilities)
        {
            var normalized = IntonerLayoutSnapshotNormalizer.Normalize(snapshot);
            ValidateSnapshotQuotas(normalized, capabilities);
            var normalizedBytes = MessagePackSerializer.Serialize(normalized, MessagePackOptions);
            if (normalizedBytes.Length > capabilities.MaxDecompressedSnapshotBytes)
            {
                throw new IntonerLayoutException("The Intoner layout snapshot exceeds the server's size limit.");
            }

            return (normalized, normalizedBytes);
        }

        internal static IntonerLayoutSnapshotDto DecodeAndValidate(byte[] snapshotBytes,
            IntonerLayoutCapabilitiesDto capabilities)
        {
            PreflightCollectionBounds(snapshotBytes, capabilities);

            IntonerLayoutSnapshotDto snapshot;
            try
            {
                snapshot = MessagePackSerializer.Deserialize<IntonerLayoutSnapshotDto>(snapshotBytes,
                    MessagePackOptions);
            }
            catch (Exception ex) when (ex is MessagePackSerializationException or InvalidOperationException)
            {
                throw new InvalidIntonerLayoutSnapshotException("The Intoner snapshot is not valid MessagePack.", ex);
            }

            IntonerLayoutSnapshotDto normalized;
            try
            {
                normalized = IntonerLayoutSnapshotNormalizer.Normalize(snapshot);
            }
            catch (IntonerLayoutSnapshotContractException ex)
            {
                throw new InvalidIntonerLayoutSnapshotException("The Intoner snapshot contains invalid fields.", ex);
            }

            try
            {
                ValidateSnapshotQuotas(normalized, capabilities);
            }
            catch (OverflowException ex)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The Intoner layout's mod-file totals exceed the supported numeric range.", ex);
            }

            var normalizedBytes = MessagePackSerializer.Serialize(normalized, MessagePackOptions);
            if (!snapshotBytes.AsSpan().SequenceEqual(normalizedBytes))
            {
                throw new InvalidIntonerLayoutSnapshotException("The Intoner snapshot bytes are not in normalized form.");
            }

            return normalized;
        }

        private static void ValidateSnapshotQuotas(IntonerLayoutSnapshotDto snapshot,
            IntonerLayoutCapabilitiesDto capabilities)
        {
            if (snapshot.IntonerApiBreakingVersion != global::Intoner.Objects.Api.ObjectApiVersions.Breaking
                || snapshot.IntonerApiFeatureVersion > global::Intoner.Objects.Api.ObjectApiVersions.Feature)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "This layout requires a different Intoner API version. Update Intoner and Lightless before loading it.");
            }

            var redirectCount = snapshot.Collections.Sum(static collection => collection.Redirects.Count);
            var totalResourceBytes = snapshot.Resources.Sum(static resource => resource.RawBytes);

            RequireCount(snapshot.ObjectCount, capabilities.MaxObjectCount, "objects");
            ValidateObjectData(snapshot.ObjectData, snapshot.ObjectCount);
            RequireCount(snapshot.Locations.Count, capabilities.MaxObjectCount, "locations");
            RequireCount(snapshot.Collections.Count, capabilities.MaxCollectionCount, "collections");
            RequireCount(redirectCount, capabilities.MaxRedirectCount, "redirects");
            RequireCount(snapshot.Resources.Count, capabilities.MaxResourceCount, "mod files");
            var oversizedResource = snapshot.Resources.Find(resource => resource.RawBytes > capabilities.MaxIndividualResourceBytes);
            if (oversizedResource is not null)
            {
                var gamePath = snapshot.Collections.SelectMany(static collection => collection.Redirects)
                    .First(redirect => string.Equals(redirect.Replacement.Blake3Hash, oversizedResource.Blake3Hash, StringComparison.Ordinal))
                    .RequestedGamePath;
                throw new InvalidIntonerLayoutSnapshotException(
                    $"The mod file replacing '{gamePath}' (BLAKE3 {oversizedResource.Blake3Hash}) is "
                    + $"{oversizedResource.RawBytes:N0} bytes; the server's per-file limit is "
                    + $"{capabilities.MaxIndividualResourceBytes:N0} bytes.");
            }

            if (totalResourceBytes > capabilities.MaxTotalResourceBytes)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The Intoner layout exceeds the server's total mod-file size limit.");
            }
        }

        private static void RequireCount(int count, int maximum, string label)
        {
            if (maximum <= 0 || count > maximum)
            {
                throw new InvalidIntonerLayoutSnapshotException($"The Intoner layout exceeds the server's {label} limit.");
            }
        }

        private static void ValidateObjectData(byte[] data, int expectedCount)
        {
            try
            {
                var reader = new MessagePackReader(data);
                var count = reader.ReadArrayHeader();
                if (count != expectedCount)
                {
                    throw new InvalidIntonerLayoutSnapshotException("The Intoner object count does not match its data.");
                }

                for (var index = 0; index < count; index++)
                {
                    reader.Skip();
                }

                if (!reader.End)
                {
                    throw new InvalidIntonerLayoutSnapshotException("The Intoner object data contains trailing values.");
                }
            }
            catch (Exception exception) when (exception is MessagePackSerializationException
                                                  or EndOfStreamException
                                                  or InvalidOperationException
                                                  or ArgumentException)
            {
                throw new InvalidIntonerLayoutSnapshotException("The Intoner object data is not a MessagePack array.",
                    exception);
            }
        }

        // Check collection sizes before MessagePack allocates memory for their contents.
        private static void PreflightCollectionBounds(ReadOnlyMemory<byte> encodedSnapshot,
            IntonerLayoutCapabilitiesDto capabilities)
        {
            try
            {
                var reader = new MessagePackReader(encodedSnapshot);
                if (reader.ReadArrayHeader() != 8)
                {
                    throw new InvalidIntonerLayoutSnapshotException("The snapshot must contain eight fields.");
                }

                for (var field = 0; field < 3; field++)
                {
                    reader.Skip();
                }

                var objectCount = reader.ReadInt32();
                if (objectCount < 0 || capabilities.MaxObjectCount <= 0 || objectCount > capabilities.MaxObjectCount)
                {
                    throw new InvalidIntonerLayoutSnapshotException(
                        $"The Intoner snapshot exceeds the server's objects limit ({capabilities.MaxObjectCount}).");
                }

                reader.Skip();

                var locationCount = ReadBoundedArrayHeader(ref reader, capabilities.MaxObjectCount, "locations");
                SkipItems(ref reader, locationCount);

                var collectionCount = ReadBoundedArrayHeader(ref reader, capabilities.MaxCollectionCount, "collections");
                long redirectCount = 0;
                for (var index = 0; index < collectionCount; index++)
                {
                    if (reader.ReadArrayHeader() != 3)
                    {
                        throw new InvalidIntonerLayoutSnapshotException(
                            "Each snapshot collection must contain three fields.");
                    }

                    reader.Skip();
                    reader.Skip();
                    var redirectsInCollection = reader.ReadArrayHeader();
                    redirectCount = checked(redirectCount + redirectsInCollection);
                    if (capabilities.MaxRedirectCount <= 0 || redirectCount > capabilities.MaxRedirectCount)
                    {
                        throw new InvalidIntonerLayoutSnapshotException(
                            $"The Intoner snapshot exceeds the server's redirects limit ({capabilities.MaxRedirectCount}).");
                    }

                    SkipItems(ref reader, redirectsInCollection);
                }

                var resourceCount = ReadBoundedArrayHeader(ref reader, capabilities.MaxResourceCount, "mod files");
                SkipItems(ref reader, resourceCount);

                if (!reader.End)
                {
                    throw new InvalidIntonerLayoutSnapshotException(
                        "The snapshot contains trailing MessagePack data.");
                }
            }
            catch (OverflowException exception)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    "The Intoner snapshot redirect count exceeds the supported numeric range.", exception);
            }
            catch (Exception exception) when (exception is MessagePackSerializationException
                                                  or EndOfStreamException
                                                  or InvalidOperationException
                                                  or ArgumentException)
            {
                throw new InvalidIntonerLayoutSnapshotException("The Intoner snapshot is not valid MessagePack.", exception);
            }
        }

        private static int ReadBoundedArrayHeader(ref MessagePackReader reader, int maximumCount, string field)
        {
            var count = reader.ReadArrayHeader();
            if (maximumCount <= 0 || count > maximumCount)
            {
                throw new InvalidIntonerLayoutSnapshotException(
                    $"The Intoner snapshot exceeds the server's {field} limit ({maximumCount}).");
            }

            return count;
        }

        private static void SkipItems(ref MessagePackReader reader, int count)
        {
            for (var index = 0; index < count; index++)
            {
                reader.Skip();
            }
        }
    }
}
