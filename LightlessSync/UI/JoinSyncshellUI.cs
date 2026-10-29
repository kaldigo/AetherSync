using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Components;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

public class JoinSyncshellUI : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private readonly PairUiService _pairUiService;
    private readonly LightlessConfigService _configService;
    private readonly SyncshellJoinConfirmation _joinConfirmation;
    private readonly AnimatedHeader _animatedHeader = new();

    private string _desiredSyncshellToJoin = string.Empty;
    private string _syncshellPassword = string.Empty;

    private SyncshellJoinConfirmationRequest? _confirmation;
    private SyncshellJoinConfirmationRequest? _queuedConfirmation;

    private bool _isJoining;
    private bool _isFinalizing;
    private bool _joinLookupFailed;
    private bool _subscribeToIntonerLayout;
    private int _requestVersion;

    public JoinSyncshellUI(
        ILogger<JoinSyncshellUI> logger,
        LightlessMediator mediator,
        PairUiService pairUiService,
        UiSharedService uiSharedService,
        ApiController apiController,
        LightlessConfigService configService,
        DalamudUtilService dalamudUtil,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Join existing Syncshell###LightlessSyncJoinSyncshell", performanceCollectorService)
    {
        _uiSharedService = uiSharedService;
        _apiController = apiController;
        _configService = configService;
        _pairUiService = pairUiService;
        _joinConfirmation = new SyncshellJoinConfirmation(uiSharedService, dalamudUtil);

        ApplySizeConstraints();

        _animatedHeader.Height = 85f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 90f;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;

        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize;

        SubscribeUi<DisconnectedMessage>(_ => IsOpen = false);
    }

    private void ApplySizeConstraints()
    {
        Vector2 baseSize = new Vector2(400f, 460f) * ImGuiHelpers.GlobalScale;
        SizeConstraints = new()
        {
            MinimumSize = baseSize,
            MaximumSize = baseSize
        };
    }

    public override void OnOpen()
    {
        ApplySizeConstraints();
        Reset(Interlocked.Exchange(ref _queuedConfirmation, null));
    }

    internal bool IsActive
        => IsOpen || Volatile.Read(ref _queuedConfirmation) is not null;

    internal void OpenConfirmation(SyncshellJoinConfirmationRequest confirmation)
    {
        if (IsOpen)
        {
            Reset(confirmation);
            return;
        }

        Interlocked.Exchange(ref _queuedConfirmation, confirmation);
        IsOpen = true;
    }

    private void Reset(SyncshellJoinConfirmationRequest? confirmation)
    {
        ++_requestVersion;
        _desiredSyncshellToJoin = string.Empty;
        _syncshellPassword = string.Empty;
        _confirmation = confirmation;
        _isJoining = false;
        _isFinalizing = false;
        _joinLookupFailed = false;
        _subscribeToIntonerLayout = false;
    }

    public override void OnClose()
    {
        ++_requestVersion;
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        DrawHeader();

        if (HasValidJoinInfo())
            DrawFinalizeView();
        else
            DrawJoinForm();
    }

    private bool HasValidJoinInfo()
        => _confirmation is not null;

    private void DrawHeader()
    {
        float contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.Draw(contentWidth, (_, _) => { });

        string title = HasValidJoinInfo()
            ? $"Finalize join - {_confirmation!.Info.GroupAliasOrGID}"
            : "Join Syncshell";

        using (_uiSharedService.UidFont.Push())
        {
            Vector2 textSize = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX((contentWidth - textSize.X) * 0.5f);
            ImGui.TextUnformatted(title);
        }

        ImGui.Separator();
    }

    private void DrawJoinForm()
    {
        float contentWidth = ImGui.GetContentRegionAvail().X;
        float formWidth = MathF.Max(200f, contentWidth - (40f * ImGuiHelpers.GlobalScale));

        ImGuiHelpers.ScaledDummy(5f);
        int syncshellCount = _pairUiService.GetSnapshot().Groups.Count;
        string description = $"You are currently in {syncshellCount} syncshell(s). You can join up to {_apiController.ServerInfo.MaxGroupsJoinedByUser}.\n"
                             + "Joining will pair you with all users automatically.\n"
                             + "Permissions will follow your preferred defaults.";

        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
        {
            Vector2 textSize = ImGui.CalcTextSize(description);
            ImGui.SetCursorPosX((contentWidth - textSize.X) * 0.5f);
            ImGui.TextUnformatted(description);
        }

        ImGuiHelpers.ScaledDummy(15f);
        float formStartX = (contentWidth - formWidth) * 0.5f;

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(10f, 8f)))
        {
            InputField("Syncshell ID", "##syncshellId", "Enter Syncshell ID", ref _desiredSyncshellToJoin, false, formStartX, formWidth);
            InputField("Password (if required)", "##syncshellpw", "Leave empty if none", ref _syncshellPassword, true, formStartX, formWidth);
        }

        ImGuiHelpers.ScaledDummy(8f);
        string buttonText = _isJoining ? "Joining..." : "Join Syncshell";
        FontAwesomeIcon buttonIcon = _isJoining ? FontAwesomeIcon.Spinner : FontAwesomeIcon.Plus;
        float buttonWidth = ImGui.CalcTextSize(buttonText).X + 35f;
        ImGui.SetCursorPosX(formStartX + ((formWidth - buttonWidth) * 0.5f));

        using (ImRaii.Disabled(_isJoining || string.IsNullOrEmpty(_desiredSyncshellToJoin)))
        {
            if (_uiSharedService.IconTextButton(buttonIcon, buttonText))
                _ = ExecuteJoinAsync();
        }

        DrawJoinError(formStartX, formWidth);
    }

    private async Task ExecuteJoinAsync()
    {
        if (_isJoining) return;
        int version = _requestVersion;
        string password = _syncshellPassword;
        var session = _apiController.ConnectionSession;
        GroupJoinInfoDto? result = null;
        DefaultPermissionsDto? permissions = null;
        _isJoining = true;
        try
        {
            if (session is null) throw new InvalidOperationException("Not connected");
            permissions = session.Connection.DefaultPreferredPermissions.DeepClone()!;
            result = await _apiController.GroupJoin(session, new GroupPasswordDto(
                new API.Data.GroupData(_desiredSyncshellToJoin),
                password)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to join Syncshell");
        }
        finally
        {
            QueueUiAction(() =>
            {
                if (version != _requestVersion) return;
                _isJoining = false;
                if (!ReferenceEquals(session, _apiController.ConnectionSession)) return;
                _joinLookupFailed = result is not { Success: true };
                if (result is { Success: true } && session is not null)
                {
                    _confirmation = new SyncshellJoinConfirmationRequest(result, permissions!,
                        (preferred, subscribe) => FinalizeNormalJoinAsync(session, result, password, preferred, subscribe));
                }
                _syncshellPassword = string.Empty;
            });
        }
    }

    private void DrawJoinError(float formStartX, float formWidth)
    {
        if (!_joinLookupFailed)
            return;

        ImGui.SetCursorPosX(formStartX);
        const string ErrorText = "Failed to join Syncshell:\n"
                                 + "• Invalid ID or password\n"
                                 + "• Already joined or banned\n"
                                 + "• Syncshell full or syncshell locked";
        float boxHeight = ImGui.CalcTextSize(ErrorText).Y + ImGui.GetStyle().WindowPadding.Y;

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.3f, 0.1f, 0.1f, 0.3f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f)))
        using (var child = ImRaii.Child("##joinErrorBox", new Vector2(formWidth, boxHeight), false,
                   ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (child)
                UiSharedService.ColorTextWrapped(ErrorText, UIColors.Get("LightlessYellow"));
        }
    }

    private async Task<bool> FinalizeNormalJoinAsync(
        ApiConnectionSession session,
        GroupJoinInfoDto info,
        string password,
        DefaultPermissionsDto ownPermissions,
        bool subscribeToIntonerLayout)
    {
        GroupUserPreferredPermissions permissions = GroupUserPreferredPermissions.NoneSet;
        permissions.SetDisableSounds(ownPermissions.DisableGroupSounds);
        permissions.SetDisableAnimations(ownPermissions.DisableGroupAnimations);
        permissions.SetDisableVFX(ownPermissions.DisableGroupVFX);

        bool joined = await _apiController.GroupJoinFinalize(session,
            new GroupJoinDto(info.Group, password, permissions)
            {
                SubscribeToIntonerLayout = subscribeToIntonerLayout,
            }).ConfigureAwait(false);
        if (joined)
            Mediator.Publish(new UserJoinedSyncshell(info.Group.GID));
        return joined;
    }

    private void DrawFinalizeView()
    {
        SyncshellJoinConfirmationRequest confirmation = _confirmation!;
        GroupJoinInfoDto info = confirmation.Info;
        ImGuiHelpers.ScaledDummy(5f);
        _joinConfirmation.DrawDetails(info, confirmation.Permissions, ref _subscribeToIntonerLayout);

        float footerHeight = ImGui.GetFrameHeightWithSpacing()
                             + ImGui.GetStyle().ItemSpacing.Y
                             + (6f * ImGuiHelpers.GlobalScale);
        float pinnedY = ImGui.GetWindowSize().Y - footerHeight - ImGui.GetStyle().WindowPadding.Y;
        ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), pinnedY));
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(6f);

        if (_joinConfirmation.DrawAction($"Finalize and join {info.GroupAliasOrGID}"))
            _ = FinalizeJoinWithStateAsync(confirmation);
    }

    private async Task FinalizeJoinWithStateAsync(SyncshellJoinConfirmationRequest confirmation)
    {
        if (_isFinalizing)
            return;

        _isFinalizing = true;
        int version = _requestVersion;
        bool joined = false;
        try
        {
            joined = await confirmation.FinalizeAsync(
                confirmation.Permissions,
                _subscribeToIntonerLayout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to finalize Syncshell join");
        }
        finally
        {
            QueueUiAction(() =>
            {
                if (version != _requestVersion || !ReferenceEquals(confirmation, _confirmation)) return;
                _isFinalizing = false;
                if (joined)
                    IsOpen = false;
                else
                {
                    _confirmation = null;
                    _subscribeToIntonerLayout = false;
                    _joinLookupFailed = true;
                }
            });
        }
    }

    private static void InputField(string label, string id, string hint, ref string value, bool password, float startX, float width)
    {
        ImGui.SetCursorPosX(startX);
        ImGui.TextDisabled(label);
        ImGui.SetCursorPosX(startX);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint(
            id,
            hint,
            ref value,
            50,
            password ? ImGuiInputTextFlags.Password : ImGuiInputTextFlags.None);
        ImGuiHelpers.ScaledDummy(6f);
    }
}