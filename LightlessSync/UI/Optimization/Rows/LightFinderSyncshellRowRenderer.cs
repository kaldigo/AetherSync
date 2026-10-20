using Dalamud.Bindings.ImGui;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Components;

namespace LightlessSync.UI.Optimization.Rows;

public sealed class LightFinderSyncshellRowRenderer
{
    private readonly LightFinderSyncshellService _syncshellService;
    private readonly LightlessMediator _mediator;
    private readonly JoinSyncshellUI _joinSyncshellUi;
    private readonly LightFinderSyncshellCardRenderer _cardRenderer;

    private LightFinderPendingSyncshellJoin? _pendingJoin;
    private int _joinPreparationRunning;

    public LightFinderSyncshellRowRenderer(
        LightFinderSyncshellService syncshellService,
        LightlessMediator mediator,
        JoinSyncshellUI joinSyncshellUi,
        LightFinderSyncshellCardRenderer cardRenderer)
    {
        _syncshellService = syncshellService;
        _mediator = mediator;
        _joinSyncshellUi = joinSyncshellUi;
        _cardRenderer = cardRenderer;
    }

    internal void DrawCard(
        LightFinderNearbySyncshell entry,
        UiFlatRowFrame frame,
        ImGuiHoveredFlags hoverFlags,
        ref bool suppressRowClick)
    {
        bool unavailable = IsJoinUnavailable(entry, out string tooltip);
        if (_cardRenderer.Draw(entry, frame, hoverFlags, unavailable, tooltip, ref suppressRowClick))
        {
            _ = PrepareJoinAsync(entry.Shell);
        }
    }

    public void OpenProfile(LightFinderNearbySyncshell entry)
        => _mediator.Publish(new GroupProfileOpenStandaloneMessage(entry.Shell.Group));

    public string GetProfileTooltip(LightFinderNearbySyncshell entry)
        => $"Broadcast by {entry.BroadcasterName}"
            + UiSharedService.TooltipSeparator
            + "Click or middle click to open the Syncshell profile.";

    public void ProcessJoinRequest()
    {
        LightFinderPendingSyncshellJoin? pending = Interlocked.Exchange(ref _pendingJoin, null);
        if (pending is null || _joinSyncshellUi.IsActive)
            return;

        _joinSyncshellUi.OpenConfirmation(new SyncshellJoinConfirmationRequest(
            pending.Info,
            pending.Permissions,
            (permissions, subscribe) => _syncshellService.FinalizeJoinAsync(pending, permissions, subscribe)));
    }

    private bool IsJoinUnavailable(LightFinderNearbySyncshell entry, out string tooltip)
    {
        bool preparing = Volatile.Read(ref _joinPreparationRunning) != 0;
        bool joinOpen = _joinSyncshellUi.IsActive;
        tooltip = entry.IsOwnBroadcast
            ? "You cannot join your own broadcast."
            : entry.AlreadyJoined
                ? "Already a member of this Syncshell."
                : preparing
                    ? "Preparing Syncshell join."
                    : joinOpen ? "A Syncshell join is already open." : "Join Syncshell.";
        return entry.IsOwnBroadcast || entry.AlreadyJoined || preparing || joinOpen;
    }

    private async Task PrepareJoinAsync(GroupJoinDto syncshell)
    {
        if (Interlocked.CompareExchange(ref _joinPreparationRunning, 1, 0) != 0)
            return;

        try
        {
            LightFinderPendingSyncshellJoin? pending = await _syncshellService.PrepareJoinAsync(syncshell).ConfigureAwait(false);
            Volatile.Write(ref _pendingJoin, pending);
        }
        finally
        {
            Volatile.Write(ref _joinPreparationRunning, 0);
        }
    }
}
