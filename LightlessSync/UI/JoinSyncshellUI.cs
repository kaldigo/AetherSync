using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Group;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

internal class JoinSyncshellUI : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private readonly PairUiService _pairUiService;
    private readonly LightlessConfigService _configService;
    private readonly AnimatedHeader _animatedHeader = new();

    private string _desiredSyncshellToJoin = string.Empty;
    private string _syncshellPassword = string.Empty;
    private string _previousPassword = string.Empty;

    private GroupJoinInfoDto? _groupJoinInfo;
    private DefaultPermissionsDto _ownPermissions = null!;

    private bool _isJoining;

    public JoinSyncshellUI(
        ILogger<JoinSyncshellUI> logger,
        LightlessMediator mediator,
        PairUiService pairUiService,
        UiSharedService uiSharedService,
        ApiController apiController,
        LightlessConfigService configService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Join existing Syncshell###LightlessSyncJoinSyncshell", performanceCollectorService)
    {
        _uiSharedService = uiSharedService;
        _apiController = apiController;
        _configService = configService;
        _pairUiService = pairUiService;

        ApplySizeConstraints();

        _animatedHeader.Height = 85f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 90f;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;

        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize;

        Mediator.Subscribe<DisconnectedMessage>(this, (_) => IsOpen = false);
    }

    private void ApplySizeConstraints()
    {
        var baseSize = new Vector2(400, 400) * ImGuiHelpers.GlobalScale;
        SizeConstraints = new()
        {
            MinimumSize = baseSize,
            MaximumSize = baseSize
        };
    }

    public override void OnOpen()
    {
        ApplySizeConstraints();

        _desiredSyncshellToJoin = string.Empty;
        _syncshellPassword = string.Empty;
        _previousPassword = string.Empty;
        _groupJoinInfo = null;
        _ownPermissions = _apiController.DefaultPermissions.DeepClone()!;
        _isJoining = false;
    }

    protected override void DrawInternal()
    {
        DrawHeader();

        if (!HasValidJoinInfo())
            DrawJoinForm();
        else
            DrawFinalizeView();
    }

    private bool HasValidJoinInfo()
        => _groupJoinInfo?.Success == true;

    private void DrawHeader()
    {
        var contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.Draw(contentWidth, (_, _) => { });

        var title = HasValidJoinInfo()
            ? $"Finalize join - {_groupJoinInfo!.GroupAliasOrGID}"
            : "Join Syncshell";

        using (_uiSharedService.UidFont.Push())
        {
            var textSize = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX((contentWidth - textSize.X) * 0.5f);
            ImGui.TextUnformatted(title);
        }

        ImGui.Separator();
    }

    private void DrawJoinForm()
    {
        var contentWidth = ImGui.GetContentRegionAvail().X;
        var formWidth = MathF.Max(200f, contentWidth - (40f * ImGuiHelpers.GlobalScale));

        ImGuiHelpers.ScaledDummy(5f);
        var amountSyncshells = _pairUiService.GetSnapshot().Groups.Count;

        var descText = $"You are currently in {amountSyncshells} syncshell(s). You can join up to {_apiController.ServerInfo.MaxGroupsJoinedByUser}.\n" +
                       "Joining will pair you with all users automatically.\n" +
                       "Permissions will follow your preferred defaults.";

        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.7f))
        {
            var textSize = ImGui.CalcTextSize(descText);
            ImGui.SetCursorPosX((contentWidth - textSize.X) * 0.5f);
            ImGui.TextUnformatted(descText);
        }

        ImGuiHelpers.ScaledDummy(15f);

        var formStartX = (contentWidth - formWidth) * 0.5f;

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(10, 8)))
        {
            InputField("Syncshell ID", "##syncshellId", "Enter Syncshell ID", ref _desiredSyncshellToJoin, false, formStartX, formWidth);
            InputField("Password", "##syncshellpw", "Enter password", ref _syncshellPassword, true, formStartX, formWidth);
        }

        ImGuiHelpers.ScaledDummy(8f);

        var btnText = _isJoining ? "Joining..." : "Join Syncshell";
        var btnIcon = _isJoining ? Dalamud.Interface.FontAwesomeIcon.Spinner : Dalamud.Interface.FontAwesomeIcon.Plus;
        var btnWidth = ImGui.CalcTextSize(btnText).X + 35f;

        ImGui.SetCursorPosX(formStartX + (formWidth - btnWidth) * 0.5f);

        using (ImRaii.Disabled(
                   _isJoining ||
                   string.IsNullOrEmpty(_desiredSyncshellToJoin) ||
                   string.IsNullOrEmpty(_syncshellPassword)))
        {
            if (_uiSharedService.IconTextButton(btnIcon, btnText))
            {
                _ = ExecuteJoinAsync();
            }
        }

        DrawJoinError(formStartX, formWidth);
    }

    private async Task ExecuteJoinAsync()
    {
        try
        {
            _isJoining = true;

            var result = await _apiController.GroupJoin(
                new GroupPasswordDto(
                    new API.Data.GroupData(_desiredSyncshellToJoin),
                    _syncshellPassword));

            _groupJoinInfo = result;
            _previousPassword = _syncshellPassword;
            _syncshellPassword = string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to join syncshell");
        }
        finally
        {
            _isJoining = false;
        }
    }

    private void DrawJoinError(float formStartX, float formWidth)
    {
        if (_groupJoinInfo == null || _groupJoinInfo.Success) return;

        ImGui.SetCursorPosX(formStartX);

        var errorText = "Failed to join Syncshell:\n" +
                        "• Invalid ID or password\n" +
                        "• Already joined or banned\n" +
                        "• Syncshell full or syncshell locked";

        var boxHeight = ImGui.CalcTextSize(errorText).Y + (ImGui.GetStyle().WindowPadding.Y);

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.3f, 0.1f, 0.1f, 0.3f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10, 10)))
        using (ImRaii.Child("##joinErrorBox", new Vector2(formWidth, boxHeight), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            UiSharedService.ColorTextWrapped(errorText, UIColors.Get("LightlessYellow"));
        }
    }

    private async Task FinalizeJoinAsync(GroupJoinInfoDto info)
    {
        try
        {
            var perms = GroupUserPreferredPermissions.NoneSet;
            perms.SetDisableSounds(_ownPermissions.DisableGroupSounds);
            perms.SetDisableAnimations(_ownPermissions.DisableGroupAnimations);
            perms.SetDisableVFX(_ownPermissions.DisableGroupVFX);

            await _apiController.GroupJoinFinalize(
                new GroupJoinDto(info.Group, _previousPassword, perms));

            Mediator.Publish(new UserJoinedSyncshell(info.Group.GID));
            IsOpen = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to finalize syncshell join");
        }
    }

    private void DrawFinalizeView()
    {
        var info = _groupJoinInfo!;

        ImGuiHelpers.ScaledDummy(5f);

        ImGui.TextUnformatted("Joining");
        ImGui.SameLine();
        ImGui.TextColored(UIColors.Get("LightlessPurple"), info.GroupAliasOrGID);
        ImGui.SameLine();
        ImGui.TextUnformatted($"owned by ");
        ImGui.SameLine();
        ImGui.TextColored(UIColors.Get("LightlessPurple"), info.OwnerAliasOrUID);

        ImGuiHelpers.ScaledDummy(10f);

        SectionLabel("Suggested Permissions");
        DrawPermissionChips(info);

        ImGuiHelpers.ScaledDummy(10f);

        if (HasPermissionMismatch(info))
            DrawPermissionDifferences(info);
        else
            DrawPermissionMatchNote();

        var footerHeight = ImGui.GetFrameHeightWithSpacing()
                           + ImGui.GetStyle().ItemSpacing.Y
                           + (6f * ImGuiHelpers.GlobalScale);
        var pinnedY = ImGui.GetWindowSize().Y - footerHeight - ImGui.GetStyle().WindowPadding.Y;
        ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), pinnedY));

        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(6f);

        var btnText = $"Finalize and join {info.GroupAliasOrGID}";

        var btnWidth = ImGui.CalcTextSize(btnText).X + (35f * ImGuiHelpers.GlobalScale);

        ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - btnWidth);

        if (_uiSharedService.IconTextButton(Dalamud.Interface.FontAwesomeIcon.Check, btnText))
        {
            _ = FinalizeJoinAsync(info);
        }
    }

    private static void DrawPermissionChips(GroupJoinInfoDto info)
    {
        DrawPermChip("Sounds", !info.GroupPermissions.IsPreferDisableSounds());
        ImGui.SameLine();
        DrawPermChip("Animations", !info.GroupPermissions.IsPreferDisableAnimations());
        ImGui.SameLine();
        DrawPermChip("VFX", !info.GroupPermissions.IsPreferDisableVFX());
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

    private void DrawPermissionDifferences(GroupJoinInfoDto info)
    {
        var lineHeight = ImGui.GetTextLineHeightWithSpacing();
        var height = (lineHeight * 5) + 60f;

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.18f, 0.14f, 0.04f, 0.35f)))
        using (ImRaii.PushColor(ImGuiCol.Border, new Vector4(0.55f, 0.40f, 0.08f, 0.40f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10, 10)))
        using (ImRaii.Child("##diffbox", new Vector2(-1, height), true, ImGuiWindowFlags.NoScrollbar))
        {
            UiSharedService.ColorText("Your defaults differ from suggested permissions", UIColors.Get("LightlessYellow"));
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(4f);

            using (var table = ImRaii.Table("##diffTable", 4, ImGuiTableFlags.PadOuterX))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 85f);
                    ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthStretch, 1.0f);
                    ImGui.TableSetupColumn("Suggested", ImGuiTableColumnFlags.WidthStretch, 1.2f);
                    ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 80f);

                    DrawPermissionDiffRow("Sounds", !_ownPermissions.DisableGroupSounds,
                        !info.GroupPermissions.IsPreferDisableSounds(),
                        v => _ownPermissions.DisableGroupSounds = !v, "sounds");

                    DrawPermissionDiffRow("Animations", !_ownPermissions.DisableGroupAnimations,
                        !info.GroupPermissions.IsPreferDisableAnimations(),
                        v => _ownPermissions.DisableGroupAnimations = !v, "anims");

                    DrawPermissionDiffRow("VFX", !_ownPermissions.DisableGroupVFX,
                        !info.GroupPermissions.IsPreferDisableVFX(),
                        v => _ownPermissions.DisableGroupVFX = !v, "vfx");
                }
            }
        }
    }

    private void DrawPermissionDiffRow(string label, bool current, bool suggested, Action<bool> apply, string id)
    {
        if (current == suggested) return;

        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(" ");
        ImGui.SameLine();
        _uiSharedService.BooleanToColoredIcon(current);
        ImGui.SameLine();
        ImGui.TextDisabled(current ? "enabled" : "disabled");

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("→");
        ImGui.SameLine();
        _uiSharedService.BooleanToColoredIcon(suggested);
        ImGui.SameLine();
        ImGui.TextDisabled(suggested ? "enabled" : "disabled");

        ImGui.TableNextColumn();
        using var _ = ImRaii.PushId(id);

        var btnWidth = ImGui.CalcTextSize("Apply").X + 35f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetColumnWidth() - btnWidth);

        if (_uiSharedService.IconTextButton(Dalamud.Interface.FontAwesomeIcon.ArrowRight, "Apply"))
            apply(suggested);
    }

    private static void DrawPermissionMatchNote()
    {
        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.1f, 0.1f, 0.1f, 0.5f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10, 10)))
        using (ImRaii.Child("##matchnote", new Vector2(-1, 40f), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            ImGui.TextDisabled("Your defaults already match the suggested permissions.");
        }
    }

    private bool HasPermissionMismatch(GroupJoinInfoDto info) => 
            info.GroupPermissions.IsPreferDisableSounds() != _ownPermissions.DisableGroupSounds
            || info.GroupPermissions.IsPreferDisableAnimations() != _ownPermissions.DisableGroupAnimations
            || info.GroupPermissions.IsPreferDisableVFX() != _ownPermissions.DisableGroupVFX;

    private static void SectionLabel(string text)
    {
        ImGui.TextDisabled(text.ToUpperInvariant());
        ImGuiHelpers.ScaledDummy(2f);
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