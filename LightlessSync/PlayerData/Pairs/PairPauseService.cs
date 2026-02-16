using System.Collections.Concurrent;
using LightlessSync.API.Data.Extensions;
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

    public bool IsPaused(PairConnection connection)
    {
        return connection.SelfToOtherPermissions.IsPaused() || connection.OtherToSelfPermissions.IsPaused();
    }

    public bool IsPaused(PairUniqueIdentifier ident)
    {
        var pairResult = _pairManager.GetPair(ident.UserId);
        return pairResult.Success && IsPaused(pairResult.Value);
    }

    public bool IsEffectivelyPaused(PairConnection connection) => IsPaused(connection);

    public bool IsEffectivelyPaused(PairUniqueIdentifier ident)
    {
        var pairResult = _pairManager.GetPair(ident.UserId);
        return pairResult.Success && IsPaused(pairResult.Value);
    }

    public PairOperationResult ApplyPauseStateForConnection(PairHandlerRegistry registry, PairConnection connection)
    {
        if (connection.Ident is null)
        {
            return PairOperationResult.Fail($"Cannot apply pause state for {connection.User.UID}: ident missing.");
        }

        return ApplyPauseStateForIdent(registry, new PairUniqueIdentifier(connection.User.UID), connection.Ident);
    }

    public PairOperationResult ApplyPauseStateForIdent(PairHandlerRegistry registry, PairUniqueIdentifier pairIdent, string ident)
    {
        return registry.ApplyPauseStateForIdent(pairIdent, ident);
    }

    public void MarkPauseRequested(string uid, bool paused)
    {
        _pending[uid] = new PendingPause(paused, DateTime.UtcNow.Add(_timeout));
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
