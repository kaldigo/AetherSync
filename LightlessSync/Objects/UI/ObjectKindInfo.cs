using LightlessSync.Objects.Models;

namespace LightlessSync.Objects.UI;

internal sealed record ObjectKindInfo
{
    public ObjectKind Kind { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public bool CanCreate { get; init; }
}
