using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AetherSync.PlayerData.Pairs;

// A game slot alone never identifies an output. Each row describes bytes that
// were read once under both transport algorithms from a managed original.
// No game names, actor IDs, recipes or arbitrary file paths are persisted.
internal sealed class RefitIndex(string file)
{
    internal sealed record Row(string Slot, string Sha1, string Blake3, string Storage);
    private const int Limit = 4096;
    private readonly object _gate = new();
    private readonly Dictionary<(string Slot,string Hash),Row> _rows = new();
    private readonly Dictionary<string,string> _partners = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _dirty;
    internal bool Dirty => _dirty;
    private bool _loaded;

    internal static bool IsClothing(string game) =>
        game.StartsWith("chara/equipment/", StringComparison.OrdinalIgnoreCase) &&
        (game.EndsWith("_top.mdl", StringComparison.OrdinalIgnoreCase) ||
         game.EndsWith("_glv.mdl", StringComparison.OrdinalIgnoreCase) ||
         game.EndsWith("_dwn.mdl", StringComparison.OrdinalIgnoreCase) ||
         game.EndsWith("_sho.mdl", StringComparison.OrdinalIgnoreCase));

    internal static string Slot(string game) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(game.ToLowerInvariant())));

    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(Uri.IsHexDigit);

    internal void Load()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > 2 * 1024 * 1024) return;
                var rows = JsonSerializer.Deserialize<Row[]>(File.ReadAllBytes(file));
                if (rows == null || rows.Length > Limit) return;
                foreach (var row in rows)
                    if (row != null) Add(row);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Missing or interrupted metadata is rebuilt from verified originals.
            }
        }
    }

    internal Row? Find(string slot, string hash)
    {
        lock (_gate) return _rows.GetValueOrDefault((slot,hash.ToUpperInvariant()));
    }

    internal IEnumerable<string> LeaseKeys(string hash)
    {
        yield return hash;
        string? partner;
        lock (_gate) partner = _partners.GetValueOrDefault(hash);
        if (partner != null) yield return partner;
    }

    internal void Add(Row row)
    {
        if (!Hex(row.Slot,64) || !Hex(row.Sha1,40) || !Hex(row.Blake3,64) ||
            (row.Storage != row.Sha1 && row.Storage != row.Blake3)) return;
        lock (_gate)
        {
            var prior = _rows.GetValueOrDefault((row.Slot,row.Sha1));
            if (prior == row) return;
            if (prior != null) Forget(prior);
            if (_rows.TryGetValue((row.Slot,row.Blake3),out var duplicate)) Forget(duplicate);
            if (_rows.Count >= Limit * 2) Forget(_rows.Values.First());
            _rows[(row.Slot,row.Sha1)] = _rows[(row.Slot,row.Blake3)] = row;
            _partners[row.Sha1] = row.Blake3;
            _partners[row.Blake3] = row.Sha1;
            _dirty = true;
        }
    }

    internal void Forget(Row row)
    {
        lock (_gate)
        {
            if (_rows.GetValueOrDefault((row.Slot,row.Sha1)) != row) return;
            _rows.Remove((row.Slot,row.Sha1));
            _rows.Remove((row.Slot,row.Blake3));
            if (!_rows.Values.Any(x => x.Blake3 == row.Blake3))
            {
                _partners.Remove(row.Blake3);
                _partners.Remove(row.Sha1);
            }
            _dirty = true;
        }
    }

    // Called on a serialized background worker, never during rendering.
    internal void Flush()
    {
        Row[] snapshot;
        lock (_gate)
        {
            if (!_dirty) return;
            snapshot = _rows.Values.Distinct().ToArray();
            _dirty = false;
        }
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(snapshot));
            File.Move(temp,file,true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_gate) _dirty = true;
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
