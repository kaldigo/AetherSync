using Dalamud.Plugin;

namespace AetherSync.Interop;

/// <summary>Give the official client priority for actors it currently handles.</summary>
internal static class AetherSyncCoexistence
{
    internal const int ManagerHandoffApiVersion = 1;
    private static Func<List<nint>>? _officialAddresses;
    private static Func<nint, bool>? _managerHandoff;

    internal static void Initialize(IDalamudPluginInterface pluginInterface)
    {
        var subscriber = pluginInterface.GetIpcSubscriber<List<nint>>("LightlessSync.GetHandledAddresses");
        _officialAddresses = () => subscriber.InvokeFunc();
        var manager = pluginInterface.GetIpcSubscriber<nint, bool>("XivSyncManager.AllowAetherSyncForActor");
        _managerHandoff = address => manager.InvokeFunc(address);
    }

    // Called by the existing framework-thread effect-admission gate, including cleanup.
    internal static bool IsOfficialOwner(nint address)
    {
        if (address == nint.Zero || _officialAddresses is null) return false;
        bool official;
        try { official = _officialAddresses().Contains(address); }
        catch { return false; } // The official client is optional and can unload independently.
        if (!official) return false;
        try { return _managerHandoff?.Invoke(address) != true; }
        catch { return true; } // Missing/unloaded manager retains official priority.
    }
}
