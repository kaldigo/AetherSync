namespace LightlessSync.LightlessConfiguration.Models;

[Serializable]
public class PairTagStorage
{
    public HashSet<string> OpenPairTags { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> ServerAvailablePairTags { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> UidServerPairedUserTags { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, uint> PairTagColors { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> PairTagIcons { get; set; } = new(StringComparer.Ordinal);
    public List<string> FolderOrder { get; set; } = [];
    public int FolderOrderVersion { get; set; }
}
