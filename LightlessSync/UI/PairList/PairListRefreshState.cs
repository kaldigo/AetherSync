namespace LightlessSync.UI.PairList
{
    internal sealed class PairListRefreshState
    {
        private static readonly TimeSpan RefreshDelay = TimeSpan.FromMilliseconds(150);

        private readonly Lock _sync = new();
        private long _revision = 1;
        private long _builtRevision;
        private DateTime _notBeforeUtc = DateTime.MinValue;
        private string _filter = string.Empty;

        public void Invalidate(DateTime utcNow, bool immediate)
        {
            lock (_sync)
            {
                bool wasClean = _revision == _builtRevision;
                ++_revision;
                if (immediate)
                {
                    _notBeforeUtc = DateTime.MinValue;
                }
                else if (wasClean)
                {
                    _notBeforeUtc = utcNow + RefreshDelay;
                }
            }
        }

        public bool TryBeginRefresh(DateTime utcNow, bool hasRows, string filter, out long revision)
        {
            lock (_sync)
            {
                if (!string.Equals(_filter, filter, StringComparison.OrdinalIgnoreCase))
                {
                    _filter = filter;
                    ++_revision;
                    _notBeforeUtc = DateTime.MinValue;
                }
                revision = _revision;
                if (_builtRevision == revision || (hasRows && utcNow < _notBeforeUtc))
                    return false;

                _notBeforeUtc = utcNow + RefreshDelay;
                return true;
            }
        }

        public void CompleteRefresh(long revision)
        {
            lock (_sync)
            {
                _builtRevision = revision;
                if (_revision == revision)
                {
                    _notBeforeUtc = DateTime.MinValue;
                }
            }
        }
    }
}
