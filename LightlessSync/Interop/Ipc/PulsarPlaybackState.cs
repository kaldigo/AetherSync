namespace LightlessSync.Interop.Ipc;

internal sealed class PulsarPlaybackHandle(nint address)
{
    public nint Address { get; } = address;
}

/// <summary>
/// Contains Pulsar's address-keyed entries, so we can clean up when someone leaves
/// visibility. This is an unfortunate part of Pulsar's API design (probably a mistake
/// in retrospect) - it pretends to be like any other sync plugin and uses chara addresses.
/// But playback is independent of characters. So it's up to us to make sure characters
/// leaving visibility are cleaned up appropriately.
/// </summary>
internal sealed class PulsarPlaybackState(
    Func<nint, string, string?, string, bool> apply,
    Func<nint, bool> clear)
{
    private readonly Dictionary<nint, PulsarPlaybackHandle> _entries = [];

    public PulsarPlaybackHandle? Apply(nint address, string currentPath, string? prefetchPath, string cursor,
        PulsarPlaybackHandle? previous)
    {
        _entries.TryGetValue(address, out var current);
        if (current is not null && !ReferenceEquals(current, previous) && !Clear(address))
        {
            return null;
        }

        if (!apply(address, currentPath, prefetchPath, cursor))
        {
            return null;
        }

        var handle = current is not null && ReferenceEquals(current, previous)
            ? current
            : new PulsarPlaybackHandle(address);
        _entries[address] = handle;
        return handle;
    }

    public bool Clear(nint address)
    {
        if (!clear(address))
        {
            return false;
        }

        _entries.Remove(address);
        return true;
    }

    public bool Release(PulsarPlaybackHandle handle, bool pluginAbsent = false)
    {
        if (!_entries.TryGetValue(handle.Address, out var current) || !ReferenceEquals(current, handle))
        {
            return true;
        }

        if (!pluginAbsent)
        {
            return Clear(handle.Address);
        }

        _entries.Remove(handle.Address);
        return true;
    }
}
