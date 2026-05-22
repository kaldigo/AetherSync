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

public class EditPostingUi : WindowMediatorSubscriberBase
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
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Edit Posting###LightlessSyncEditPosting", performanceCollectorService)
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

        Mediator.Subscribe<OpenEditPostingMessage>(this, msg =>
        {
            _original = msg.Posting;
            _state = PostingFormState.FromExisting(msg.Posting);
            IsOpen = true;
        });
        Mediator.Subscribe<DisconnectedMessage>(this, _ => IsOpen = false);
    }

    public override void OnOpen()
    {
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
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

        DrawForm();
    }

    private void DrawForm()
    {
        var available = ImGui.GetContentRegionAvail();
        var scale = ImGuiHelpers.GlobalScale;
        var footerHeight = 80f * scale;

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(36f, 18f) * scale))
        using (var scroll = ImRaii.Child("##posting_edit_scroll", new Vector2(available.X, available.Y - footerHeight), false,
                   ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            if (!scroll) return;

            PostingFormWidgets.Section("Basics", () =>
            {
                PostingFormWidgets.TitleInput("##posting_edit_title", ref _state.Title);

                ImGuiHelpers.ScaledDummy(4f);
                ImGui.TextUnformatted("Description");
                ImGui.InputTextMultiline("##posting_edit_desc", ref _state.Description, 1500,
                    new Vector2(-1f, 120f * ImGuiHelpers.GlobalScale));
            });

            PostingFormWidgets.Section("Schedule", () =>
            {
                PostingFormWidgets.DateTimeRow("Starts", ref _state.StartLocal);
                ImGuiHelpers.ScaledDummy(4f);
                PostingFormWidgets.DateTimeRow("Ends", ref _state.EndLocal, disabled: true);
                ImGuiHelpers.ScaledDummy(2f);
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.65f))
                    ImGui.TextWrapped("End time is locked. Start time can still be moved (the 24h limit still applies on the server).");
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
                PostingFormWidgets.GroupAttachSection(_uiSharedService, _state, owned, editMode: true, originallyAttached: originallyAttached);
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
        if (_state.IsSubmitting || _original is null) return;
        _state.IsSubmitting = true;
        _state.SubmitError = string.Empty;

        try
        {
            var request = new PostingEditRequest
            {
                Guid = _original.Guid,
                Title = _state.Title.Trim(),
                Description = _state.Description.Trim(),
                StartTime = ToUtcOffset(_state.StartLocal),
                EndTime = _original.EndTime.ToUniversalTime(),
                Tags = _state.SelectedTagIds.ToArray(),
                IsNSFW = _state.IsNSFW,
                Open = _state.Open,
                TempGroupPW = _state.AttachGroup && _state.AttachTempGroup
                    ? (string.IsNullOrEmpty(_state.TempGroupPassword) ? null : _state.TempGroupPassword)
                    : null,
                ImageBase64 = _state.BuildImageBase64(),
                BannerImageBase64 = _state.BuildBannerBase64(),
                Location = _state.BuildLocation(),
            };

            var result = await _apiController.CommunityBoardEditPosting(request).ConfigureAwait(false);
            if (result is null)
            {
                _state.SubmitError = "Server rejected the edit. Check the fields and try again.";
                return;
            }

            _manager.InvalidateImage(_original.Guid);
            var world = ResolvePlayerWorld();
            if (world != null)
                await _manager.RefreshAsync(world.Value, force: true).ConfigureAwait(false);
            Mediator.Publish(new CommunityBoardUpdatedMessage());
            IsOpen = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to edit posting {guid}", _original.Guid);
            _state.SubmitError = "Something went wrong. Please try again.";
        }
        finally
        {
            _state.IsSubmitting = false;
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
