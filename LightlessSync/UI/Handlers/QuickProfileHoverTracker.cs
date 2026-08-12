namespace LightlessSync.UI.Handlers
{
    internal sealed class QuickProfileHoverTracker
    {
        private string? _sourceKey;
        private string? _userUid;
        private long _showAt;
        private bool _hoveredThisFrame;
        private bool _shown;

        public void BeginFrame()
            => _hoveredThisFrame = false;

        public QuickProfileHoverChange Observe(
            string sourceKey,
            string userUid,
            long now,
            long delayMilliseconds,
            bool enabled)
        {
            _hoveredThisFrame = true;
            if (!enabled)
                return new QuickProfileHoverChange(Reset(), Show: false, Waiting: false);

            string? hideUid = null;
            if (!string.Equals(_sourceKey, sourceKey, StringComparison.Ordinal)
                || !string.Equals(_userUid, userUid, StringComparison.Ordinal))
            {
                hideUid = Reset();
                _sourceKey = sourceKey;
                _userUid = userUid;
                _showAt = now + Math.Max(0L, delayMilliseconds);
            }

            bool show = !_shown && now >= _showAt;
            if (show)
                _shown = true;

            return new QuickProfileHoverChange(hideUid, show, !_shown);
        }

        public string? EndFrame()
            => _hoveredThisFrame ? null : Reset();

        public string? Cancel()
            => Reset();

        private string? Reset()
        {
            string? hideUid = _shown ? _userUid : null;
            _sourceKey = null;
            _userUid = null;
            _showAt = 0;
            _shown = false;
            return hideUid;
        }
    }

    internal readonly record struct QuickProfileHoverChange(string? HideUid, bool Show, bool Waiting);
}
