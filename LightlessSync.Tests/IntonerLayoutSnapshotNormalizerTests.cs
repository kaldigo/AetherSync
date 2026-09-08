using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner.Snapshot;
using MessagePack;
using System.Security.Cryptography;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutSnapshotNormalizerTests
{
    private const string HashA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string HashB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    [Fact]
    public void Normalization_orders_lightless_metadata_without_changing_intoner_data()
    {
        var objectData = ObjectData(2);
        var snapshot = ValidSnapshot(
            objectData,
            [
                new IntonerLayoutLocationDto(2, " World 2 ", 2, " Territory 2 ", 0, 0, 0, 0),
                new IntonerLayoutLocationDto(1, " World 1 ", 1, " Territory 1 ", 0, 0, 0, 0),
            ],
            [
                new IntonerLayoutResourceDto(HashB.ToLowerInvariant(), 20),
                new IntonerLayoutResourceDto(HashA.ToLowerInvariant(), 10),
            ]);

        var normalized = IntonerLayoutSnapshotNormalizer.Normalize(snapshot);

        Assert.Same(objectData, normalized.ObjectData);
        Assert.Equal([1u, 2u], normalized.Locations.Select(static item => item.TerritoryId));
        Assert.Equal("World 1", normalized.Locations[0].WorldName);
        Assert.Equal([HashA, HashB], normalized.Resources.Select(static item => item.Blake3Hash));
        Assert.Equal("chara/example/a.tex", normalized.Collections[0].Redirects[0].RequestedGamePath);
        Assert.Equal("chara/example/b.tex", normalized.Collections[0].Redirects[1].RequestedGamePath);
        Assert.Equal(HashB, normalized.Collections[0].Redirects[1].Replacement.Blake3Hash);
    }

    [Fact]
    public void Normalized_messagepack_is_stable()
    {
        var first = IntonerLayoutSnapshotNormalizer.Normalize(ValidSnapshot(
            ObjectData(1),
            [new IntonerLayoutLocationDto(1, "World", 1, "Territory", 0, 0, 0, 0)],
            [new IntonerLayoutResourceDto(HashA, 10), new IntonerLayoutResourceDto(HashB, 20)]));
        var second = IntonerLayoutSnapshotNormalizer.Normalize(ValidSnapshot(
            ObjectData(1),
            [new IntonerLayoutLocationDto(1, "World", 1, "Territory", 0, 0, 0, 0)],
            [new IntonerLayoutResourceDto(HashB, 20), new IntonerLayoutResourceDto(HashA, 10)]));

        var firstDigest = SHA256.HashData(MessagePackSerializer.Serialize(first));
        var secondDigest = SHA256.HashData(MessagePackSerializer.Serialize(second));

        Assert.Equal(firstDigest, secondDigest);
    }

    [Fact]
    public void Location_metadata_is_sorted_and_deduplicated_after_text_normalization()
    {
        var objectData = ObjectData(1);
        var location = new IntonerLayoutLocationDto(1, "World", 1, "Territory", 0, 0, 0, 0);
        List<IntonerLayoutLocationDto> locations =
        [
            location with { WorldId = 2 },
            location with { TerritoryId = 2 },
            location with { DivisionId = 1 },
            location with { WardId = 1 },
            location with { HouseId = 1 },
            location with { RoomId = 1 },
            location,
            location with { WorldName = " World ", TerritoryName = " Territory " },
        ];
        var snapshot = ValidSnapshot(objectData, locations,
            [new IntonerLayoutResourceDto(HashA, 10), new IntonerLayoutResourceDto(HashB, 20)]);

        var first = IntonerLayoutSnapshotNormalizer.Normalize(snapshot);
        var second = IntonerLayoutSnapshotNormalizer.Normalize(snapshot with
        {
            Locations = locations.AsEnumerable().Reverse().ToList(),
        });

        Assert.Same(objectData, first.ObjectData);
        Assert.Equal(7, first.Locations.Count);
        Assert.Equal(location, first.Locations[0]);
        Assert.Equal(location with { RoomId = 1 }, first.Locations[1]);
        Assert.Equal(MessagePackSerializer.Serialize(first), MessagePackSerializer.Serialize(second));
    }

    [Fact]
    public void Duplicate_redirects_and_resource_set_mismatches_are_rejected()
    {
        var snapshot = ValidSnapshot(
            ObjectData(1),
            [],
            [new IntonerLayoutResourceDto(HashA, 10), new IntonerLayoutResourceDto(HashB, 20)]);
        snapshot.Collections[0].Redirects.Add(snapshot.Collections[0].Redirects[0]);

        Assert.Throws<IntonerLayoutSnapshotContractException>(
            () => IntonerLayoutSnapshotNormalizer.Normalize(snapshot));

        snapshot = ValidSnapshot(
            ObjectData(1),
            [],
            [new IntonerLayoutResourceDto(HashA, 10)]);
        Assert.Throws<IntonerLayoutSnapshotContractException>(
            () => IntonerLayoutSnapshotNormalizer.Normalize(snapshot));
    }

    [Theory]
    [InlineData("/home/alice/mod.tex")]
    [InlineData("\\\\server\\share\\mod.tex")]
    [InlineData("\\rooted\\mod.tex")]
    public void Rooted_paths_are_rejected(string rootedPath)
    {
        var snapshot = ValidSnapshot(
            ObjectData(1),
            [],
            [new IntonerLayoutResourceDto(HashA, 10), new IntonerLayoutResourceDto(HashB, 20)]);
        snapshot.Collections[0].Redirects[0] = snapshot.Collections[0].Redirects[0] with
        {
            RequestedGamePath = rootedPath,
        };

        Assert.Throws<IntonerLayoutSnapshotContractException>(
            () => IntonerLayoutSnapshotNormalizer.Normalize(snapshot));
    }

    private static IntonerLayoutSnapshotDto ValidSnapshot(
        byte[] objectData,
        List<IntonerLayoutLocationDto> locations,
        List<IntonerLayoutResourceDto> resources)
        => new(
            IntonerLayoutSnapshotDto.CurrentFormatVersion,
            1,
            0,
            new MessagePackReader(objectData).ReadArrayHeader(),
            objectData,
            locations,
            [
                new IntonerLayoutCollectionDto(
                    "collection",
                    " Collection ",
                    [
                        new IntonerLayoutCollectionRedirectDto(
                            "chara\\example\\a.tex",
                            new IntonerLayoutCollectionReplacementDto(
                                IntonerLayoutCollectionReplacementKind.LocalAsset,
                                string.Empty,
                                HashA.ToLowerInvariant())),
                        new IntonerLayoutCollectionRedirectDto(
                            "chara/example/b.tex",
                            new IntonerLayoutCollectionReplacementDto(
                                IntonerLayoutCollectionReplacementKind.LocalAsset,
                                string.Empty,
                                HashB.ToLowerInvariant())),
                    ])
            ],
            resources);

    private static byte[] ObjectData(int count)
        => MessagePackSerializer.Serialize(Enumerable.Range(0, count).ToArray());
}
