namespace LightlessSync.UI.CommunityBoard;

internal static class PostingAetheryteCatalog
{
    internal readonly record struct Venue(uint AetheryteId, string Name, string Zone, string Region);

    public static readonly IReadOnlyList<Venue> Venues = new Venue[]
    {
        new(1, "Limsa Lominsa", "Limsa Lominsa Lower Decks", "La Noscea"),
        new(17, "Ul'dah", "Ul'dah - Steps of Nald", "Thanalan"),
        new(11, "Gridania", "New Gridania", "The Black Shroud"),
        new(111, "Kugane", "Kugane", "Hingashi"),
        new(172, "Radz-at-Han", "Radz-at-Han", "Thavnair"),
        new(4, "Costa del Sol", "Eastern La Noscea", "La Noscea"),
        new(191, "Solution Nine", "Solution Nine", "Xak Tural"),
        new(27, "The Gold Saucer", "The Gold Saucer", "Thanalan"),
    };

    public static Venue? Find(uint aetheryteId)
    {
        foreach (var venue in Venues)
        {
            if (venue.AetheryteId == aetheryteId)
                return venue;
        }
        return null;
    }

    public static string? DisplayFor(uint aetheryteId)
        => Find(aetheryteId) is { } venue ? $"{venue.Zone}, {venue.Region}" : null;
}
