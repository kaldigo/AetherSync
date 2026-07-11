using LightlessSync.UI.Models;

namespace LightlessSync.UI.PairList;

internal static class PairSortUi
{
    public static bool CanSelect(VisiblePairSortMode mode, bool showRecentSoundActivity)
        => mode != VisiblePairSortMode.RecentSoundActivity || showRecentSoundActivity;

    public static bool CanSelect(OnlinePairSortMode mode, bool showRecentSoundActivity)
        => mode != OnlinePairSortMode.RecentSoundActivity || showRecentSoundActivity;

    public static string Label(VisiblePairSortMode mode) => mode switch
    {
        VisiblePairSortMode.Alphabetical              => "Alphabetical (ascending A-Z)",
        VisiblePairSortMode.AlphhabeticalDecending    => "Alphabetical (descending Z-A)",
        VisiblePairSortMode.VramUsage                 => "Original VRAM usage (descending)",
        VisiblePairSortMode.EffectiveVramUsage        => "Effective VRAM usage (descending)",
        VisiblePairSortMode.TriangleCount             => "Original triangle count (descending)",
        VisiblePairSortMode.EffectiveTriangleCount    => "Effective triangle count (descending)",
        VisiblePairSortMode.RecentSoundActivity       => "Recent sound activity",
        VisiblePairSortMode.PreferredDirectPairs      => "Preferred permissions & Direct pairs",
        _                                             => "Default",
    };

    public static string Label(OnlinePairSortMode mode) => mode switch
    {
        OnlinePairSortMode.Alphabetical              => "Alphabetical (ascending A-Z)",
        OnlinePairSortMode.AlphhabeticalDecending    => "Alphabetical (descending Z-A)",
        OnlinePairSortMode.RecentSoundActivity       => "Recent sound activity",
        OnlinePairSortMode.PreferredDirectPairs      => "Preferred permissions & Direct pairs",
        OnlinePairSortMode.PreferredNotes            => "Preferred notes",
        _                                            => "Default",
    };

    public static string Label(OfflinePairSortMode mode) => mode switch
    {
        OfflinePairSortMode.Alphabetical             => "Alphabetical (ascending A-Z)",
        OfflinePairSortMode.AlphabeticalDescending   => "Alphabetical (descending Z-A)",
        OfflinePairSortMode.PreferredDirectPairs     => "Preferred permissions & Direct pairs",
        OfflinePairSortMode.PerferredNotes           => "Preferred notes",
        _                                            => "Default",
    };
}
