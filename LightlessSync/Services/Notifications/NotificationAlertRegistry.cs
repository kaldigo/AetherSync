using LightlessSync.Services.Mediator;

namespace LightlessSync.Services.Notifications;

internal enum NotificationAlertChange
{
    None,
    Deliver,
    RefreshVisual,
}

internal readonly record struct NotificationAlertUpdate(
    NotificationAlertChange Change,
    NotificationMessage? Message);

internal sealed class NotificationAlertRegistry
{
    private readonly Dictionary<string, ActiveAlert> _activeAlerts = new(StringComparer.Ordinal);

    public NotificationAlertUpdate Activate(NotificationMessage message, bool isLoggedIn)
    {
        if (string.IsNullOrWhiteSpace(message.AlertKey))
        {
            throw new ArgumentException("Active alerts require a stable key.", nameof(message));
        }

        if (_activeAlerts.TryGetValue(message.AlertKey, out var active))
        {
            var presentationChanged = !HasSamePresentation(active.Message, message);
            active.Message = message;
            if (!isLoggedIn || active.DeliveredForCurrentLogin)
            {
                var change = isLoggedIn && presentationChanged
                    ? NotificationAlertChange.RefreshVisual
                    : NotificationAlertChange.None;
                return new NotificationAlertUpdate(change, change == NotificationAlertChange.None ? null : message);
            }

            active.DeliveredForCurrentLogin = true;
            return new NotificationAlertUpdate(NotificationAlertChange.Deliver, message);
        }

        _activeAlerts.Add(message.AlertKey, new ActiveAlert(message, isLoggedIn));
        return isLoggedIn
            ? new NotificationAlertUpdate(NotificationAlertChange.Deliver, message)
            : default;
    }

    public IReadOnlyList<NotificationMessage> MarkLoggedIn()
    {
        var pending = new List<NotificationMessage>();
        foreach (var alert in _activeAlerts.Values)
        {
            if (alert.DeliveredForCurrentLogin)
            {
                continue;
            }

            alert.DeliveredForCurrentLogin = true;
            pending.Add(alert.Message);
        }

        return pending;
    }

    public void MarkLoggedOut()
    {
        foreach (var alert in _activeAlerts.Values)
        {
            alert.DeliveredForCurrentLogin = false;
        }
    }

    public bool Resolve(string alertKey) => _activeAlerts.Remove(alertKey);

    private static bool HasSamePresentation(NotificationMessage first, NotificationMessage second)
    {
        if (!string.Equals(first.Title, second.Title, StringComparison.Ordinal)
            || !string.Equals(first.Message, second.Message, StringComparison.Ordinal)
            || first.Type != second.Type
            || first.TimeShownOnScreen != second.TimeShownOnScreen)
        {
            return false;
        }

        var actionCount = first.Actions?.Count ?? 0;
        if (actionCount != (second.Actions?.Count ?? 0))
        {
            return false;
        }

        for (var index = 0; index < actionCount; ++index)
        {
            var firstAction = first.Actions![index];
            var secondAction = second.Actions![index];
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
