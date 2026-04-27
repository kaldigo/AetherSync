namespace LightlessSync.UI.Models;

/// <summary>
/// Visible pair sort mode determines the sorting method for pairs in the visible pair list.
/// </summary>
public enum VisiblePairSortMode
{
    Alphabetical = 0,
    AlphhabeticalDecending = 1,
    VramUsage = 2,
    EffectiveVramUsage = 3,
    TriangleCount = 4,
    PreferredDirectPairs = 5,
    EffectiveTriangleCount = 6,
    RecentSoundActivity = 7,
}
