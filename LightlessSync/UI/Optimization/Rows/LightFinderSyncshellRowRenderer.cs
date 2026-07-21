using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.Group;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Components;

namespace LightlessSync.UI.Optimization.Rows;

public sealed class LightFinderSyncshellRowRenderer
{
    private readonly UiSharedService               _uiSharedService;
    private readonly LightFinderSyncshellService   _syncshellService;
    private readonly LightlessMediator             _mediator;
    private readonly JoinSyncshellUI               _joinSyncshellUi;

    private LightFinderPendingSyncshellJoin? _pendingJoin;
    private int _joinPreparationRunning;

    public LightFinderSyncshellRowRenderer(
        UiSharedService uiSharedService,
        LightFinderSyncshellService syncshellService,
        LightlessMediator mediator,
        JoinSyncshellUI joinSyncshellUi)
    {
        _uiSharedService = uiSharedService;
        _syncshellService = syncshellService;
        _mediator = mediator;
        _joinSyncshellUi = joinSyncshellUi;
    }

    public void Draw(LightFinderNearbySyncshell entry, ImGuiHoveredFlags hoverFlags, ref bool suppressRowClick)
    {
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(
            FontAwesomeIcon.Users,
            entry.IsOwnBroadcast ? UIColors.Get("LightlessGreen") : UIColors.Get("LightlessPurple"));
        ImGui.SameLine();
        float labelStart = ImGui.GetCursorPosX();

        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float right = ImGui.GetWindowContentRegionMin().X + UiSharedService.GetWindowContentRegionWidth();
        right -= _uiSharedService.GetIconButtonSize(FontAwesomeIcon.SignInAlt).X;
        DrawJoinButton(entry, right, hoverFlags, ref suppressRowClick);

        ImGui.SameLine(labelStart);
        ImGui.TextUnformatted(UiText.ClipToWidth(entry.Shell.Group.AliasOrGID, MathF.Max(1f, right - labelStart - spacing)));
    }

    public void OpenProfile(LightFinderNearbySyncshell entry)
        => _mediator.Publish(new GroupProfileOpenStandaloneMessage(entry.Shell.Group));

    public void ProcessJoinRequest()
    {
        LightFinderPendingSyncshellJoin? pending = Interlocked.Exchange(ref _pendingJoin, null);
        if (pending is null || _joinSyncshellUi.IsActive)
            return;

        _joinSyncshellUi.OpenConfirmation(new SyncshellJoinConfirmationRequest(
            pending.Info,
            pending.Permissions,
            permissions => _syncshellService.FinalizeJoinAsync(pending, permissions)));
    }

    private void DrawJoinButton(
        LightFinderNearbySyncshell entry,
        float cursorX,
        ImGuiHoveredFlags hoverFlags,
        ref bool suppressRowClick)
    {
        bool preparing = Volatile.Read(ref _joinPreparationRunning) != 0;
        bool joinOpen = _joinSyncshellUi.IsActive;
        bool unavailable = entry.IsOwnBroadcast
            || entry.AlreadyJoined
            || preparing
            || joinOpen;
        using (ImRaii.Disabled(unavailable))
        {
            bool clicked = UiRowActionButton.DrawHighlightedRowIcon(
                _uiSharedService,
                FontAwesomeIcon.SignInAlt,
                cursorX,
                hoverFlags,
                ref suppressRowClick);
            if (clicked)
                _ = PrepareJoinAsync(entry.Shell);
        }

        string tooltip = entry.IsOwnBroadcast
            ? "You cannot join your own broadcast."
            : entry.AlreadyJoined
                ? "Already a member of this Syncshell."
                : preparing
                    ? "Preparing Syncshell join."
                    : joinOpen ? "A Syncshell join is already open." : "Join Syncshell.";
        UiSharedService.AttachToolTip(tooltip);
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
