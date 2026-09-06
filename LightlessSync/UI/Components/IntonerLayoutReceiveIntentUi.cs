using LightlessSync.API.Data.Enum;
using LightlessSync.Services.Intoner;

namespace LightlessSync.UI.Components;

internal static class IntonerLayoutReceiveIntentUi
{
    internal static bool CanToggle(IntonerLayoutUiState state)
        => state.ServerUnavailableReason is null
            && (state.ReceiveIntent
                || state.Summary?.Availability == IntonerLayoutPublicationAvailability.Available);

    internal static string FormatToggleAction(
        IntonerLayoutUiState state,
        bool inputEnabled)
    {
        if (!inputEnabled || !CanToggle(state))
            return string.Empty;

        return state.ReceiveIntent
            ? "Click to unsubscribe from this layout."
            : "Click to subscribe to this published layout.";
    }
}
