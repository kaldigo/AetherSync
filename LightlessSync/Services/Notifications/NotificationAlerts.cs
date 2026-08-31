using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Models;

namespace LightlessSync.Services.Notifications;

internal static class NotificationAlerts
{
    public static NotificationMessage Required(string title, string message, NotificationType type,
        TimeSpan? duration = null, List<LightlessNotificationAction>? actions = null)
        => new(title, message, type, duration, actions, Delivery: NotificationDelivery.RequireChat);

    public static NotificationMessage Active(string alertKey, string title, string message, NotificationType type,
        TimeSpan? duration = null, List<LightlessNotificationAction>? actions = null,
        NotificationDelivery delivery = NotificationDelivery.RequireChat)
        => new(title, message, type, duration, actions, Delivery: delivery, AlertKey: alertKey);

    public static NotificationAlertResolvedMessage Resolved(string alertKey) => new(alertKey);
}
