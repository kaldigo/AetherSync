namespace LightlessSync.WebAPI.Files;

/// <summary>
/// Client-side adaptive throttling
///
/// See: https://sre.google/sre-book/handling-overload/#eq2101
///
/// p_reject = max(0, (requests - K*accepts) / (requests + 1)), K = 2.
/// </summary>
public sealed class AdaptiveThrottle
{
    private const double K = 2.0;
    private double _requests;
    private double _accepts;
    private readonly object _gate = new();

    public void RecordRequest() { lock (_gate) { Decay(); _requests += 1; } }
    public void RecordAccept() { lock (_gate) { _accepts += 1; } }

    public bool ShouldReject()
    {
        double p;
        lock (_gate)
        {
            Decay();
            p = Math.Max(0.0, (_requests - K * _accepts) / (_requests + 1.0));
        }
        return Random.Shared.NextDouble() < p;
    }

    private void Decay()
    {
        _requests *= 0.99;
        _accepts *= 0.99;
    }
}
