using AetherSync.PlayerData.Integrations;
using LightlessSync.API.Data.Enum;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Each plugin owns its writer. A local path token joins AF publication to
// capture, while the wire hash and normalized game path cross machines.
internal static partial class AppearanceTrace
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.ApplicationData), "XIVLauncher", "pluginConfigs", "AetherAppearanceTrace");
    internal static readonly bool Enabled = File.Exists(Path.Combine(Root, "enabled"));
    private static readonly string Session = Guid.NewGuid().ToString("N");
    private static readonly ConcurrentQueue<object> Pending = new();
    private static int writing, queued, dropped;
    private static long sequence;
    private static volatile bool stopped;

    internal static string Digest(string? value) => string.IsNullOrEmpty(value) ? "" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Local(string? path) => Digest(path?.Replace('\\','/').ToLowerInvariant());
    internal static string Game(string path)
    {
        var key = path.Replace('\\','/').ToLowerInvariant();
        return key.StartsWith('/') || key.Contains(':') || key.Contains("..") || key.Length > 512
            ? "#" + Digest(key) : key;
    }

    internal static void Record(string stage, Func<object> snapshot)
    {
        if (!Enabled || stopped) return;
        if (Interlocked.Increment(ref queued) > 512)
        {
            Interlocked.Decrement(ref queued);
            Interlocked.Increment(ref dropped);
            return;
        }
        try
        {
            var utc = DateTime.UtcNow;
            var seq = Interlocked.Increment(ref sequence);
            var data = snapshot();
            Pending.Enqueue(new { utc, seq, stage, data, lost = Interlocked.Exchange(ref dropped, 0) });
            StartWriter();
        }
        catch
        {
            Interlocked.Decrement(ref queued);
            Interlocked.Increment(ref dropped);
        }
    }

    private static void StartWriter()
    {
        if (Interlocked.CompareExchange(ref writing, 1, 0) == 0)
            _ = Task.Run(Drain);
    }

    private static void Drain()
    {
        try
        {
            var file = Path.Combine(Root, $"{Source}-{Environment.ProcessId}-{Session}.jsonl");
            using var output = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read);
            while (Pending.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref queued);
                if (output.Position >= 32 * 1024 * 1024)
                {
                    output.Write("{\"stage\":\"limit\"}\n"u8);
                    stopped = true;
                    break;
                }
                JsonSerializer.Serialize(output, item);
                output.WriteByte(10);
            }
        }
        catch { stopped = true; } // Trace I/O must never affect application.
        finally
        {
            Volatile.Write(ref writing, 0);
            if (!stopped && !Pending.IsEmpty) StartWriter();
        }
    }
}

internal static partial class AppearanceTrace
{
    private const string Source = "AetherSync";

    internal static void Snapshot(string stage, Guid operation, Func<CharacterSyncSnapshot> read, string route)
    {
        Record(stage, () =>
        {
            var state = read();
            var files = state.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player)
                .SelectMany(f => f.GamePaths.Select(p => new {
                    game = Game(p), hash = f.Hash.ToUpperInvariant(), swap = Local(f.FileSwapPath)
                })).OrderBy(x => x.game, StringComparer.Ordinal).ThenBy(x => x.hash, StringComparer.Ordinal)
                .ThenBy(x => x.swap, StringComparer.Ordinal).ToArray();
            var manifest = Digest(JsonSerializer.Serialize(files));
            return new { operation, route, manifest, files,
                glamourer = Digest(state.GetString(PairChangeType.Glamourer, ObjectKind.Player)),
                customize = Digest(state.GetString(PairChangeType.CustomizePlus, ObjectKind.Player)),
                meta = Digest(state.GetString(PairChangeType.Manipulation, ObjectKind.Player)) };
        });
    }
}
