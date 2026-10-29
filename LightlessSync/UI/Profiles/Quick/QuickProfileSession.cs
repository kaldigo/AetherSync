using LightlessSync.API.Data;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;

namespace LightlessSync.UI
{
    internal sealed class QuickProfileSession
    {
        internal const int CloseDelayMilliseconds = 350;

        private bool _sourceHovered;
        private long? _closeAt;

        public QuickProfileTarget? Target { get; private set; }
        public bool IsPinned { get; private set; }

        public bool TryShowHovered(QuickProfileTarget target)
        {
            if (IsPinned)
                return false;

            Target = target;
            _sourceHovered = true;
            _closeAt = null;
            return true;
        }

        public void HideHovered(string uid, long now)
        {
            if (IsPinned || Target is not { } target
                || !string.Equals(target.User.UID, uid, StringComparison.Ordinal))
            {
                return;
            }

            _sourceHovered = false;
            _closeAt = now + CloseDelayMilliseconds;
        }

        public void ShowPinned(QuickProfileTarget target)
        {
            Target = target;
            IsPinned = true;
            _sourceHovered = false;
            _closeAt = null;
        }

        public void UpdateUser(UserData user)
        {
            if (Target is not { } target
                || !string.Equals(target.User.UID, user.UID, StringComparison.Ordinal))
            {
                return;
            }

            Target = target with { User = user };
        }

        public bool ShouldClose(bool cardHovered, long now)
        {
            if (Target is null)
                return true;
            if (IsPinned || _sourceHovered)
                return false;

            if (cardHovered)
            {
                _closeAt = null;
                return false;
            }

            _closeAt ??= now + CloseDelayMilliseconds;
            return now >= _closeAt.Value;
        }

        public void Clear()
        {
            Target = null;
            IsPinned = false;
            _sourceHovered = false;
            _closeAt = null;
        }
    }

    internal readonly record struct QuickProfileTarget(UserData User, Pair? Pair = null, string? LightfinderCid = null)
    {
        public string? PlayerName { get; init; }
        public string DisplayName => string.IsNullOrWhiteSpace(PlayerName) ? User.AliasOrUID : PlayerName;

        public static QuickProfileTarget FromPair(Pair pair)
            => new(pair.UserData, pair) { PlayerName = pair.PlayerName };

        public ProfileOpenRequestedMessage CreateOpenRequest(ProfileOpenIntent intent)
            => new(User, Pair, LightfinderCid, intent);
    }
}
