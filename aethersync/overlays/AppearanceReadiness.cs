using Dalamud.Plugin;

namespace AetherSync.PlayerData.Pairs;

internal static class AppearanceReadiness
{
    private static readonly AppearanceGate Gate = new();
    private static Func<long>? _read;

    internal static void Initialize(IDalamudPluginInterface plugin)
    {
        var ipc = plugin.GetIpcSubscriber<long>("Aetherform.GetSyncRevision.V1");
        _read = () => ipc.HasFunction ? ipc.InvokeFunc() : 0;
    }

    internal static long Sample()
    {
        long value;
        try { value = _read?.Invoke() ?? 0; }
        catch { value = 0; }
        var revision = Gate.Sample(value, Environment.TickCount64);
        if (AppearanceTrace.Enabled && value != 0)
            AppearanceTrace.Record("af-revision", () => new { value, revision });
        return revision;
    }
}
