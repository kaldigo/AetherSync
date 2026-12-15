using LightlessSync.API.Data.Enum;
using Microsoft.Extensions.Logging;

namespace AetherSync.PlayerData.Pairs;

public partial class Pair
{
    // The reducer always accepts updates immediately. Only publication to the
    // runtime waits, so partial updates and explicit clears retain wire order.
    private AppearanceBatch? _pendingAppearance;

    private bool QueueAppearanceLocked(PairReceivedUpdate update)
    {
        const PairChangeType relevant = PairChangeType.ModdedPaths | PairChangeType.Manipulation
            | PairChangeType.Glamourer | PairChangeType.CustomizePlus;
        var appearance = update.IsFull || update.Patch.Fields.Any(field =>
            field.ObjectKind == ObjectKind.Player && (field.Type & relevant) != 0);
        if (!appearance && _pendingAppearance == null) return false;

        var now = Environment.TickCount64;
        var start = _pendingAppearance == null;
        var batch = _pendingAppearance ??= new AppearanceBatch(now);
        batch.Include(now, appearance);
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("batch-input", () => new { batch.Count, update.IsFull,
                fields = update.Patch.Fields.Select(f => f.Type.ToString()).ToArray(),
                waitMs = batch.Remaining(now) });
        if (start) _ = FlushAppearanceAsync(batch);
        return true;
    }

    private async Task FlushAppearanceAsync(AppearanceBatch batch)
    {
        try
        {
            while (true)
            {
                int delay;
                lock (_receivedStateLock)
                {
                    if (!ReferenceEquals(batch, _pendingAppearance)) return;
                    delay = batch.Remaining(Environment.TickCount64);
                    if (delay == 0)
                    {
                        _pendingAppearance = null;
                        if (IsEffectivelyPaused || !_inboundDesiredState.HasState) return;
                        break;
                    }
                }
                await Task.Delay(delay).ConfigureAwait(false);
            }

            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("batch", () => new { batch.Count });
            ApplyCurrentState();
        }
        catch (Exception ex)
        {
            lock (_receivedStateLock)
                if (ReferenceEquals(batch, _pendingAppearance)) _pendingAppearance = null;
            _logger.LogError(ex, "Failed to publish grouped appearance");
        }
    }
}
