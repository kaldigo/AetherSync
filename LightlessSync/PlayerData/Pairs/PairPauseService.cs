using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed class PairPauseService
{
    private readonly PairManager _pairManager;
    private readonly ConcurrentDictionary<string, PendingPause> _pending = new(StringComparer.Ordinal);
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);
    private readonly ILogger<PairPauseService> _logger;

    public PairPauseService(
        ILogger<PairPauseService> logger,
        PairManager pairManager)
    {
        _logger = logger;
        _pairManager = pairManager;
    }

    public bool IsPaused(Pair pair)
    {
        return pair.IsEffectivelyPaused;
    }

    public bool IsPaused(PairUniqueIdentifier ident)
    {
        var pair = _pairManager.GetPairByUID(ident.UserId);
        return pair is not null && IsPaused(pair);
    }

    public bool IsEffectivelyPaused(Pair pair) => IsPaused(pair);

    public bool IsEffectivelyPaused(PairUniqueIdentifier ident)
    {
        var pair = _pairManager.GetPairByUID(ident.UserId);
        return pair is not null && IsPaused(pair);
    }

    public void MarkPauseRequested(string uid, bool paused)
    {
        _pending[uid] = new PendingPause(paused, DateTime.UtcNow.Add(_timeout));
        var pair = _pairManager.GetPairByUID(uid);
        if (pair is not null)
        {
            pair.SetRuntimePaused(pair.IsEffectivelyPausedWithOwnPaused(paused));
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Tracked pause request for {Uid}: {Paused}", uid, paused);
        }
    }

    public bool ShouldIgnorePauseUpdate(string uid, bool incomingPaused, out bool expectedPaused)
    {
        expectedPaused = false;
        if (!_pending.TryGetValue(uid, out var pending))
        {
            return false;
        }

        if (pending.ExpiresAt <= DateTime.UtcNow)
        {
            _pending.TryRemove(uid, out _);
            return false;
        }

        expectedPaused = pending.ExpectedPaused;
        if (incomingPaused == expectedPaused)
        {
            _pending.TryRemove(uid, out _);
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Ignoring pause update for {Uid}: incoming {Incoming} (expecting {Expected})", uid, incomingPaused, expectedPaused);
        }

        return true;
    }

    private readonly record struct PendingPause(bool ExpectedPaused, DateTime ExpiresAt);
}
