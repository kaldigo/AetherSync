namespace LightlessSync.WebAPI.SignalR.Utils;

internal static class HubExceptionClassifier
{
    internal static bool IsMissingMethod(Exception exception)
        => exception.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase);
}
