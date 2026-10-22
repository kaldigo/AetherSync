using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public class EditPostingUi : WindowMediatorSubscriberBase
{

    private readonly ApiController _apiController;
    private readonly LightlessConfigService _configService;
    private readonly CommunityBoardManager _manager;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly PairUiService _pairUiService;
    private readonly UiSharedService _uiSharedService;
    private readonly PostingPreview _preview;
    private readonly AnimatedHeader _animatedHeader = new();

    private PostingFormState _state = new();
    private PostingDto? _original;

    public EditPostingUi(
        ILogger<EditPostingUi> logger,
        LightlessMediator mediator,
        ApiController apiController,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        CommunityBoardManager manager,
        DalamudUtilService dalamudUtilService,
        PairUiService pairUiService,
        ImageAssetService imageAssets,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Edit Posting###LightlessSyncEditPosting", performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _manager = manager;
        _dalamudUtilService = dalamudUtilService;
        _pairUiService = pairUiService;
        _preview = new PostingPreview("edit", manager, imageAssets, uiSharedService, mediator);

        _animatedHeader.Height = 85f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 100f;

        Flags = ImGuiWindowFlags.NoCollapse;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(620f, 720f),
            MaximumSize = new Vector2(900f, 1400f),
        };

        SubscribeUi<OpenEditPostingMessage>(msg =>
        {
            _original = msg.Posting;
            _state = PostingFormState.FromExisting(msg.Posting);
            _preview.Release();
            IsOpen = true;
        });
        SubscribeUi<DisconnectedMessage>(_ => IsOpen = false);
    }

    public override void OnOpen()
    {
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        _preview.Release();
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        if (_original is null)
        {
            ImGui.TextUnformatted("Nothing to edit.");
            return;
        }

        var contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.Draw(contentWidth, (_, _) => { });

        ImGuiHelpers.ScaledDummy(28f);
        using (_uiSharedService.UidFont.Push())
        {
            var title = "Edit posting";
            var size = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX((contentWidth - size.X) * 0.5f);
            ImGui.TextUnformatted(title);
        }
        ImGuiHelpers.ScaledDummy(22f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(14f);

        _preview.Draw(_state, _original);

        DrawForm();
    }

    private void DrawForm()
    {
        var available = ImGui.GetContentRegionAvail();
        var scale = ImGuiHelpers.GlobalScale;
        var footerHeight = 80f * scale;
        var scrollHeight = MathF.Max(120f * scale, available.Y - footerHeight);

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(36f, 18f) * scale))
        using (var scroll = ImRaii.Child("##posting_edit_scroll", new Vector2(available.X, scrollHeight), false,
                   ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            if (!scroll) return;

            PostingFormWidgets.Section("Basics", () =>
            {
                PostingFormWidgets.TitleInput("##posting_edit_title", ref _state.Title);

                ImGuiHelpers.ScaledDummy(4f);
                PostingFormWidgets.DescriptionInput("##posting_edit_desc", ref _state.Description);
            });

            PostingFormWidgets.Section("Schedule", () =>
            {
                var minStart = _state.End.AddHours(-24);
                PostingFormWidgets.DateTimeRow("Starts", ref _state.Start);
                if (_state.Start < minStart) _state.Start = minStart;
                if (_state.Start > _state.End) _state.Start = _state.End;

                ImGuiHelpers.ScaledDummy(4f);
                PostingFormWidgets.DateTimeRow("Ends", ref _state.End, disabled: true);
                ImGuiHelpers.ScaledDummy(2f);
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.65f))
                    ImGui.TextWrapped("End time is locked. Start time can move within the 24-hour window before the end.");
            });

            PostingFormWidgets.Section("Visibility", () =>
            {
                ImGui.Checkbox("NSFW", ref _state.IsNSFW);
            });

            PostingFormWidgets.Section("Syncshell", () =>
            {
                var owned = _pairUiService.GetSnapshot().Groups
                    .Where(g => string.Equals(g.Owner.UID, _apiController.UID, StringComparison.Ordinal))
                    .ToList();
                var originallyAttached = _original is not null
                    && (_original.HasTempGroup || !string.IsNullOrEmpty(_original.GroupGID));
                PostingFormWidgets.GroupAttachSection(_state, owned, editMode: true, originallyAttached: originallyAttached);
            });

            PostingFormWidgets.Section("Image", () =>
                PostingFormWidgets.DrawImageSlot(_uiSharedService, _state, PickImage));

            PostingFormWidgets.Section("Banner", () =>
                PostingFormWidgets.DrawBannerSlot(_uiSharedService, _state, PickBanner));

            PostingFormWidgets.Section("Location", () => PostingFormWidgets.LocationSection(_state));

            PostingFormWidgets.Section("Tags", () => PostingFormWidgets.TagPicker("##posting_edit_tags", _state.SelectedTagIds));
        }

        DrawFooter();
    }

    private void DrawFooter()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var rightMargin = 18f * scale;

        if (!string.IsNullOrEmpty(_state.SubmitError))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextWrapped(_state.SubmitError);
        }

        ImGuiHelpers.ScaledDummy(8f);

        var canSubmit = !_state.IsSubmitting
            && !string.IsNullOrWhiteSpace(_state.Title)
            && !string.IsNullOrWhiteSpace(_state.Description);

        var btnText = _state.IsSubmitting ? "Saving…" : "Save changes";

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(16f, 8f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 4f) * scale))
        {
            var btnSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Save, btnText);
            ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - btnSize - rightMargin);

            using (ImRaii.Disabled(!canSubmit))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, btnText))
                {
                    _ = SubmitAsync();
                }
            }
        }
    }

    private async Task SubmitAsync()
    {
        var state = _state;
        var original = _original;
        ApiConnectionSession? session = null;
        string? error = null;
        bool close = false;
        if (state.IsSubmitting || original is null) return;
        state.IsSubmitting = true;
        state.SubmitError = string.Empty;

        try
        {
            var request = new PostingEditRequest
            {
                Guid = original.Guid,
                Title = state.Title.Trim(),
                Description = state.Description.Trim(),
                StartTime = state.Start.ToUniversalTime(),
                EndTime = original.EndTime.ToUniversalTime(),
                Tags = state.SelectedTagIds.ToArray(),
                IsNSFW = state.IsNSFW,
                Open = state.Open,
                TempGroupPW = state.AttachGroup && state.AttachTempGroup
                    ? (string.IsNullOrEmpty(state.TempGroupPassword) ? null : state.TempGroupPassword)
                    : null,
                Location = state.BuildLocation(),
            };

            session = _apiController.ConnectionSession ?? throw new InvalidOperationException("Not connected");
            var image = state.QueuedImage;
            var banner = state.QueuedBanner;
            var result = await Task.Run(() => _apiController.CommunityBoardEditPosting(session, request with
            {
                ImageBase64 = PostingFormState.EncodeImage(image),
                BannerImageBase64 = PostingFormState.EncodeImage(banner),
            })).ConfigureAwait(false);
            if (result is null)
            {
                error = "Server rejected the edit. Check the fields and try again.";
                return;
            }

            if (!_apiController.IsCurrentConnectionSession(session)) return;
            _manager.InvalidateImages(original);
            if (_dalamudUtilService.TryGetCurrentWorld(out World world))
                await _manager.RefreshAsync(world, force: true).ConfigureAwait(false);
            Mediator.Publish(new CommunityBoardUpdatedMessage());
            close = true;
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to edit posting {guid}", original.Guid);
            error = "Something went wrong. Please try again.";
        }
        finally
        {
            QueueUiAction(() =>
            {
                if (!ReferenceEquals(state, _state)) return;
                state.IsSubmitting = false;
                if (error is not null)
                    state.SubmitError = error;
                if (close && session is not null && _apiController.IsCurrentConnectionSession(session))
                    IsOpen = false;
            });
        }
    }

    private void PickImage()
        => _state.PickImage(_uiSharedService, QueueUiAction, () => _state);

    private void PickBanner()
        => _state.PickImage(_uiSharedService, QueueUiAction, () => _state, banner: true);
}
