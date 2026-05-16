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
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public class CreatePostingUi : WindowMediatorSubscriberBase
{
    private const string ImageFilter = "Images{.png,.jpg,.jpeg,.webp,.bmp}";

    private readonly ApiController _apiController;
    private readonly LightlessConfigService _configService;
    private readonly CommunityBoardManager _manager;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly PairUiService _pairUiService;
    private readonly UiSharedService _uiSharedService;
    private readonly AnimatedHeader _animatedHeader = new();

    private PostingFormState _state = new();
    private bool _confirmOpen;

    public CreatePostingUi(
        ILogger<CreatePostingUi> logger,
        LightlessMediator mediator,
        ApiController apiController,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        CommunityBoardManager manager,
        DalamudUtilService dalamudUtilService,
        PairUiService pairUiService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Create Posting###LightlessSyncCreatePosting", performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _manager = manager;
        _dalamudUtilService = dalamudUtilService;
        _pairUiService = pairUiService;

        _animatedHeader.Height = 85f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 100f;

        Flags = ImGuiWindowFlags.NoCollapse;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(620f, 720f),
            MaximumSize = new Vector2(900f, 1400f),
        };

        Mediator.Subscribe<OpenCreatePostingMessage>(this, _ =>
        {
            IsOpen = true;
        });
        Mediator.Subscribe<DisconnectedMessage>(this, _ => IsOpen = false);
    }

    public override void OnOpen()
    {
        _state = new PostingFormState();
        _confirmOpen = false;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        var contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.Draw(contentWidth, (_, _) => { });

        ImGuiHelpers.ScaledDummy(28f);
        using (_uiSharedService.UidFont.Push())
        {
            var title = "Create posting";
            var size = ImGui.CalcTextSize(title);
            ImGui.SetCursorPosX((contentWidth - size.X) * 0.5f);
            ImGui.TextUnformatted(title);
        }
        ImGuiHelpers.ScaledDummy(22f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(14f);

        DrawForm();
        DrawConfirmPopup();
    }

    private void DrawForm()
    {
        var available = ImGui.GetContentRegionAvail();
        var scale = ImGuiHelpers.GlobalScale;
        var footerHeight = 80f * scale;

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(32f, 8f) * scale))
        using (var scroll = ImRaii.Child("##posting_form_scroll", new Vector2(available.X, available.Y - footerHeight), false))
        {
            if (!scroll) return;

            PostingFormWidgets.Section("Basics", () =>
            {
                PostingFormWidgets.TitleInput("##posting_title", ref _state.Title);

                ImGuiHelpers.ScaledDummy(4f);
                ImGui.TextUnformatted("Description");
                ImGui.InputTextMultiline("##posting_desc", ref _state.Description, 1500,
                    new Vector2(-1f, 120f * ImGuiHelpers.GlobalScale));
            });

            PostingFormWidgets.Section("Schedule", () =>
            {
                PostingFormWidgets.DateTimeRow("Starts", ref _state.StartLocal);
                ImGuiHelpers.ScaledDummy(4f);
                PostingFormWidgets.DateTimeRow("Ends", ref _state.EndLocal);
                ImGuiHelpers.ScaledDummy(2f);
                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                    ImGui.TextWrapped("End time cannot be changed after creation. Choose carefully.");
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
                PostingFormWidgets.GroupAttachSection(_uiSharedService, _state, owned, editMode: false);
            });

            PostingFormWidgets.Section("Image", () =>
                PostingFormWidgets.DrawImageSlot(_uiSharedService, _state, PickImage));

            PostingFormWidgets.Section("Banner", () =>
                PostingFormWidgets.DrawBannerSlot(_uiSharedService, _state, PickBanner));

            PostingFormWidgets.Section("Location", () => PostingFormWidgets.LocationSection(_state));

            PostingFormWidgets.Section("Tags", () => PostingFormWidgets.TagPicker("##posting_tags", _state.SelectedTagIds));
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
            && !string.IsNullOrWhiteSpace(_state.Description)
            && _state.EndLocal > _state.StartLocal;

        var submitText = _state.IsSubmitting ? "Posting…" : "Create";

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(16f, 8f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 4f) * scale))
        {
            var btnSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Plus, submitText);
            ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - btnSize - rightMargin);

            using (ImRaii.Disabled(!canSubmit))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, submitText))
                {
                    _confirmOpen = true;
                    ImGui.OpenPopup("##posting_create_confirm");
                }
            }
        }
    }

    private void DrawConfirmPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_create_confirm", ref _confirmOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Heads up before you post:");
        ImGuiHelpers.ScaledDummy(4f);
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.85f))
        {
            ImGui.BulletText("End time cannot be changed after creation.");
            ImGui.BulletText("Syncshell settings cannot be changed (only the temporary syncshell password is editable).");
            ImGui.BulletText("All other fields can be edited later.");
        }
        ImGuiHelpers.ScaledDummy(8f);

        using (ImRaii.Disabled(_state.IsSubmitting))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, _state.IsSubmitting ? "Posting…" : "Confirm"))
            {
                _ = SubmitAsync();
            }
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _confirmOpen = false;
        }
    }

    private async Task SubmitAsync()
    {
        if (_state.IsSubmitting) return;
        _state.IsSubmitting = true;
        _state.SubmitError = string.Empty;

        try
        {
            var world = ResolvePlayerWorld();
            if (world == null)
            {
                _state.SubmitError = "Could not detect your current world. Log in and try again.";
                return;
            }

            var request = new PostingCreateRequest
            {
                Title = _state.Title.Trim(),
                Description = _state.Description.Trim(),
                StartTime = ToUtcOffset(_state.StartLocal),
                EndTime = ToUtcOffset(_state.EndLocal),
                Tags = _state.SelectedTagIds.ToArray(),
                ServerId = world.Value,
                IsNSFW = _state.IsNSFW,
                Open = _state.Open,
                HasTempGroup = _state.AttachGroup && _state.AttachTempGroup,
                TempGroupPW = _state.AttachGroup && _state.AttachTempGroup
                    ? (string.IsNullOrEmpty(_state.TempGroupPassword) ? null : _state.TempGroupPassword)
                    : null,
                GroupGID = _state.AttachGroup && !_state.AttachTempGroup ? _state.SelectedOwnedGroupGid : null,
                ImageBase64 = _state.BuildImageBase64(),
                BannerImageBase64 = _state.BuildBannerBase64(),
                Location = _state.BuildLocation(),
            };

            var result = await _apiController.CommunityBoardCreatePosting(request).ConfigureAwait(false);
            if (result is null)
            {
                _state.SubmitError = "Server rejected the posting. Check the fields and try again.";
                return;
            }

            await _manager.RefreshAsync(world.Value).ConfigureAwait(false);
            Mediator.Publish(new CommunityBoardUpdatedMessage());
            IsOpen = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create posting");
            _state.SubmitError = "Something went wrong. Please try again.";
        }
        finally
        {
            _state.IsSubmitting = false;
            _confirmOpen = false;
        }
    }

    private static DateTimeOffset ToUtcOffset(DateTime local)
    {
        var utc = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private World? ResolvePlayerWorld()
    {
        try
        {
            var id = _dalamudUtilService.GetWorldId();
            if (id == 0) return null;
            return (World)(int)id;
        }
        catch
        {
            return null;
        }
    }

    private void PickImage()
    {
        _uiSharedService.FileDialogManager.OpenFileDialog("Select posting image", ImageFilter, (success, file) =>
        {
            if (!success) return;
            _ = Task.Run(async () =>
            {
                var bytes = await TryReadValidatedImageAsync(file, 512, 512).ConfigureAwait(false);
                if (bytes is null)
                {
                    _state.ImageError = true;
                    return;
                }
                _state.ImageError = false;
                _state.QueuedImage = bytes;
            });
        });
    }

    private void PickBanner()
    {
        _uiSharedService.FileDialogManager.OpenFileDialog("Select posting banner", ImageFilter, (success, file) =>
        {
            if (!success) return;
            _ = Task.Run(async () =>
            {
                var bytes = await TryReadValidatedImageAsync(file, 840, 260).ConfigureAwait(false);
                if (bytes is null)
                {
                    _state.BannerError = true;
                    return;
                }
                _state.BannerError = false;
                _state.QueuedBanner = bytes;
            });
        });
    }

    private static async Task<byte[]?> TryReadValidatedImageAsync(string filePath, int maxWidth, int maxHeight)
    {
        var fileContent = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
        if (fileContent.Length > 2000 * 1024) return null;

        var stream = new MemoryStream(fileContent);
        await using (stream.ConfigureAwait(false))
        {
            var format = await Image.DetectFormatAsync(stream).ConfigureAwait(false);
            if (format is null) return null;
        }

        using var image = Image.Load<Rgba32>(fileContent);
        if (image.Width > maxWidth || image.Height > maxHeight) return null;
        return fileContent;
    }
}
