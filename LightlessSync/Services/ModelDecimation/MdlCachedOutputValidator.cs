using System.Collections.Concurrent;
using LightlessSync.FileCache;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace LightlessSync.Services.ModelDecimation
{
    internal sealed class MdlCachedOutputValidator(ILogger logger)
    {
        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

        public bool IsUsable(string path)
        {
            Entry entry = _entries.GetOrAdd(path, static _ => new Entry());
            lock (entry.Sync)
            {
                try
                {
                    using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    bool hasGeneration = FileGenerationIdentityReader.TryRead(handle, out FileGenerationSnapshot generation,
                        entry.Validation?.Generation.Identity);
                    if (hasGeneration && entry.Validation is { } cached && cached.Generation == generation)
                        return cached.Usable;

                    using FileStream stream = new(handle, FileAccess.Read);
                    bool usable = false;
                    string? reason = "The model file length is invalid.";
                    if (stream.Length > 0 && stream.Length <= Array.MaxLength)
                    {
                        byte[] data = new byte[(int)stream.Length];
                        stream.ReadExactly(data);
                        if (stream.Length != data.Length)
                            return false;
                        usable = MdlPreservedMetadata.TryValidate(data, out reason);
                    }

                    if (hasGeneration)
                    {
                        if (!FileGenerationIdentityReader.TryRead(handle, out FileGenerationSnapshot after, generation.Identity)
                            || generation != after)
                            return false;
                        entry.Validation = new Validation(generation, usable);
                    }

                    if (!usable)
                        logger.LogWarning("Ignoring invalid decimated model {Path}: {Reason}", path, reason);
                    return usable;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _entries.TryRemove(new KeyValuePair<string, Entry>(path, entry));
                    logger.LogTrace(ex, "Failed to validate decimated model {Path}", path);
                    return false;
                }
            }
        }

        public void Forget(string path)
            => _entries.TryRemove(path, out _);

        private sealed class Entry
        {
            internal readonly Lock Sync = new();
            internal Validation? Validation;
        }

        private readonly record struct Validation(FileGenerationSnapshot Generation, bool Usable);
    }
}
