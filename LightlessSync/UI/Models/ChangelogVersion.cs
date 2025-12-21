namespace LightlessSync.UI.Models
{
    public class ChangelogVersion
    {
        public string Number { get; init; } = string.Empty;
        public List<string> Items { get; init; } = [];
    }
}