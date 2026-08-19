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
    private readonly PostingPreview _preview;
    private readonly AnimatedHeader _animatedHeader = new();

    private PostingFormState _state = new();
    private bool _confirmOpen;
    private string _templateStatus = string.Empty;
    private bool _templateStatusIsError;
    private bool _saveTemplateConfirmOpen;
    private bool _shouldOpenSaveTemplateConfirm;
    private bool _shouldOpenImportMissingPrompt;
    private bool _importMissingPromptOpen;
    private PostingTemplateLoadResult? _pendingImport;
    private List<string> _missingImportFiles = new();

    public CreatePostingUi(
        ILogger<CreatePostingUi> logger,
        LightlessMediator mediator,
        ApiController apiController,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        CommunityBoardManager manager,
        DalamudUtilService dalamudUtilService,
        PairUiService pairUiService,
        ImageAssetService imageAssets,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Create Posting###LightlessSyncCreatePosting", performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _manager = manager;
        _dalamudUtilService = dalamudUtilService;
        _pairUiService = pairUiService;
        _preview = new PostingPreview("create", manager, imageAssets, uiSharedService, mediator);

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
        PostingFormWidgets.RerollTitleHint();
        _state = new PostingFormState();
        if (_dalamudUtilService.TryGetCurrentWorld(out World playerWorld))
            _state.SelectedWorld = playerWorld;
        _confirmOpen = false;
        _templateStatus = string.Empty;
        _templateStatusIsError = false;
        _saveTemplateConfirmOpen = false;
        _shouldOpenSaveTemplateConfirm = false;
        _shouldOpenImportMissingPrompt = false;
        _importMissingPromptOpen = false;
        _pendingImport = null;
        _missingImportFiles = new();
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
        _preview.Release();
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        _preview.Release();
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

        _preview.Draw(_state, original: null);

        DrawForm();

        if (_shouldOpenSaveTemplateConfirm)
        {
            _shouldOpenSaveTemplateConfirm = false;
            _saveTemplateConfirmOpen = true;
            ImGui.OpenPopup("##posting_save_template_confirm");
        }
        if (_shouldOpenImportMissingPrompt)
        {
            _shouldOpenImportMissingPrompt = false;
            _importMissingPromptOpen = true;
            ImGui.OpenPopup("##posting_import_missing");
        }

        DrawConfirmPopup();
        DrawSaveTemplateConfirmPopup();
        DrawImportMissingPopup();
    }

    private void DrawForm()
    {
        var scale = ImGuiHelpers.GlobalScale;
        DrawTemplateToolbar(scale);

        var available = ImGui.GetContentRegionAvail();
        var footerHeight = 80f * scale;
        var scrollHeight = MathF.Max(120f * scale, available.Y - footerHeight);

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(36f, 18f) * scale))
        using (var scroll = ImRaii.Child("##posting_form_scroll", new Vector2(available.X, scrollHeight), false,
                   ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            if (!scroll) return;

            PostingFormWidgets.Section("Basics", () =>
            {
                PostingFormWidgets.TitleInput("##posting_title", ref _state.Title);

                ImGuiHelpers.ScaledDummy(4f);
                PostingFormWidgets.DescriptionInput("##posting_desc", ref _state.Description);
            });

            PostingFormWidgets.Section("World", () =>
            {
                if (!_dalamudUtilService.TryGetCurrentWorld(out World playerWorld))
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                        ImGui.TextWrapped("Could not detect your current world. Log in to choose a world.");
                    return;
                }

                IReadOnlyList<World> visible = FfxivTravelMap.GetVisibleWorlds(playerWorld);
                if (visible.Count == 0)
                {
                    using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                        ImGui.TextWrapped("No worlds are available for your region.");
                    return;
                }

                if (!visible.Contains(_state.SelectedWorld))
                    _state.SelectedWorld = playerWorld;

                ImGui.TextUnformatted("Posting world");
                ImGui.SameLine();
                using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.60f, 0.85f)))
                    ImGui.TextUnformatted("(where your event takes place)");
                PostingFormWidgets.WorldPicker("##posting_world", ref _state.SelectedWorld, visible);
            });

            PostingFormWidgets.Section("Schedule", () =>
            {
                PostingFormWidgets.DateTimeRow("Starts", ref _state.Start);
                ImGuiHelpers.ScaledDummy(4f);

                var maxEnd = _state.Start.AddHours(24);
                PostingFormWidgets.DateTimeRow("Ends", ref _state.End);
                if (_state.End > maxEnd) _state.End = maxEnd;

                ImGuiHelpers.ScaledDummy(4f);
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Clock, "Set as 24-hour event"))
                    _state.End = _state.Start.AddHours(24);

                ImGuiHelpers.ScaledDummy(2f);
                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                    ImGui.TextWrapped("Events can run up to 24 hours. End time cannot be changed after creation.");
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
                PostingFormWidgets.GroupAttachSection(_state, owned, editMode: false);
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

    private void DrawTemplateToolbar(float scale)
    {
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(32f, 0f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 4f) * scale))
        using (var bar = ImRaii.Child("##posting_template_bar",
                   new Vector2(-1f, 50f * scale), false, ImGuiWindowFlags.NoBackground))
        {
            if (!bar) return;

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileImport, "Import template"))
                PickImportTemplate();
            ImGui.SameLine();
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileExport, "Save as template"))
                _shouldOpenSaveTemplateConfirm = true;

            if (!string.IsNullOrEmpty(_templateStatus))
            {
                ImGui.SameLine();
                var color = _templateStatusIsError
                    ? UIColors.Get("LightlessYellow")
                    : new Vector4(0.65f, 0.85f, 0.65f, 0.95f);
                using (ImRaii.PushColor(ImGuiCol.Text, color))
                    ImGui.TextUnformatted(_templateStatus);
            }
        }
        ImGuiHelpers.ScaledDummy(4f);
    }

    private void PickImportTemplate()
    {
        _uiSharedService.FileDialogManager.OpenFileDialog(
            "Import posting template", "JSON{.json}", (success, file) =>
        {
            if (!success || string.IsNullOrEmpty(file)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await PostingTemplate.LoadAsync(file).ConfigureAwait(false);
                    if (result is null)
                    {
                        _templateStatus = "Template file could not be parsed.";
                        _templateStatusIsError = true;
                        return;
                    }

                    var missing = new List<string>();
                    if (!string.IsNullOrEmpty(result.Template.ImageFileName) && result.ImageBytes is null)
                        missing.Add(result.Template.ImageFileName);
                    if (!string.IsNullOrEmpty(result.Template.BannerFileName) && result.BannerBytes is null)
                        missing.Add(result.Template.BannerFileName);

                    if (missing.Count > 0)
                    {
                        _pendingImport = result;
                        _missingImportFiles = missing;
                        _shouldOpenImportMissingPrompt = true;
                        return;
                    }

                    await ApplyImportAsync(result).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to import posting template");
                    _templateStatus = "Failed to import template.";
                    _templateStatusIsError = true;
                }
            });
        });
    }

    private async Task ApplyImportAsync(PostingTemplateLoadResult result)
    {
        _state.ApplyFromTemplate(result.Template);
        var notes = new List<string>();

        if (_state.AttachGroup && !_state.AttachTempGroup && !string.IsNullOrEmpty(_state.SelectedOwnedGroupGid))
        {
            var owned = _pairUiService.GetSnapshot().Groups
                .Where(g => string.Equals(g.Owner.UID, _apiController.UID, StringComparison.Ordinal))
                .Select(g => g.Group.GID)
                .ToHashSet(StringComparer.Ordinal);
            if (!owned.Contains(_state.SelectedOwnedGroupGid))
            {
                notes.Add($"owned syncshell '{_state.SelectedOwnedGroupGid}' not available, syncshell choice cleared");
                _state.AttachGroup = false;
                _state.AttachTempGroup = false;
                _state.SelectedOwnedGroupGid = null;
            }
        }

        if (!string.IsNullOrEmpty(result.Template.ImageFileName))
        {
            if (result.ImageBytes is null)
            {
                notes.Add($"image '{result.Template.ImageFileName}' missing, skipped");
                _state.QueuedImage = null;
                _state.ImageError = false;
            }
            else if (await PostingTemplate.ValidateImageBytesAsync(result.ImageBytes, 512, 512)
                         .ConfigureAwait(false))
            {
                _state.QueuedImage = result.ImageBytes;
                _state.ImageError = false;
            }
            else
            {
                _state.QueuedImage = null;
                _state.ImageError = true;
                notes.Add("image rejected (PNG/JPG/WEBP ≤ 512×512, < 2 MiB)");
            }
        }

        if (!string.IsNullOrEmpty(result.Template.BannerFileName))
        {
            if (result.BannerBytes is null)
            {
                notes.Add($"banner '{result.Template.BannerFileName}' missing, skipped");
                _state.QueuedBanner = null;
                _state.BannerError = false;
            }
            else if (await PostingTemplate.ValidateImageBytesAsync(result.BannerBytes, 840, 260)
                         .ConfigureAwait(false))
            {
                _state.QueuedBanner = result.BannerBytes;
                _state.BannerError = false;
            }
            else
            {
                _state.QueuedBanner = null;
                _state.BannerError = true;
                notes.Add("banner rejected (PNG/JPG/WEBP ≤ 840×260, < 2 MiB)");
            }
        }

        _templateStatus = notes.Count == 0
            ? "Template imported."
            : "Imported — " + string.Join("; ", notes);
        _templateStatusIsError = notes.Any(n => n.Contains("rejected", StringComparison.OrdinalIgnoreCase));
    }

    private void DrawSaveTemplateConfirmPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_save_template_confirm", ref _saveTemplateConfirmOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Save posting template");
        ImGuiHelpers.ScaledDummy(6f);

        var wrapAt = ImGui.GetCursorPosX() + (440f * ImGuiHelpers.GlobalScale);
        ImGui.PushTextWrapPos(wrapAt);
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
            ImGui.TextUnformatted("The image and banner files will be saved next to the JSON.");
        ImGui.TextUnformatted("When re-importing, those files must remain in the same folder as the JSON... otherwise they will be ignored.");
        ImGui.PopTextWrapPos();

        ImGuiHelpers.ScaledDummy(8f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileExport, "Continue"))
        {
            ImGui.CloseCurrentPopup();
            _saveTemplateConfirmOpen = false;
            PickSaveTemplate();
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _saveTemplateConfirmOpen = false;
        }
    }

    private void DrawImportMissingPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_import_missing", ref _importMissingPromptOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Image file(s) missing");
        ImGuiHelpers.ScaledDummy(4f);

        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
            ImGui.TextWrapped("The template references the following file(s) that were not found in the same folder:");

        ImGuiHelpers.ScaledDummy(4f);
        foreach (var file in _missingImportFiles)
        {
            ImGui.BulletText(file);
        }
        ImGuiHelpers.ScaledDummy(6f);
        ImGui.TextWrapped("Continue without them, or cancel the import?");
        ImGuiHelpers.ScaledDummy(8f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, "Continue"))
        {
            var pending = _pendingImport;
            ImGui.CloseCurrentPopup();
            _importMissingPromptOpen = false;
            _pendingImport = null;
            _missingImportFiles = new();
            if (pending != null)
                _ = Task.Run(async () => await ApplyImportAsync(pending).ConfigureAwait(false));
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _importMissingPromptOpen = false;
            _pendingImport = null;
            _missingImportFiles = new();
            _templateStatus = "Import cancelled.";
            _templateStatusIsError = false;
        }
    }

    private void PickSaveTemplate()
    {
        var defaultName = string.IsNullOrWhiteSpace(_state.Title)
            ? "posting-template"
            : SanitizeFileName(_state.Title);

        _uiSharedService.FileDialogManager.SaveFileDialog(
            "Save posting template", "JSON{.json}", defaultName, ".json", (success, file) =>
        {
            if (!success || string.IsNullOrEmpty(file)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var template = PostingTemplate.FromFormState(_state);
                    await PostingTemplate.SaveAsync(file, template,
                        _state.QueuedImage, _state.QueuedBanner).ConfigureAwait(false);
                    _templateStatus = "Template saved.";
                    _templateStatusIsError = false;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to save posting template");
                    _templateStatus = "Failed to save template.";
                    _templateStatusIsError = true;
                }
            });
        });
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (clean.Length > 60) clean = clean[..60].TrimEnd();
        return string.IsNullOrWhiteSpace(clean) ? "posting-template" : clean;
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
            && _state.End > _state.Start;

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
            if (!_dalamudUtilService.TryGetCurrentWorld(out World callerWorld))
            {
                _state.SubmitError = "Could not detect your current world. Log in and try again.";
                return;
            }

            IReadOnlyList<World> visible = FfxivTravelMap.GetVisibleWorlds(callerWorld);
            if (!visible.Contains(_state.SelectedWorld))
            {
                _state.SubmitError = "Select a valid world for this posting.";
                return;
            }

            var maxStart = DateTimeOffset.UtcNow.AddMonths(1);
            if (_state.Start > maxStart)
            {
                _state.Start = maxStart;
                _state.End = _state.End > maxStart.AddHours(24) ? maxStart.AddHours(24) : _state.End;
            }

            var request = new PostingCreateRequest
            {
                Title = _state.Title.Trim(),
                Description = _state.Description.Trim(),
                StartTime = _state.Start.ToUniversalTime(),
                EndTime = _state.End.ToUniversalTime(),
                Tags = _state.SelectedTagIds.ToArray(),
                ServerId = _state.SelectedWorld,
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

            await _manager.RefreshAsync(callerWorld, force: true).ConfigureAwait(false);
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
