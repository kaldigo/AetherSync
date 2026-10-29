using Dalamud.Interface;
using LightlessSync.UI.Models;

namespace LightlessSync.UI.PairList;

internal static class PairSortUi
{
    public static FontAwesomeIcon Icon(VisiblePairSortMode mode) => mode switch
    {
        VisiblePairSortMode.Alphabetical => FontAwesomeIcon.SortAlphaDown,
        VisiblePairSortMode.AlphhabeticalDecending => FontAwesomeIcon.SortAlphaDownAlt,
        VisiblePairSortMode.VramUsage => FontAwesomeIcon.Memory,
        VisiblePairSortMode.EffectiveVramUsage => FontAwesomeIcon.CompressArrowsAlt,
        VisiblePairSortMode.TriangleCount => FontAwesomeIcon.ProjectDiagram,
        VisiblePairSortMode.PreferredDirectPairs => FontAwesomeIcon.Thumbtack,
        VisiblePairSortMode.RecentSoundActivity => FontAwesomeIcon.VolumeUp,
        _ => FontAwesomeIcon.Sort,
    };

    public static FontAwesomeIcon Icon(OnlinePairSortMode mode) => mode switch
    {
        OnlinePairSortMode.Alphabetical => FontAwesomeIcon.SortAlphaDown,
        OnlinePairSortMode.AlphhabeticalDecending => FontAwesomeIcon.SortAlphaDownAlt,
        OnlinePairSortMode.PreferredDirectPairs => FontAwesomeIcon.Thumbtack,
        OnlinePairSortMode.PreferredNotes => FontAwesomeIcon.StickyNote,
        OnlinePairSortMode.RecentSoundActivity => FontAwesomeIcon.VolumeUp,
        _ => FontAwesomeIcon.Sort,
    };

    public static FontAwesomeIcon Icon(OfflinePairSortMode mode) => mode switch
    {
        OfflinePairSortMode.Alphabetical => FontAwesomeIcon.SortAlphaDown,
        OfflinePairSortMode.AlphabeticalDescending => FontAwesomeIcon.SortAlphaDownAlt,
        OfflinePairSortMode.PreferredDirectPairs => FontAwesomeIcon.Thumbtack,
        OfflinePairSortMode.PerferredNotes => FontAwesomeIcon.StickyNote,
        _ => FontAwesomeIcon.Sort,
    };

    public static bool UsesPerformanceMetrics(VisiblePairSortMode mode)
        => mode is VisiblePairSortMode.VramUsage or VisiblePairSortMode.EffectiveVramUsage or VisiblePairSortMode.TriangleCount;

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
        VisiblePairSortMode.TriangleCount             => "Active triangles (descending)",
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
