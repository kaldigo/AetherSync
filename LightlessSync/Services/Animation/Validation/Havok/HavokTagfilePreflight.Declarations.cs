namespace LightlessSync.Services.Animation;

internal sealed partial class HavokTagfilePreflight
{
    private static readonly Dictionary<string, (int Version, string Parent, Field[] Fields)> UnusedSchemaShapes = new(StringComparer.Ordinal)
    {
        ["hkaSkeleton"] = (5, "hkReferencedObject", [new("name", 10), new("parentIndices", 18), new("bones", 25, Class: "hkaBone"),
            new("referencePose", 22), new("referenceFloats", 19), new("floatSlots", 26),
            new("localFrames", 25, Class: "hkaSkeletonLocalFrameOnBone"), new("partitions", 25, Class: "hkaSkeletonPartition")]),
        ["hkaBone"] = (0, "void", [new("name", 10), new("lockTranslation", 1)]),
        ["hkaSkeletonLocalFrameOnBone"] = (0, "void", [new("localFrame", 8, Class: "hkLocalFrame"), new("boneIndex", 2)]),
        ["hkLocalFrame"] = (0, "hkReferencedObject", []),
        ["hkaSkeletonPartition"] = (1, "void", [new("name", 10), new("startBoneIndex", 2), new("numBones", 2)]),
        ["hkaBoneAttachment"] = (2, "hkReferencedObject", [new("originalSkeletonName", 10), new("boneFromAttachment", 7),
            new("attachment", 8, Class: "hkReferencedObject"), new("name", 10), new("boneIndex", 2)]),
        ["hkaMeshBinding"] = (3, "hkReferencedObject", [new("mesh", 8, Class: "hkxMesh"), new("originalSkeletonName", 10),
            new("name", 10), new("skeleton", 8, Class: "hkaSkeleton"), new("mappings", 25, Class: "hkaMeshBindingMapping"),
            new("boneFromSkinMeshTransforms", 23)]),
        ["hkaMeshBindingMapping"] = (0, "void", [new("mapping", 18)]),
        ["hkxMesh"] = (1, "hkReferencedObject", [new("sections", 24, Class: "hkxMeshSection"), new("userChannelInfos", 24, Class: "hkxMeshUserChannelInfo")]),
        ["hkxMeshSection"] = (5, "hkReferencedObject", [new("vertexBuffer", 8, Class: "hkxVertexBuffer"),
            new("indexBuffers", 24, Class: "hkxIndexBuffer"), new("material", 8, Class: "hkxMaterial"), new("userChannels", 24, Class: "hkReferencedObject"),
            new("vertexAnimations", 24, Class: "hkxVertexAnimation"), new("linearKeyFrameHints", 19), new("boneMatrixMap", 25, Class: "hkMeshBoneIndexMapping")]),
        ["hkxVertexBuffer"] = (1, "hkReferencedObject", [new("data", 9, Class: "hkxVertexBufferVertexData"), new("desc", 9, Class: "hkxVertexDescription")]),
        ["hkxVertexBufferVertexData"] = (2, "void", [new("vectorData", 18), new("floatData", 18), new("uint32Data", 18),
            new("uint16Data", 18), new("uint8Data", 17), new("numVerts", 2), new("vectorStride", 2), new("floatStride", 2),
            new("uint32Stride", 2), new("uint16Stride", 2), new("uint8Stride", 2)]),
        ["hkxVertexDescription"] = (1, "void", [new("decls", 25, Class: "hkxVertexDescriptionElementDecl")]),
        ["hkxVertexDescriptionElementDecl"] = (4, "void", [new("byteOffset", 2), new("type", 2), new("usage", 2),
            new("byteStride", 2), new("numElements", 1), new("channelID", 10)]),
        ["hkxIndexBuffer"] = (1, "hkReferencedObject", [new("indexType", 2), new("indices16", 18), new("indices32", 18),
            new("vertexBaseOffset", 2), new("length", 2)]),
        ["hkxAttributeHolder"] = (2, "hkReferencedObject", [new("attributeGroups", 25, Class: "hkxAttributeGroup")]),
        ["hkxAttributeGroup"] = (0, "void", [new("name", 10), new("attributes", 25, Class: "hkxAttribute")]),
        ["hkxAttribute"] = (1, "void", [new("name", 10), new("value", 8, Class: "hkReferencedObject")]),
        ["hkxMaterial"] = (5, "hkxAttributeHolder", [new("name", 10), new("stages", 25, Class: "hkxMaterialTextureStage"),
            new("diffuseColor", 4), new("ambientColor", 4), new("specularColor", 4), new("emissiveColor", 4),
            new("subMaterials", 24, Class: "hkxMaterial"), new("extraData", 8, Class: "hkReferencedObject"),
            new("uvMapScale", 35, 2), new("uvMapOffset", 35, 2), new("uvMapRotation", 3), new("uvMapAlgorithm", 2),
            new("specularMultiplier", 3), new("specularExponent", 3), new("transparency", 1), new("userData", 2),
            new("properties", 25, Class: "hkxMaterialProperty")]),
        ["hkxMaterialTextureStage"] = (1, "void", [new("texture", 8, Class: "hkReferencedObject"), new("usageHint", 2), new("tcoordChannel", 2)]),
        ["hkxMaterialProperty"] = (0, "void", [new("key", 2), new("value", 2)]),
        ["hkxVertexAnimation"] = (0, "hkReferencedObject", [new("time", 3), new("vertData", 9, Class: "hkxVertexBuffer"),
            new("vertexIndexMap", 18), new("componentMap", 25, Class: "hkxVertexAnimationUsageMap")]),
        ["hkxVertexAnimationUsageMap"] = (0, "void", [new("use", 2), new("useIndexOrig", 1), new("useIndexLocal", 1)]),
        ["hkMeshBoneIndexMapping"] = (0, "void", [new("mapping", 18)]),
        ["hkxMeshUserChannelInfo"] = (0, "hkxAttributeHolder", [new("name", 10), new("className", 10)]),
    };

