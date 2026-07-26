namespace LightlessSync.Services.CharaData.Models;

/// <summary> owns one /gpose appearance application until it is explicitly released </summary>
internal sealed class GposeAppearanceLease
{
    private readonly Func<HandledCharaDataEntry, Task> _release;
    private int _released;

    internal GposeAppearanceLease(HandledCharaDataEntry entry, Func<HandledCharaDataEntry, Task> release)
    {
        Entry = entry;
        _release = release;
    }

    internal HandledCharaDataEntry Entry { get; }

    internal Task ReleaseAsync()
        => Interlocked.Exchange(ref _released, 1) == 0
            ? _release(Entry)
            : Task.CompletedTask;
}
