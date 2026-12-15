namespace AetherSync.PlayerData.Pairs;

// One worker per plugin. No remote path is used for filesystem access. Keep
// only hints, never trust the filename (AF uses SHA-256, the wire can use BLAKE3).
internal sealed class LocalAppearanceCatalog(
    Func<string,CancellationToken,(string Sha1,string Blake3)?> readHashes,
    Func<string,string,CancellationToken,bool> verify)
{
    private sealed record Candidate(string Path, long Size, long Written);
    private readonly Dictionary<(string Hash,string Ext), Candidate> _byHash = new();
    private readonly Dictionary<string,Candidate> _scanned = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Candidate> _pending = [];
    private string[] _roots = [];
    private long _refresh;
    private const int MaxFiles = 16384;
    private const long Budget = 64L * 1024 * 1024;

    internal static bool Supports(string path) =>
        (path.StartsWith("chara/",StringComparison.OrdinalIgnoreCase) &&
         Path.GetExtension(path).ToLowerInvariant() is ".mdl" or ".tex" or ".mtrl" or ".pbd" or ".phyb" or ".sklb")
        || path.Equals("shader/sm5/shpk/skin.shpk",StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<Candidate> Enumerate(string root, CancellationToken token)
    {
        var dir = new DirectoryInfo(root);
        if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) yield break;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        foreach (var f in dir.EnumerateFiles("*",options).Take(MaxFiles))
        {
            token.ThrowIfCancellationRequested();
            if (f.Extension.ToLowerInvariant() is ".mdl" or ".tex" or ".mtrl" or ".pbd" or ".phyb" or ".sklb" or ".shpk"
                && f.Length is > 0 and <= Budget)
                yield return new(f.FullName, f.Length, f.LastWriteTimeUtc.Ticks);
        }
    }

    internal void Refresh(string[] roots, HashSet<string> extensions, CancellationToken token)
    {
        if (!_roots.SequenceEqual(roots,StringComparer.OrdinalIgnoreCase))
        {
            _roots = roots.ToArray();
            _byHash.Clear();
            _scanned.Clear();
            _refresh = 0;
        }
        if (Environment.TickCount64 >= _refresh)
        {
            _pending.Clear();
            foreach (var root in roots)
            {
                try { _pending.AddRange(Enumerate(root,token).Take(MaxFiles - _pending.Count)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var present = _pending.ToDictionary(f => f.Path,StringComparer.OrdinalIgnoreCase);
            foreach (var (key,f) in _byHash.ToArray())
                if (present.GetValueOrDefault(f.Path) != f) _byHash.Remove(key);
            foreach (var (path,f) in _scanned.ToArray())
                if (present.GetValueOrDefault(path) != f) _scanned.Remove(path);
            _pending.RemoveAll(f => _scanned.ContainsKey(f.Path));
            _pending.Sort((a,b) => a.Written.CompareTo(b.Written));
            _refresh = Environment.TickCount64 + 60000;
        }

        long remaining = Budget;
        int count = 0;
        for (int i = _pending.Count-1; i >= 0 && count < 128 && remaining > 0; --i)
        {
            token.ThrowIfCancellationRequested();
            var f = _pending[i];
            var ext = Path.GetExtension(f.Path).ToLowerInvariant();
            if (!extensions.Contains(ext) || f.Size > remaining) continue;
            _pending.RemoveAt(i);
            remaining -= f.Size;
            count++;
            try
            {
                if (readHashes(f.Path,token) is not { } hashes) continue;
                _byHash[(hashes.Sha1.ToUpperInvariant(),ext)] = f;
                _byHash[(hashes.Blake3.ToUpperInvariant(),ext)] = f;
                _scanned[f.Path] = f;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal string? Resolve(string hash, string extension, CancellationToken token)
    {
        var key = (hash.ToUpperInvariant(),extension.ToLowerInvariant());
        if (!_byHash.TryGetValue(key,out var f)) return null;
        try
        {
            if ((File.GetAttributes(f.Path) & FileAttributes.ReparsePoint) == 0 &&
                verify(f.Path,hash,token))
                return f.Path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _byHash.Remove(key);
        _scanned.Remove(f.Path);
        return null;
    }
}
