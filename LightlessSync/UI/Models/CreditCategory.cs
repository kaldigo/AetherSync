namespace LightlessSync.UI.Models
{
    public class CreditCategory
    {
        public string Category { get; init; } = string.Empty;
        public List<CreditItem> Items { get; init; } = [];
    }
}