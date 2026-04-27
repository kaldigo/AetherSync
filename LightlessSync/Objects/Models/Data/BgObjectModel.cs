using System.Numerics;

namespace LightlessSync.Objects.Models;

internal sealed record BgObjectModel : ObjectData
{
    public string ModelPath { get; init; } = string.Empty;
    public float Transparency { get; init; }
    public Vector4 DyeColor { get; init; } = Vector4.One;
    public bool IsCoveredFromRain { get; init; }

    public bool NeedsVisualState(BgObjectModel? previousModel)
    {
        if (Transparency != 0f || DyeColor != Vector4.One || IsCoveredFromRain)
        {
            return true;
        }

        return previousModel is not null
            && (previousModel.Transparency != Transparency
                || previousModel.DyeColor != DyeColor
                || previousModel.IsCoveredFromRain != IsCoveredFromRain);
    }
}
