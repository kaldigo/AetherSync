using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.Services.Intoner;
using MessagePack;
using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutSnapshotClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshot_reader_accepts_identity_and_brotli_responses(bool useBrotli)
    {
        byte[] snapshotBytes = [1, 2, 3, 4];
        var payload = useBrotli ? Compress(snapshotBytes) : snapshotBytes;
        using var content = new ByteArrayContent(payload);
        if (useBrotli)
            content.Headers.ContentEncoding.Add("br");
        var capabilities = new IntonerLayoutCapabilitiesDto
        {
            MaxCompressedSnapshotBytes = 64,
            MaxDecompressedSnapshotBytes = 64,
        };

        var actual = await IntonerLayoutSnapshotClient.ReadSnapshotBytesAsync(
            content,
            capabilities,
            CancellationToken.None);

        Assert.Equal(snapshotBytes, actual);
    }

    [Fact]
    public async Task Snapshot_reader_rejects_unknown_content_encoding()
    {
        using var content = new ByteArrayContent([1, 2, 3, 4]);
        content.Headers.ContentEncoding.Add("gzip");
        var capabilities = new IntonerLayoutCapabilitiesDto
        {
            MaxCompressedSnapshotBytes = 64,
            MaxDecompressedSnapshotBytes = 64,
        };

        await Assert.ThrowsAsync<InvalidIntonerLayoutSnapshotException>(() =>
            IntonerLayoutSnapshotClient.ReadSnapshotBytesAsync(
                content,
                capabilities,
                CancellationToken.None));
    }

    [Theory]
    [InlineData(EncodedSnapshotListField.Objects, "objects")]
    [InlineData(EncodedSnapshotListField.Locations, "locations")]
    [InlineData(EncodedSnapshotListField.Collections, "collections")]
    [InlineData(EncodedSnapshotListField.Redirects, "redirects")]
    [InlineData(EncodedSnapshotListField.Resources, "mod files")]
    public void Snapshot_codec_rejects_hostile_collection_headers_before_materialization(
        EncodedSnapshotListField oversizedField,
        string expectedField)
    {
        var capabilities = new IntonerLayoutCapabilitiesDto
        {
            MaxObjectCount = 2,
            MaxCollectionCount = 2,
            MaxRedirectCount = 2,
            MaxResourceCount = 2,
        };

        var exception = Assert.Throws<InvalidIntonerLayoutSnapshotException>(() =>
            IntonerLayoutSnapshotCodec.DecodeAndValidate(
                WriteHostileSnapshotHeader(oversizedField),
                capabilities));

        Assert.Contains(expectedField, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Object_count_must_match_the_opaque_object_array()
    {
        var snapshot = new IntonerLayoutSnapshotDto(
            IntonerLayoutSnapshotDto.CurrentFormatVersion,
            1,
            0,
            2,
            MessagePackSerializer.Serialize(new[] { 1 }),
            [],
            [],
            []);
        var capabilities = new IntonerLayoutCapabilitiesDto
        {
            MaxObjectCount = 10,
            MaxCollectionCount = 10,
            MaxRedirectCount = 10,
            MaxResourceCount = 10,
        };

        Assert.Throws<InvalidIntonerLayoutSnapshotException>(
            () => IntonerLayoutSnapshotCodec.EncodeAndValidate(snapshot, capabilities));
    }

    [Fact]
    public void Snapshot_codec_encodes_and_reads_the_same_normalized_snapshot()
    {
        var snapshot = CodecSnapshot();
        var capabilities = CodecCapabilities();

        var (normalized, bytes) = IntonerLayoutSnapshotCodec.EncodeAndValidate(snapshot, capabilities);
        var decoded = IntonerLayoutSnapshotCodec.DecodeAndValidate(bytes, capabilities);

        Assert.Equal("World", normalized.Locations[0].WorldName);
        Assert.Equal(bytes, MessagePackSerializer.Serialize(decoded));
        Assert.Equal(snapshot.ObjectData, decoded.ObjectData);
    }

    [Fact]
    public void Snapshot_codec_rejects_valid_but_unnormalized_received_bytes()
    {
        var bytes = MessagePackSerializer.Serialize(CodecSnapshot());

        var exception = Assert.Throws<InvalidIntonerLayoutSnapshotException>(() =>
            IntonerLayoutSnapshotCodec.DecodeAndValidate(bytes, CodecCapabilities()));

        Assert.Contains("not in normalized form", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Snapshot_codec_rejects_received_object_count_mismatch()
    {
        var snapshot = IntonerLayoutSnapshotNormalizer.Normalize(CodecSnapshot() with { ObjectCount = 2 });

        var exception = Assert.Throws<InvalidIntonerLayoutSnapshotException>(() =>
            IntonerLayoutSnapshotCodec.DecodeAndValidate(MessagePackSerializer.Serialize(snapshot), CodecCapabilities()));

        Assert.Contains("does not match", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Snapshot_codec_enforces_encoded_size_limit()
    {
        var capabilities = CodecCapabilities() with { MaxDecompressedSnapshotBytes = 1 };

        Assert.Throws<IntonerLayoutException>(() =>
            IntonerLayoutSnapshotCodec.EncodeAndValidate(CodecSnapshot(), capabilities));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Oversized_mod_file_error_identifies_the_file_and_size_limit(bool receiving)
    {
        var smallHash = new string('A', 64);
        var oversizedHash = new string('B', 64);
        const string gamePath = "bgcommon/hou/indoor/general/texture/large.tex";
        var snapshot = IntonerLayoutSnapshotNormalizer.Normalize(CodecSnapshot() with
        {
            Resources = [new(smallHash, 50), new(oversizedHash, 200)],
            Collections = [new("collection", "Furniture", [
                new("bgcommon/small.tex", new(IntonerLayoutCollectionReplacementKind.LocalAsset, string.Empty, smallHash)),
                new(gamePath, new(IntonerLayoutCollectionReplacementKind.LocalAsset, string.Empty, oversizedHash)),
            ])],
        });
        var capabilities = CodecCapabilities() with
        {
            MaxIndividualResourceBytes = 100,
            MaxTotalResourceBytes = 1000,
        };

        var exception = Assert.Throws<InvalidIntonerLayoutSnapshotException>(() =>
        {
            if (receiving)
                IntonerLayoutSnapshotCodec.DecodeAndValidate(MessagePackSerializer.Serialize(snapshot), capabilities);
            else
                IntonerLayoutSnapshotCodec.EncodeAndValidate(snapshot, capabilities);
        });

        Assert.Contains(gamePath, exception.Message, StringComparison.Ordinal);
        Assert.Contains(oversizedHash, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(smallHash, exception.Message, StringComparison.Ordinal);
        Assert.Contains("200 bytes", exception.Message, StringComparison.Ordinal);
        Assert.Contains("limit is 100 bytes", exception.Message, StringComparison.Ordinal);
    }

    private static IntonerLayoutSnapshotDto CodecSnapshot()
        => new(IntonerLayoutSnapshotDto.CurrentFormatVersion, 1, 0, 1,
            MessagePackSerializer.Serialize(new[] { 1 }),
            [new(1, " World ", 1, "Territory", 0, 0, 0, 0)], [], []);

    private static IntonerLayoutCapabilitiesDto CodecCapabilities()
        => new()
        {
            MaxObjectCount = 10,
            MaxCollectionCount = 10,
            MaxRedirectCount = 10,
            MaxResourceCount = 10,
            MaxDecompressedSnapshotBytes = 4096,
        };

    [Fact]
    public void Unsupported_snapshot_revision_is_final_while_session_unavailability_is_retryable()
    {
        var unsupported = CodecSnapshot() with
        {
            FormatVersion = IntonerLayoutSnapshotDto.CurrentFormatVersion + 1,
        };

        var invalidRevision = Assert.Throws<InvalidIntonerLayoutSnapshotException>(() =>
            IntonerLayoutSnapshotCodec.DecodeAndValidate(MessagePackSerializer.Serialize(unsupported), CodecCapabilities()));
        var finalFailure = IntonerLayoutPreparer.ClassifySnapshotDownloadFailure(invalidRevision);
        var retryable = IntonerLayoutPreparer.ClassifySnapshotDownloadFailure(
            new IntonerLayoutException("Lightless is not connected."));

        Assert.False(finalFailure.Retryable);
        Assert.Equal(invalidRevision.Message, finalFailure.Message);
        Assert.True(retryable.Retryable);
        Assert.Equal("Lightless is not connected.", retryable.Message);
    }

    [Fact]
    public void Structured_conflict_survives_http_conflict_status()
    {
        var current = new IntonerLayoutSummaryDto(
            new IntonerLayoutRefDto(
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                7,
                1,
                new string('a', 64)),
            "Current",
            null,
            1,
            0,
            0,
            1,
            DateTimeOffset.UnixEpoch,
            IntonerLayoutPublicationAvailability.Available);
        var expected = new IntonerLayoutPublicationMutationResultDto(
            IntonerLayoutPublicationMutationStatus.Conflict,
            current,
            "The publication changed.",
            7);
        var payload = JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web);

        var actual = IntonerLayoutSnapshotClient.ParseMutationResult(
            payload,
            HttpStatusCode.Conflict);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Untyped_http_error_remains_a_transport_failure()
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { Error = "The request body is invalid." },
            JsonSerializerOptions.Web);

        var exception = Assert.Throws<IntonerLayoutException>(() =>
            IntonerLayoutSnapshotClient.ParseMutationResult(
                payload,
                HttpStatusCode.BadRequest));

        Assert.Equal("The request body is invalid.", exception.Message);
    }

    [Fact]
    public void Problem_details_http_status_is_not_a_publication_status()
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { Status = 429, Detail = "Too many requests." }, JsonSerializerOptions.Web);

        var exception = Assert.Throws<IntonerLayoutException>(() =>
            IntonerLayoutSnapshotClient.ParseMutationResult(payload, HttpStatusCode.TooManyRequests));

        Assert.Equal("Too many requests.", exception.Message);
    }

    private static byte[] WriteHostileSnapshotHeader(EncodedSnapshotListField oversizedField)
    {
        const int hostileArray32Count = ushort.MaxValue + 1;
        var output = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(output);
        writer.WriteArrayHeader(8);
        writer.Write(1);
        writer.Write(1);
        writer.Write(0);

        if (oversizedField == EncodedSnapshotListField.Objects)
        {
            writer.Write(3);
            // ReadArrayHeader checks that enough bytes remain for all eight
            // fields, even though the object-count quota rejects before them.
            for (var field = 0; field < 4; field++)
                writer.WriteNil();
            writer.Flush();
            return output.WrittenSpan.ToArray();
        }

        writer.Write(0);
        writer.Write(new byte[] { MessagePackCode.MinFixArray });
        if (oversizedField == EncodedSnapshotListField.Locations)
        {
            WriteNilArray(ref writer, 3);
            writer.Flush();
            return output.WrittenSpan.ToArray();
        }

        writer.WriteArrayHeader(0);
        if (oversizedField == EncodedSnapshotListField.Collections)
        {
            WriteNilArray(ref writer, hostileArray32Count);
            writer.Flush();
            return output.WrittenSpan.ToArray();
        }

        if (oversizedField == EncodedSnapshotListField.Redirects)
        {
            writer.WriteArrayHeader(1);
            writer.WriteArrayHeader(3);
            writer.WriteNil();
            writer.WriteNil();
            WriteNilArray(ref writer, hostileArray32Count);
            writer.Flush();
            return output.WrittenSpan.ToArray();
        }

        writer.WriteArrayHeader(0);
        if (oversizedField == EncodedSnapshotListField.Resources)
        {
            WriteNilArray(ref writer, hostileArray32Count);
            writer.Flush();
            return output.WrittenSpan.ToArray();
        }

        throw new ArgumentOutOfRangeException(nameof(oversizedField));
    }

    private static void WriteNilArray(ref MessagePackWriter writer, int count)
    {
        writer.WriteArrayHeader(count);
        for (var index = 0; index < count; index++)
        {
            writer.WriteNil();
        }
    }

    public enum EncodedSnapshotListField
    {
        Objects,
        Locations,
        Collections,
        Redirects,
        Resources,
    }

    private static byte[] Compress(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            brotli.Write(payload);
        return output.ToArray();
    }
}
