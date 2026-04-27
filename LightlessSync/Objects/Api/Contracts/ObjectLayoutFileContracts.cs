namespace LightlessSync.Objects.Api;

/// <summary> json file payload for one exported object layout </summary>
internal sealed record ObjectLayoutFileDocument
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public string Name { get; init; } = string.Empty;
    public DateTime ExportedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime CreatedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; init; }
    public List<WorldObject> Objects { get; init; } = [];
    public List<string> Folders { get; init; } = [];
    public Dictionary<string, string> FolderColors { get; init; } = [];
}
