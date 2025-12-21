namespace LightlessSync.UI.Models
{
    public class ChangelogEntry
    {
        public string Name { get; init; } = string.Empty;
        public string Date { get; init; } = string.Empty;
        public string Tagline { get; init; } = string.Empty;
        public bool? IsCurrent { get; init; }
        public string? Message { get; init; }
        public List<ChangelogVersion>? Versions { get; init; }
    }
}