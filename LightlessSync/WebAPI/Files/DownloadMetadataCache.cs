using LightlessSync.API.Dto.Files;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files
{
    internal sealed class DownloadMetadataCache
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
        private readonly Lock _lock = new();
        private readonly TimeProvider _time;
        private readonly Dictionary<string, CachedMetadata> _cached = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Request> _pending = new(StringComparer.OrdinalIgnoreCase);
        private long _lastCleanup;

        public DownloadMetadataCache(TimeProvider time)
        {
            _time = time;
            _lastCleanup = time.GetTimestamp();
        }

        public int Count
        {
            get
            {
                lock (_lock)
                    return _cached.Count;
            }
        }

        public LookupResult GetOrCreate(string cacheKey)
        {
            lock (_lock)
            {
                long now = _time.GetTimestamp();
                if (_time.GetElapsedTime(_lastCleanup, now) >= Lifetime)
                {
                    foreach (KeyValuePair<string, CachedMetadata> entry in _cached)
                    {
                        if (_time.GetElapsedTime(entry.Value.Timestamp, now) >= Lifetime)
                            _cached.Remove(entry.Key);
                    }
                    _lastCleanup = now;
                }

                if (_cached.TryGetValue(cacheKey, out CachedMetadata cached))
                {
                    if (_time.GetElapsedTime(cached.Timestamp, now) < Lifetime)
                        return new(cached.Metadata, null, null);

                    _cached.Remove(cacheKey);
                }

                if (_pending.TryGetValue(cacheKey, out Request? existing))
                    return new(null, null, existing.Completion);

                Request request = new(this, cacheKey);
                _pending.Add(cacheKey, request);
                return new(null, request, null);
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _cached.Clear();
                foreach (Request request in _pending.Values)
                    request.Source.TrySetResult(null);
                _pending.Clear();
                _lastCleanup = _time.GetTimestamp();
            }
        }

        private DownloadMetadata? Complete(Request request, DownloadFileDto? dto)
        {
            DownloadMetadata? metadata = dto is null ? null : new(dto);
            lock (_lock)
            {
                if (!_pending.TryGetValue(request.CacheKey, out Request? current) || !ReferenceEquals(current, request))
                    return null;

                if (metadata is { IsForbidden: true } or { FileExists: true, Size: > 0 })
                    _cached[request.CacheKey] = new(metadata, _time.GetTimestamp());
                _pending.Remove(request.CacheKey);
                request.Source.TrySetResult(metadata);
                return metadata;
            }
        }

        internal readonly record struct LookupResult(
            DownloadMetadata? Metadata, Request? OwnedRequest, Task<DownloadMetadata?>? SharedCompletion);

        private readonly record struct CachedMetadata(DownloadMetadata Metadata, long Timestamp);

        internal sealed class Request(DownloadMetadataCache cache, string cacheKey) : IDisposable
        {
            internal string CacheKey { get; } = cacheKey;
            internal TaskCompletionSource<DownloadMetadata?> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task<DownloadMetadata?> Completion => Source.Task;

            public DownloadMetadata? Complete(DownloadFileDto? dto)
            {
                return cache.Complete(this, dto);
            }

            public void Dispose()
            {
                cache.Complete(this, null);
            }
        }
    }

    internal sealed class DownloadMetadata
    {
        private readonly DownloadFileDto _dto;

        public DownloadMetadata(DownloadFileDto dto)
        {
            _dto = DownloadFileTransfer.CloneDto(dto);
        }

        public string Hash => _dto.Hash;
        public bool IsForbidden => _dto.IsForbidden;
        public string ForbiddenBy => _dto.ForbiddenBy;
        public bool FileExists => _dto.FileExists;
        public long Size => _dto.Size;

        public DownloadFileTransfer CreateTransfer()
        {
            return new(_dto);
        }
    }
}
