namespace LightlessSync.Services.TextureCompression;

/// <summary> retains texture size resolutions until an input or dependency changes </summary>
internal sealed class TextureSizeCache(Func<TextureSizeCache.Input, TextureSizeCache.Resolution> resolve)
{
    internal readonly record struct Input(string Hash, string SourcePath, string ContentHash, long ModifiedTicks,
        long OriginalSize, string CacheFolder, bool Suppressed);

    internal readonly record struct Resolution(long Size, string OutputPath, string PreferredPath, bool Cacheable = true);

    private sealed record Entry(Input Input, long Size, string[] Dependencies);

    private readonly Lock _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _dependencies = new(StringComparer.OrdinalIgnoreCase);
    private long _revision;

    internal long Get(Input input)
    {
        long revision;
        lock (_sync)
        {
            if (_entries.TryGetValue(input.Hash, out Entry? entry) && entry.Input == input)
                return entry.Size;
            revision = _revision;
        }

        Resolution result = resolve(input);
        if (!result.Cacheable)
            return result.Size;

        lock (_sync)
        {
            // a notification during the read must not publish an old result
            if (revision != _revision)
                return result.Size;

            Remove(input.Hash);
            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            AddPath(input.SourcePath);
            AddPath(result.OutputPath);
            AddPath(result.PreferredPath);
            string[] dependencies = paths.ToArray();
            foreach (string path in dependencies)
            {
                if (!_dependencies.TryGetValue(path, out HashSet<string>? hashes))
                    _dependencies[path] = hashes = new(StringComparer.OrdinalIgnoreCase);
                hashes.Add(input.Hash);
            }
            _entries[input.Hash] = new Entry(input, result.Size, dependencies);

            void AddPath(string path)
            {
                if (string.IsNullOrEmpty(path))
                    return;
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                // include parent paths so directory moves and deletions invalidate their files
                while (!string.IsNullOrEmpty(path) && paths.Add(path))
                    path = Path.GetDirectoryName(path) ?? string.Empty;
            }
        }

        return result.Size;
    }

    internal void InvalidatePath(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        lock (_sync)
        {
            ++_revision;
            if (_dependencies.TryGetValue(path, out HashSet<string>? hashes))
            {
                foreach (string hash in hashes.ToArray())
                    Remove(hash);
            }
        }
    }

    internal void InvalidateHash(string hash)
    {
        lock (_sync)
        {
            ++_revision;
            Remove(hash);
        }
    }

    internal void Clear()
    {
        lock (_sync)
        {
            ++_revision;
            _entries.Clear();
            _dependencies.Clear();
        }
    }

    private void Remove(string hash)
    {
        if (!_entries.Remove(hash, out Entry? entry))
            return;

        foreach (string path in entry.Dependencies)
        {
            HashSet<string> hashes = _dependencies[path];
            hashes.Remove(hash);
            if (hashes.Count == 0)
                _dependencies.Remove(path);
        }
    }
}
