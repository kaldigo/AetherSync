using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;

namespace LightlessSync.Services.Notifications;

internal static class NotificationDeliveryPolicy
{
    public static bool RequiresAdditionalChat(NotificationMessage message, NotificationLocation configuredLocation)
        => message.Delivery == NotificationDelivery.RequireChat && !IncludesChat(configuredLocation);

    public static string FormatChatContent(string? title, string? message)
    {
        var normalizedTitle = title?.Trim() ?? string.Empty;
        var normalizedMessage = message?.Trim() ?? string.Empty;
        if (normalizedTitle.Length == 0)
        {
            return normalizedMessage;
        }

        return normalizedMessage.Length == 0
            ? normalizedTitle
            : $"{normalizedTitle}: {normalizedMessage}";
    }

    private static bool IncludesChat(NotificationLocation location)
        => location is NotificationLocation.Chat
            or NotificationLocation.Both
            or NotificationLocation.ChatAndLightlessUi;
}
