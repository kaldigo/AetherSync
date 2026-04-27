namespace LightlessSync.UI.Models;

/// <summary>
/// Online pair sort mode determines the sorting method for pairs in the online pair list.
/// </summary>
public enum OnlinePairSortMode
{
    Alphabetical = 0,
    AlphhabeticalDecending = 1,
    PreferredDirectPairs = 2,
    PreferredNotes = 3,
    RecentSoundActivity = 4,
}
