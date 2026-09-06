using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.Services.Intoner;
using MessagePack;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutSourceConverterTests
{
    private const string LocalHash =
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    [Fact]
    public void Convert_preserves_intoner_data_and_replaces_resource_paths()
    {
        var snapshot = CreateSnapshot();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LocalHash] = "/receiver/cache/local.tex",
        };
        var content = IntonerLayoutSourceConverter.Convert(snapshot, paths);

        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), content.Objects[0].Id);
        Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), content.Objects[1].Id);

        var collection = Assert.Single(content.Collections);
        Assert.Equal("authored-collection", collection.CollectionId);
        Assert.All(content.Objects, item => Assert.Equal(collection.CollectionId, item.CollectionId));

        var parent = Assert.IsType<IntonerApi.FurnitureModelData>(content.Objects[0].Model.Furniture);
        Assert.Null(parent.AttachmentParentId);
        var child = Assert.IsType<IntonerApi.FurnitureModelData>(content.Objects[1].Model.Furniture);
        Assert.Equal(content.Objects[0].Id, child.AttachmentParentId);

        Assert.Collection(
            collection.Redirects,
            redirect =>
            {
                Assert.Equal(IntonerApi.TemporaryCollectionReplacementKind.GamePath, redirect.Replacement.Kind);
                Assert.Equal("game/default.tex", redirect.Replacement.Path);
                Assert.Empty(redirect.Replacement.Data);
            },
            redirect =>
            {
                Assert.Equal(IntonerApi.TemporaryCollectionReplacementKind.LocalFile, redirect.Replacement.Kind);
                Assert.Equal("/receiver/cache/local.tex", redirect.Replacement.Path);
                Assert.Empty(redirect.Replacement.Data);
            });
    }

    [Fact]
    public void Convert_rejects_a_resource_that_was_not_materialized()
    {
        var snapshot = CreateSnapshot();

        Assert.Throws<InvalidDataException>(() => IntonerLayoutSourceConverter.Convert(
            snapshot,
            new Dictionary<string, string>(StringComparer.Ordinal)));
    }

    private static IntonerLayoutSnapshotDto CreateSnapshot()
    {
        var parentId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var childId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        IntonerApi.WorldObject[] objects =
        [
            Furniture(parentId, null),
            Furniture(childId, parentId),
        ];
        return new IntonerLayoutSnapshotDto(
            IntonerLayoutSnapshotDto.CurrentFormatVersion,
            1,
            0,
            objects.Length,
            MessagePackSerializer.Serialize(objects),
            [new IntonerLayoutLocationDto(1, "World", 2, "Territory", 3, 4, 5, 6)],
            [
                new IntonerLayoutCollectionDto(
                    "authored-collection",
                    "Collection",
                    [
                        new IntonerLayoutCollectionRedirectDto(
                            "requested/game.tex",
                            new IntonerLayoutCollectionReplacementDto(
                                IntonerLayoutCollectionReplacementKind.GamePath,
                                "game/default.tex",
                                string.Empty)),
                        new IntonerLayoutCollectionRedirectDto(
                            "requested/local.tex",
                            new IntonerLayoutCollectionReplacementDto(
                                IntonerLayoutCollectionReplacementKind.LocalAsset,
                                string.Empty,
                                LocalHash)),
                    ]),
            ],
            [
                new IntonerLayoutResourceDto(LocalHash, 10),
            ]);
    }

    private static IntonerApi.WorldObject Furniture(Guid id, Guid? parentId)
        => new(
            id,
            id.ToString("N"),
            IntonerApi.WorldObjectKind.Furniture,
            true,
            new IntonerApi.WorldObjectTransform(
                new IntonerApi.ObjectVector3(1, 2, 3),
                new IntonerApi.ObjectVector3(4, 5, 6),
                new IntonerApi.ObjectVector3(1, 1, 1)),
            DateTime.UnixEpoch,
            new IntonerApi.ObjectLocationData(1, "World", 2, "Territory", 3, 4, 5, 6),
            "authored-collection",
            new IntonerApi.WorldObjectModelData(
                Furniture: new IntonerApi.FurnitureModelData(
                    "bgcommon/hou/test.sgb",
                    new IntonerApi.FurnitureColorData(0, false, default),
                    1f,
                    IntonerApi.ObjectOutlineColor.None,
                    10,
                    20,
                    parentId,
                    null)));
}
