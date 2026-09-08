namespace LightlessSync.UI
{
    internal sealed class QuickProfileDescriptionScroll
    {
        internal const float StartPauseSeconds = 2.5f;
        internal const float EndPauseSeconds = 2f;
        internal const float SpeedPixelsPerSecond = 6f;

        private string _ownerKey = string.Empty;
        private string _description = string.Empty;
        private float _pauseRemaining = StartPauseSeconds;
        private float _automaticScrollY;
        private bool _restartAfterPause;
        private bool _userScrolled;

        public void Reset()
        {
            _ownerKey = string.Empty;
            _description = string.Empty;
            _pauseRemaining = StartPauseSeconds;
            _automaticScrollY = 0f;
            _restartAfterPause = false;
            _userScrolled = false;
        }

        public float Update(
            string ownerKey,
            string description,
            float scrollY,
            float maxScrollY,
            float deltaTime,
            float pixelScale,
            bool userScrolled)
        {
            if (!string.Equals(_ownerKey, ownerKey, StringComparison.Ordinal)
                || !string.Equals(_description, description, StringComparison.Ordinal))
            {
                _ownerKey = ownerKey;
                _description = description;
                _pauseRemaining = StartPauseSeconds;
                _automaticScrollY = 0f;
                _restartAfterPause = false;
                _userScrolled = false;
                return 0f;
            }

            if (maxScrollY <= 0f || deltaTime <= 0f)
                return scrollY;

            _automaticScrollY = MathF.Min(_automaticScrollY, maxScrollY);

            if (userScrolled)
            {
                _automaticScrollY = scrollY;
                _userScrolled = true;
                return scrollY;
            }

            if (_userScrolled)
                return scrollY;

            if (_pauseRemaining > 0f)
            {
                _pauseRemaining = MathF.Max(0f, _pauseRemaining - deltaTime);
                if (_pauseRemaining <= 0f && _restartAfterPause)
                {
                    _restartAfterPause = false;
                    _pauseRemaining = StartPauseSeconds;
                    _automaticScrollY = 0f;
                    return 0f;
                }
                return scrollY;
            }

            if (_automaticScrollY >= maxScrollY)
            {
                _pauseRemaining = EndPauseSeconds;
                _restartAfterPause = true;
                return maxScrollY;
            }

            _automaticScrollY = MathF.Min(
                maxScrollY,
                _automaticScrollY + SpeedPixelsPerSecond * pixelScale * deltaTime);
            if (_automaticScrollY >= maxScrollY)
            {
                _pauseRemaining = EndPauseSeconds;
                _restartAfterPause = true;
            }

            return _automaticScrollY;
        }
    }
}
