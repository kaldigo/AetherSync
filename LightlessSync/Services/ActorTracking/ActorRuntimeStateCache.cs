using System.Collections.Concurrent;
using LightlessSync.Utils;

namespace LightlessSync.Services.ActorTracking;

internal sealed class ActorRuntimeStateCache(ActorObjectService actorObjectService)
{
    private const int MaxEntries = 256;

    private readonly TaskRegistry<nint> _queries = new();
    private readonly ConcurrentDictionary<nint, CachedRuntimeState> _cache = new();
    private long _frame;

    public long AdvanceFrame()
        => Interlocked.Increment(ref _frame);

    public async Task<ActorRuntimeStateQuery> GetAsync(nint address)
    {
        var frame = Volatile.Read(ref _frame);
        if (_cache.TryGetValue(address, out var cached) && cached.Frame == frame)
            return cached.Query;

        return await _queries
            .GetOrStart(address, () => QueryAsync(address, frame))
            .ConfigureAwait(false);
    }

    public void Invalidate(nint address)
    {
        if (address != nint.Zero)
            _cache.TryRemove(address, out _);
    }

    public void Clear()
        => _cache.Clear();

    public void Prune(long frame)
    {
        if ((frame & 0x3F) != 0 || _cache.Count <= MaxEntries)
            return;

        foreach (var (address, cached) in _cache)
        {
            if (cached.Frame < frame - 2)
                _cache.TryRemove(address, out _);
        }
    }

    private async Task<ActorRuntimeStateQuery> QueryAsync(nint address, long frame)
    {
        var result = await actorObjectService.TryGetObjectRuntimeStateAsync(address).ConfigureAwait(false);
        var query = new ActorRuntimeStateQuery(result.Success, result.State);
        _cache[address] = new CachedRuntimeState(frame, query);
        return query;
    }

    private readonly record struct CachedRuntimeState(long Frame, ActorRuntimeStateQuery Query);
}

internal readonly record struct ActorRuntimeStateQuery(bool Success, ActorObjectService.ObjectRuntimeState State);
