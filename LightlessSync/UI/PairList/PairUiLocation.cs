using LightlessSync.API.Dto.CharaData;
using LightlessSync.Services;

namespace LightlessSync.UI.PairList;

public readonly record struct PairUiLocation(
    LocationInfo? ReceivedLocation,
    string ReceivedLocationText,
    DateTimeOffset ReceivedUntil,
    DateTimeOffset SharedUntil)
{
    internal static PairUiLocation? From(LocationShareSnapshot snapshot)
        => snapshot.ReceivedLocation is null && snapshot.SharedUntil == DateTimeOffset.MinValue
            ? null
            : new PairUiLocation(
                snapshot.ReceivedLocation,
                snapshot.ReceivedLocationText,
                snapshot.ReceivedUntil,
                snapshot.SharedUntil);

    public bool IsReceivedAt(DateTimeOffset now)
        => ReceivedLocation.HasValue && ReceivedUntil > now;

    public bool IsSharedAt(DateTimeOffset now)
        => SharedUntil > now;
}
