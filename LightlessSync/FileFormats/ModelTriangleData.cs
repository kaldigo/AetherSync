using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace LightlessSync.FileFormats
{
    /// <summary> LOD0 triangle counts grouped by the attributes required to draw them </summary>
    public sealed record ModelTriangleData(ImmutableArray<string> Attributes, ImmutableArray<ModelTrianglePart> Parts)
    {
        [JsonIgnore]
        public long Total => CountActive(uint.MaxValue);

        public long CountActive(uint enabledMask)
        {
            long triangles = 0;
            foreach (ModelTrianglePart part in Parts)
            {
                if ((part.AttributeMask & enabledMask) == part.AttributeMask)
                    triangles += part.Triangles;
            }

            return triangles;
        }

        public bool HasSameAttributes(ModelTriangleData other)
            => Attributes.AsSpan().SequenceEqual(other.Attributes.AsSpan());
    }

    /// <summary> triangles sharing the same required attribute mask </summary>
    public readonly record struct ModelTrianglePart(uint AttributeMask, long Triangles);
}
