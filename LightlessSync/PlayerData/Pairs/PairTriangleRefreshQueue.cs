using LightlessSync.Services;
using System.Diagnostics;

namespace LightlessSync.PlayerData.Pairs
{
    internal sealed class PairTriangleRefreshQueue(Func<Pair, LoadedModelTriangleMetadata, bool> refresh)
    {
        private readonly Queue<Pair> _pending = new();
        private readonly HashSet<Pair> _queued = new(ReferenceEqualityComparer.Instance);
        private readonly LoadedModelTriangleMetadata _metadata = new();

        internal void Enqueue(ReadOnlySpan<Pair> pairs)
        {
            foreach (Pair pair in pairs)
            {
                if (_queued.Add(pair))
                    _pending.Enqueue(pair);
            }
        }

        internal void Drain()
        {
            long startedAt = Stopwatch.GetTimestamp();
            int remaining = _pending.Count;
            int refreshed = 0;
            try
            {
                while (remaining-- > 0 && refreshed < 4 && _pending.TryDequeue(out Pair? pair))
                {
                    _queued.Remove(pair);
                    if (refresh(pair, _metadata))
                        ++refreshed;
                    if (Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds >= 2)
                        break;
                }
            }
            finally
            {
                _metadata.Clear();
            }
        }
    }
}
