using System.Collections.Concurrent;
using LightlessSync.Utils;

namespace LightlessSync.Services.ActorTracking;

internal sealed class ActorRuntimeStateCache
{
    private const int MaxEntries = 256;

    private readonly Func<nint, Task<(bool Success, ActorObjectService.ObjectRuntimeState State)>> _queryRuntimeState;
    private readonly TaskRegistry<(nint Address, long Generation)> _queries = new();
    private readonly ConcurrentDictionary<nint, CachedRuntimeState> _cache = new();
    private readonly ConcurrentDictionary<nint, long> _generations = new();
    private long _frame;
    private long _nextGeneration;

    public ActorRuntimeStateCache(ActorObjectService actorObjectService)
        : this(actorObjectService.TryGetObjectRuntimeStateAsync)
    {
    }

    internal ActorRuntimeStateCache(
        Func<nint, Task<(bool Success, ActorObjectService.ObjectRuntimeState State)>> queryRuntimeState)
        => _queryRuntimeState = queryRuntimeState;

    public long AdvanceFrame()
        => Interlocked.Increment(ref _frame);

    public async Task<ActorRuntimeStateQuery> GetAsync(nint address)
    {
        var frame = Volatile.Read(ref _frame);
        var generation = _generations.GetOrAdd(address, _ => Interlocked.Increment(ref _nextGeneration));
        if (_cache.TryGetValue(address, out var cached)
            && cached.Generation == generation
            && cached.Frame == frame)
        {
            return cached.Query;
        }

        return await _queries
            .GetOrStart((address, generation), () => QueryAsync(address, generation))
            .ConfigureAwait(false);
    }

    public void Invalidate(nint address)
    {
        if (address != nint.Zero)
        {
            _generations[address] = Interlocked.Increment(ref _nextGeneration);
            _cache.TryRemove(address, out _);
        }
    }

    public void Clear()
    {
        _generations.Clear();
        _cache.Clear();
    }

    public void Prune(long frame)
    {
        if ((frame & 0x3F) != 0 || _cache.Count <= MaxEntries)
            return;

        foreach (var (address, cached) in _cache)
        {
            if (cached.Frame < frame - 2)
                _cache.TryRemove(new KeyValuePair<nint, CachedRuntimeState>(address, cached));
        }
    }

    private async Task<ActorRuntimeStateQuery> QueryAsync(nint address, long generation)
    {
        var result = await _queryRuntimeState(address).ConfigureAwait(false);
        var query = new ActorRuntimeStateQuery(result.Success, result.State);
        var completedFrame = Volatile.Read(ref _frame);
        var candidate = new CachedRuntimeState(generation, completedFrame, query);
        _cache.AddOrUpdate(address, candidate, (_, current) =>
            current.Generation > generation
                || (current.Generation == generation && current.Frame > completedFrame)
                    ? current
                    : candidate);
        return query;
    }

    private readonly record struct CachedRuntimeState(long Generation, long Frame, ActorRuntimeStateQuery Query);
}

internal readonly record struct ActorRuntimeStateQuery(bool Success, ActorObjectService.ObjectRuntimeState State);