    private static SchemaShape CheckUnusedSchemaShape(Schema schema, int inheritedFields)
    {
        if (!UnusedSchemaShapes.TryGetValue(schema.Name, out var expected)) return SchemaShape.Unresearched;

        if (!string.Equals(schema.Parent, expected.Parent, StringComparison.Ordinal)) return SchemaShape.ParentMismatch;

        Field[] fields = expected.Fields;

        if (schema.Version != expected.Version)
        {
            fields = (schema.Name, schema.Version) switch
            {
                ("hkaSkeleton", 3) => fields[..^1],
                ("hkxMeshSection", 2 or 3 or 4) => fields[..(schema.Version + 2)],
                ("hkxVertexBufferVertexData", 0 or 1) => [new("vectorData", schema.Version == 0 ? 20 : 19), new("floatData", 19), .. fields[2..]],
                ("hkxVertexDescriptionElementDecl", 0 or 1 or 2) => fields[..(schema.Version + 3)],
                ("hkxVertexDescriptionElementDecl", 3) => [.. fields[..^1], new("hint", 2)],
                ("hkxMaterial", 2) => [.. fields[..8], fields[^1]],
                ("hkxMaterial", 3) => [.. fields[..14], fields[^1]],
                ("hkxMaterial", 4) => [.. fields[..15], fields[^1]],
                _ => [],
            };

            if (fields.Length == 0) return SchemaShape.VersionMismatch;
        }

        if (inheritedFields < 0 || inheritedFields > schema.Fields.Length
            || !SameFields(schema.Fields.AsSpan(inheritedFields), fields))
            return SchemaShape.FieldMismatch;

        return schema.Version == expected.Version ? SchemaShape.Current : SchemaShape.LegacyDeclaration;
    }
}
