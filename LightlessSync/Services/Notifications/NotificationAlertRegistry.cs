using LightlessSync.Services.Mediator;
using LightlessSync.UI.Models;

namespace LightlessSync.Services.Notifications;

internal enum NotificationAlertChange
{
    None,
    Deliver,
    RefreshVisual,
}

internal sealed class NotificationAlertRegistry
{
    private readonly Dictionary<string, ActiveAlert> _activeAlerts = new(StringComparer.Ordinal);

    public NotificationAlertChange Activate(NotificationMessage message, bool isLoggedIn)
    {
        var alertKey = message.AlertKey;
        if (string.IsNullOrWhiteSpace(alertKey))
        {
            throw new ArgumentException("Active alerts require a stable key.", nameof(message));
        }

        if (!_activeAlerts.TryGetValue(alertKey, out var active))
        {
            _activeAlerts.Add(alertKey, new ActiveAlert(message, isLoggedIn));
            return isLoggedIn ? NotificationAlertChange.Deliver : NotificationAlertChange.None;
        }

        var presentationChanged = !HasSamePresentation(active.Message, message);
        active.Message = message;
        if (!isLoggedIn)
        {
            return NotificationAlertChange.None;
        }

        if (!active.DeliveredForCurrentLogin)
        {
            active.DeliveredForCurrentLogin = true;
            return NotificationAlertChange.Deliver;
        }

        return presentationChanged ? NotificationAlertChange.RefreshVisual : NotificationAlertChange.None;
    }

    public IReadOnlyList<NotificationMessage> SetLoggedIn(bool isLoggedIn)
    {
        var pending = new List<NotificationMessage>();
        foreach (var alert in _activeAlerts.Values)
        {
            if (!isLoggedIn)
            {
                alert.DeliveredForCurrentLogin = false;
                continue;
            }

            if (alert.DeliveredForCurrentLogin)
            {
                continue;
            }

            alert.DeliveredForCurrentLogin = true;
            pending.Add(alert.Message);
        }

        return pending;
    }

    public bool Resolve(string alertKey) => _activeAlerts.Remove(alertKey);

    private static bool HasSamePresentation(NotificationMessage first, NotificationMessage second)
        => string.Equals(first.Title, second.Title, StringComparison.Ordinal)
            && string.Equals(first.Message, second.Message, StringComparison.Ordinal)
            && first.Type == second.Type
            && first.TimeShownOnScreen == second.TimeShownOnScreen
            && HaveSameActions(first.Actions, second.Actions);

    private static bool HaveSameActions(IReadOnlyList<LightlessNotificationAction>? first,
        IReadOnlyList<LightlessNotificationAction>? second)
    {
        var actionCount = first?.Count ?? 0;
        if (actionCount != (second?.Count ?? 0))
        {
            return false;
        }

        for (var index = 0; index < actionCount; ++index)
        {
            var firstAction = first![index];
            var secondAction = second![index];
            if (!string.Equals(firstAction.Label, secondAction.Label, StringComparison.Ordinal)
                || firstAction.Icon != secondAction.Icon
                || firstAction.Color != secondAction.Color
                || firstAction.IsPrimary != secondAction.IsPrimary
                || firstAction.IsDestructive != secondAction.IsDestructive
                || !string.Equals(firstAction.Tooltip, secondAction.Tooltip, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ActiveAlert(NotificationMessage message, bool deliveredForCurrentLogin)
    {
        public NotificationMessage Message { get; set; } = message;
        public bool DeliveredForCurrentLogin { get; set; } = deliveredForCurrentLogin;
    }
}
