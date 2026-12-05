using AetherSync.Interop;
using Dalamud.Plugin;

var plugin = new FakePlugin();
AetherSyncCoexistence.Initialize(plugin);
void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
Check(AetherSyncCoexistence.IsOfficialOwner(42), "Official ownership remains the default without a manager.");
plugin.ManagerLoaded = true;
Check(AetherSyncCoexistence.IsOfficialOwner(42), "An unapproved handoff cannot override official ownership.");
plugin.Allow = true;
Check(!AetherSyncCoexistence.IsOfficialOwner(42), "The manager can approve a verified AetherSync handoff.");
plugin.ManagerLoaded = false;
Check(AetherSyncCoexistence.IsOfficialOwner(42), "Manager unload immediately restores the safeguard.");
plugin.OfficialLoaded = false;
Check(!AetherSyncCoexistence.IsOfficialOwner(42), "AetherSync works without the optional official plugin.");
Check(!AetherSyncCoexistence.IsOfficialOwner(0), "A null actor cannot be owned.");
Console.WriteLine("AetherSync coexistence and optional manager handoff checks passed.");

namespace Dalamud.Plugin
{
    public interface IDalamudPluginInterface
    {
        Subscriber<T> GetIpcSubscriber<T>(string name);
        Subscriber<T, TResult> GetIpcSubscriber<T, TResult>(string name);
    }
    public sealed class Subscriber<T>(Func<T> function) { public T InvokeFunc() => function(); }
    public sealed class Subscriber<T, TResult>(Func<T, TResult> function) { public TResult InvokeFunc(T argument) => function(argument); }
    public sealed class FakePlugin : IDalamudPluginInterface
    {
        public bool OfficialLoaded = true;
        public bool ManagerLoaded;
        public bool Allow;
        public Subscriber<T> GetIpcSubscriber<T>(string name)
        {
            if (name != "LightlessSync.GetHandledAddresses") throw new InvalidOperationException("Official IPC name changed.");
            return new(() => OfficialLoaded ? (T)(object)new List<nint> { 42 } : throw new InvalidOperationException());
        }
        public Subscriber<T, TResult> GetIpcSubscriber<T, TResult>(string name)
        {
            if (name != "XivSyncManager.AllowAetherSyncForActor") throw new InvalidOperationException("Manager IPC name changed.");
            return new(_ => ManagerLoaded ? (TResult)(object)Allow : throw new InvalidOperationException());
        }
    }
}
