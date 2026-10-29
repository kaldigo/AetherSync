using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System;
using System.Numerics;
using System.Threading.Tasks;

namespace LightlessSync.UI;

public class CreateSyncshellUI : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private readonly LightlessConfigService _configService;
    private readonly AnimatedHeader _animatedHeader = new();

    private bool _errorGroupCreate;
    private bool _isCreating;
    private bool _usePassword = true;
    private GroupJoinDto? _lastCreatedGroup;
    private int _requestVersion;

    public CreateSyncshellUI(
        ILogger<CreateSyncshellUI> logger,
        LightlessMediator lightlessMediator,
        ApiController apiController,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, lightlessMediator, "Create new Syncshell###LightlessSyncCreateSyncshell", performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;

        SizeConstraints = new()
        {
            MinimumSize = new(540, 440),
            MaximumSize = new(540, 440)
        };

        _animatedHeader.Height = 85f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 90f;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;

        Flags = ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse;

        SubscribeUi<DisconnectedMessage>((_) => IsOpen = false);
    }

    public override void OnOpen()
    {
        ++_requestVersion;
        _lastCreatedGroup = null;
        _errorGroupCreate = false;
        _isCreating = false;
        _usePassword = true;
    }

    public override void OnClose()
    {
        ++_requestVersion;
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        DrawHeader();

        if (_lastCreatedGroup == null)
            DrawCreateForm();
        else
            DrawSuccessView();
    }

    private void DrawHeader()
    {
        var contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.Draw(contentWidth, (_, _) => { });

        var title = _lastCreatedGroup != null ? "Syncshell Created" : "Create new Syncshell";

        using (_uiSharedService.UidFont.Push())
        {
            var textSize = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX((contentWidth - textSize.X) * 0.5f);
            ImGui.TextUnformatted(title);
        }

        ImGui.Separator();
    }

    private void DrawCreateForm()
    {
        var contentWidth = ImGui.GetContentRegionAvail().X;
        var formWidth = MathF.Max(200f, contentWidth - (40f * ImGuiHelpers.GlobalScale));

        ImGuiHelpers.ScaledDummy(15f);

        var descText = "Creating a new Syncshell will use your current preferred permissions as defaults.\n" +
                       $"• You can own up to {_apiController.ServerInfo.MaxGroupsCreatedByUser} Syncshells\n" +
                       $"• You can join up to {_apiController.ServerInfo.MaxGroupsJoinedByUser} Syncshells\n" +
                       $"• Max {_apiController.ServerInfo.MaxGroupUserCount} users per Syncshell";

        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
        {
            var textSize = ImGui.CalcTextSize(descText);
            ImGui.SetCursorPosX((contentWidth - textSize.X) * 0.5f);
            ImGui.TextUnformatted(descText);
        }

        ImGuiHelpers.ScaledDummy(20f);

        var permsLabel = "YOUR DEFAULT PERMISSIONS";
        ImGui.SetCursorPosX((contentWidth - ImGui.CalcTextSize(permsLabel).X) * 0.5f);
        SectionLabel(permsLabel);

        ImGui.SetCursorPosX((contentWidth - 230f) * 0.5f);
        using (ImRaii.Group())
        {
            DrawPermChip("Sounds", !_apiController.DefaultPermissions!.DisableGroupSounds);
            ImGui.SameLine();
            DrawPermChip("Animations", !_apiController.DefaultPermissions!.DisableGroupAnimations);
            ImGui.SameLine();
            DrawPermChip("VFX", !_apiController.DefaultPermissions!.DisableGroupVFX);
        }

        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.5f))
        {
            ImGuiHelpers.ScaledDummy(5f);
            var note = "(You can change these later in settings)";
            ImGui.SetCursorPosX((contentWidth - ImGui.CalcTextSize(note).X) * 0.5f);
            ImGui.TextUnformatted(note);
        }

        ImGuiHelpers.ScaledDummy(18f);

        var passwordLabel = "Password protect this syncshell?";
        var labelWidth = ImGui.CalcTextSize(passwordLabel).X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;
        ImGui.SetCursorPosX((contentWidth - labelWidth) * 0.5f);
        ImGui.Checkbox(passwordLabel, ref _usePassword);

        if (!_usePassword)
        {
            ImGuiHelpers.ScaledDummy(6f);
            var warning = "WARNING: ANYONE with the syncshell ID will be able to join without a password.";
            ImGui.SetCursorPosX((contentWidth - formWidth) * 0.5f);
            using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.30f, 0.10f, 0.10f, 0.30f)))
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10, 8)))
            using (ImRaii.Child("##noPwWarn", new Vector2(formWidth, ImGui.CalcTextSize(warning).Y + 20f), false,
                       ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                UiSharedService.ColorTextWrapped(warning, UIColors.Get("LightlessYellow"));
            }
        }

        ImGuiHelpers.ScaledDummy(14f);

        var btnText = _isCreating ? "Creating..." : "Create Syncshell";
        var btnIcon = _isCreating ? FontAwesomeIcon.Spinner : FontAwesomeIcon.Plus;
        var btnWidth = ImGui.CalcTextSize(btnText).X + 35f;

        ImGui.SetCursorPosX((contentWidth - btnWidth) * 0.5f);

        using (ImRaii.Disabled(_isCreating))
        {
            if (_uiSharedService.IconTextButton(btnIcon, btnText))
            {
                _ = ExecuteCreateAsync();
            }
        }

        DrawCreateError((contentWidth - formWidth) * 0.5f, formWidth);
    }

    private async Task ExecuteCreateAsync()
    {
        if (_isCreating) return;
        int version = _requestVersion;
        var session = _apiController.ConnectionSession;
        GroupJoinDto? created = null;
        bool failed = false;
        _isCreating = true;
        _errorGroupCreate = false;
        try
        {
            if (session is null) throw new InvalidOperationException("Not connected");
            created = await _apiController.GroupCreate(session, _usePassword).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create syncshell");
            failed = true;
        }
        finally
        {
            QueueUiAction(() =>
            {
                if (version != _requestVersion) return;
                _isCreating = false;
                if (!ReferenceEquals(session, _apiController.ConnectionSession)) return;
                _errorGroupCreate = failed;
                _lastCreatedGroup = created;
            });
        }
    }

    private void DrawCreateError(float startX, float formWidth)
    {
        if (!_errorGroupCreate) return;

        ImGuiHelpers.ScaledDummy(15f);
        ImGui.SetCursorPosX(startX);

        var errorText = "Something went wrong during creation of a new Syncshell.\nPlease try again later.";
        var boxHeight = ImGui.CalcTextSize(errorText).Y + (ImGui.GetStyle().WindowPadding.Y * 3f);

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.3f, 0.1f, 0.1f, 0.3f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10, 10)))
        using (ImRaii.Child("##createErrorBox", new Vector2(formWidth, boxHeight), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            UiSharedService.ColorTextWrapped(errorText, UIColors.Get("LightlessYellow"));
        }
    }

    private void DrawSuccessView()
    {
        var group = _lastCreatedGroup!;
        var contentWidth = ImGui.GetContentRegionAvail().X;

        ImGuiHelpers.ScaledDummy(10f);

        ImGui.SetCursorPosX((contentWidth - ImGui.CalcTextSize("Syncshell Created Successfully!").X) * 0.5f);
        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Syncshell Created Successfully!");

        ImGuiHelpers.ScaledDummy(15f);

        var boxWidth = MathF.Max(200f, contentWidth - (40f * ImGuiHelpers.GlobalScale));
        ImGui.SetCursorPosX((contentWidth - boxWidth) * 0.5f);

        var hasPassword = !string.IsNullOrEmpty(group.Password);
        var boxHeight = hasPassword ? 85f : 55f;

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.18f, 0.14f, 0.04f, 0.35f)))
        using (ImRaii.PushColor(ImGuiCol.Border, new Vector4(0.55f, 0.40f, 0.08f, 0.40f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(15, 15)))
        using (ImRaii.Child("##credentialsBox", new Vector2(boxWidth, boxHeight), true, ImGuiWindowFlags.NoScrollbar))
        {
            ImGui.TextDisabled("Syncshell ID:");
            ImGui.SameLine(160f);
            ImGui.TextUnformatted(group.Group.GID);

            if (hasPassword)
            {
                ImGuiHelpers.ScaledDummy(4f);

                ImGui.TextDisabled("Syncshell Password:");
                ImGui.SameLine(160f);
                ImGui.TextColored(UIColors.Get("LightlessYellow"), group.Password);

                ImGui.SameLine();

                ImGui.SetCursorPosX(ImGui.GetWindowWidth() - 40f);
                if (_uiSharedService.IconButton(FontAwesomeIcon.Copy))
                {
                    ImGui.SetClipboardText(group.Password);
                }
                if (ImGui.IsItemHovered()) UiSharedService.DrawLightlessTooltipText("Copy Password");
            }
        }

        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.6f))
        {
            ImGuiHelpers.ScaledDummy(4f);
            var pwdNote = hasPassword
                ? "You can change this password later at any time."
                : "No password... anyone with the ID can join. You can add one in the syncshell admin menu later.";
            ImGui.SetCursorPosX((contentWidth - ImGui.CalcTextSize(pwdNote).X) * 0.55f);
            ImGui.TextUnformatted(pwdNote);
        }

        ImGuiHelpers.ScaledDummy(15f);

        var appliedLabel = "APPLIED PERMISSIONS";
        ImGui.SetCursorPosX((contentWidth - ImGui.CalcTextSize(appliedLabel).X) * 0.5f);
        SectionLabel(appliedLabel);

        ImGui.SetCursorPosX((contentWidth - 230f) * 0.5f);
        using (ImRaii.Group())
        {
            DrawPermChip("Sounds", !group.GroupUserPreferredPermissions.IsDisableSounds());
            ImGui.SameLine();
            DrawPermChip("Animations", !group.GroupUserPreferredPermissions.IsDisableAnimations());
            ImGui.SameLine();
            DrawPermChip("VFX", !group.GroupUserPreferredPermissions.IsDisableVFX());
        }

        var windowHeight = ImGui.GetWindowSize().Y;
        ImGui.SetCursorPosY(windowHeight - 50f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(6f);

        var btnText = "Close";
        var btnWidthClose = ImGui.CalcTextSize(btnText).X + 35f;
        ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - btnWidthClose);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, btnText))
        {
            IsOpen = false;
        }
    }

    private static void DrawPermChip(string label, bool enabled)
    {
        var bg = enabled ? new Vector4(0.17f, 0.47f, 0.27f, 0.25f) : new Vector4(0.55f, 0.18f, 0.18f, 0.20f);
        var border = enabled ? new Vector4(0.24f, 0.63f, 0.35f, 0.45f) : new Vector4(0.70f, 0.24f, 0.24f, 0.40f);

        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(1f, 1f, 1f, 1f)))
        using (ImRaii.PushColor(ImGuiCol.Button, bg))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, bg))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, bg))
        using (ImRaii.PushColor(ImGuiCol.Border, border))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f))
        {
            ImGui.SmallButton($"  {label}  ");
        }
    }

    private static void SectionLabel(string text)
    {
        ImGui.TextDisabled(text.ToUpperInvariant());
        ImGuiHelpers.ScaledDummy(2f);
    }
}