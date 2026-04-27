using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

internal sealed record PairSoundActivityInfo(
    ObjectKind SourceObjectKind,
    string GamePath,
    string FilePath,
    DateTime FirstObservedAtUtc,
    DateTime LastObservedAtUtc,
    int ObservedLoadCount,
    bool IsCurrentlyPlaying);
