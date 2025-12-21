namespace LightlessSync.UI.Models
{
    public class ChangelogFile
    {
        public string Tagline { get; init; } = string.Empty;
        public string Subline { get; init; } = string.Empty;
        public List<ChangelogEntry> Changelog { get; init; } = new();
        public List<CreditCategory>? Credits { get; init; }
    }
}