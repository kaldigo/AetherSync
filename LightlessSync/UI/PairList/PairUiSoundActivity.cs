using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using System.Globalization;

namespace LightlessSync.UI.PairList;

public sealed record PairUiSoundActivity
{
    private PairUiSoundActivity(
        DateTime lastObservedAtUtc,
        bool isCurrentlyPlaying,
        string soundLine,
        string sourceLine,
        string playCountLine,
        string disableHintLine,
        string tooltipId)
    {
        LastObservedAtUtc = lastObservedAtUtc;
        IsCurrentlyPlaying = isCurrentlyPlaying;
        SoundLine = soundLine;
        SourceLine = sourceLine;
        PlayCountLine = playCountLine;
        DisableHintLine = disableHintLine;
        TooltipId = tooltipId;
    }

    public DateTime LastObservedAtUtc { get; }
    public bool IsCurrentlyPlaying { get; }
    public string SoundLine { get; }
    public string SourceLine { get; }
    public string PlayCountLine { get; }
    public string DisableHintLine { get; }
    public string TooltipId { get; }

    internal static PairUiSoundActivity From(PairSoundActivityInfo activity, string uid, string aliasOrUid)
    {
        var displayName = GetSoundActivityDisplayName(activity.GamePath);
        var soundLine = string.IsNullOrEmpty(displayName) ? string.Empty : $"Sound: {displayName}";
        var playCount = activity.ObservedLoadCount.ToString(CultureInfo.InvariantCulture);
        var playCountSuffix = activity.ObservedLoadCount > 1 ? "times" : "time";
        return new PairUiSoundActivity(
            activity.LastObservedAtUtc,
            activity.IsCurrentlyPlaying,
            soundLine,
            $"Source: {GetSoundActivitySourceLabel(activity.SourceObjectKind)}",
            $"Played {playCount} {playCountSuffix}",
            $"CTRL + Click to disable sound sync with {aliasOrUid}",
            $"compact-sound-{uid}");
    }

    private static string GetSoundActivityDisplayName(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return string.Empty;
        }

        var separatorIndex = gamePath.LastIndexOf('/');
        return separatorIndex >= 0 && separatorIndex + 1 < gamePath.Length
            ? gamePath[(separatorIndex + 1)..]
            : gamePath;
    }

    private static string GetSoundActivitySourceLabel(ObjectKind objectKind)
        => objectKind switch
        {
            ObjectKind.Player           => "Player",
            ObjectKind.Companion        => "Companion",
            ObjectKind.FashionAccessory => "Fashion Accessory",
            ObjectKind.MinionOrMount    => "Minion or Mount",
            ObjectKind.Pet              => "Pet",
            _                           => objectKind.ToString(),
        };
}
