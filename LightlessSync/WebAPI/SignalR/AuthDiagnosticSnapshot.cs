using LightlessSync.WebAPI.SignalR.Utils;

namespace LightlessSync.WebAPI.SignalR;

public sealed record AuthDiagnosticSnapshot(
    ServerState ServerState,
    TimeSpan TimeInServerState,
    System.Net.HttpStatusCode? LastFailureStatus,
    string? LastFailureReason,
    TimeSpan? TimeSinceLastFailure);
