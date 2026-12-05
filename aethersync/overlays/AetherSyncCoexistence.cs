using Dalamud.Plugin;

namespace AetherSync.Interop;

/// <summary>Give the official client priority for actors it currently handles.</summary>
internal static class AetherSyncCoexistence
{
    private static Func<List<nint>>? _officialAddresses;

    internal static void Initialize(IDalamudPluginInterface pluginInterface)
    {
        var subscriber = pluginInterface.GetIpcSubscriber<List<nint>>("LightlessSync.GetHandledAddresses");
        _officialAddresses = () => subscriber.InvokeFunc();
    }

    // Called by the existing framework-thread effect-admission gate, including cleanup.
    internal static bool IsOfficialOwner(nint address)
    {
        if (address == nint.Zero || _officialAddresses is null) return false;
        try { return _officialAddresses().Contains(address); }
        catch { return false; } // The official client is optional and can unload independently.
    }
}
