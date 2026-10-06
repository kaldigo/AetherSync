using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Components.Selection;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi
{
    private const int FrameHistoryLimit = 32;
    private const float FrameToolPanelWidth = 168f;
    private const float FrameMaxCanvasHeight = 960f;
    private const float FrameDoneButtonHeight = 32f;
    private const float FrameMinimumZoom = 1f;
    private const float FrameMaximumZoom = 4f;
    private const float FrameZoomStep = 0.5f;

    private readonly CenteredModal _frameEditorModal = new();
    private readonly ProfileFrameDraft _portraitFrameDraft = new(ProfileFrameKind.Portrait);
    private readonly ProfileFrameDraft _quickProfileFrameDraft = new(ProfileFrameKind.QuickProfile);
    private readonly List<ProfileFrameSnapshot> _frameUndo = [];
    private readonly List<ProfileFrameSnapshot> _frameRedo = [];

    private ProfileFrameDraft? _activeFrameDraft;
    private ProfileFrameSnapshot? _frameEditStart;
    private ProfileFrameSnapshot? _frameSessionStart;
    private FrameTool _frameTool = FrameTool.Pencil;
    private (int X, int Y)? _frameLastCell;
    private int _framePaletteIndex = 2;
    private bool _frameMirrorHorizontal = true;
    private bool _frameMirrorVertical = true;
    private bool _frameGridIsBlack;
    private float _frameZoom = FrameMinimumZoom;
    private bool _resetFrameCanvasScroll;

    private IEnumerable<ProfileFrameDraft> FrameDrafts
    {
        get
        {
            yield return _portraitFrameDraft;
            yield return _quickProfileFrameDraft;
        }
    }

    private void DrawProfileFrameControls(LightlessUserProfileData profile, ProfileFrameKind kind)
    {
        ProfileFrameDraft draft = GetFrameDraft(kind);
        EnsureFrameLoaded(draft);

        string description = kind == ProfileFrameKind.Portrait
            ? "Create a frame from inside the edges of your portrait."
            : "Create a frame around the quick profile card.";
        _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), description);

        if (draft.LoadCancellation is not null)
            ImGui.TextDisabled("Loading frame...");
        if (!string.IsNullOrEmpty(draft.Error))
        {
            UiSharedService.ColorTextWrapped(draft.Error, UIColors.Get("DimRed"));
            if (!draft.IsLoaded
                && draft.LoadCancellation is null
                && _uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Retry"))
            {
                draft.Error = string.Empty;
                EnsureFrameLoaded(draft);
            }
        }

        bool requiresPortrait = kind == ProfileFrameKind.Portrait && !HasProfilePortrait(profile);
        using (ImRaii.Disabled(requiresPortrait || !draft.IsLoaded || draft.IsSaving))
        {
            string label = kind == ProfileFrameKind.Portrait
                ? "Edit Portrait Frame"
                : "Edit Quick Profile Frame";
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.PaintBrush, label))
                OpenFrameEditor(draft);
        }
        if (requiresPortrait)
            UiSharedService.AttachToolTip("Upload or locally preview a portrait before creating the frame.");
    }

    private void DrawProfileFrameEditor(float scale)
    {
        if (_activeFrameDraft is not { } draft)
            return;

        ProfileFrameSpec spec = draft.Design.Spec;
        Vector2 workSize = ImGui.GetMainViewport().WorkSize;
        ImGuiStylePtr style = ImGui.GetStyle();
        float panelWidth = FrameToolPanelWidth * scale;
        float chromeWidth = style.WindowPadding.X * 2f + style.ItemSpacing.X + panelWidth;
        float chromeHeight = style.WindowPadding.Y * 2f + ImGui.GetFrameHeight();
        float availableCanvasHeight = MathF.Min(
            workSize.Y - chromeHeight,
            (workSize.X - chromeWidth) * spec.GridHeight / spec.GridWidth);
        float canvasHeight = MathF.Max(1f, MathF.Min(FrameMaxCanvasHeight * scale, availableCanvasHeight));
        Vector2 canvasSize = new(canvasHeight * spec.GridWidth / spec.GridHeight, canvasHeight);
        Vector2 windowSize = new(canvasSize.X + chromeWidth, canvasSize.Y + chromeHeight);
        string title = draft.Kind == ProfileFrameKind.Portrait
            ? "Portrait Frame Studio###LightlessSyncProfileFrameEditor"
            : "Quick Profile Frame Studio###LightlessSyncProfileFrameEditor";
        if (!_frameEditorModal.Draw(
                title,
                windowSize,
                windowSize,
                () => DrawFrameEditorContent(canvasSize, scale),
                ImGuiWindowFlags.Popup | ImGuiWindowFlags.Modal | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings)
            && !_frameEditorModal.IsOpen)
        {
            if (!draft.IsSaving && _frameSessionStart is not null)
                CancelFrameEditor();
        }
    }

    private void DrawFrameEditorContent(Vector2 canvasViewportSize, float scale)
    {
        using (ImRaii.Disabled(_activeFrameDraft?.IsSaving ?? true))
        {
            {
                using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
                using var canvas = ImRaii.Child(
                    "##ProfileFrameCanvasViewport",
                    canvasViewportSize,
                    false,
                    ImGuiWindowFlags.HorizontalScrollbar);
                if (canvas)
                {
                    DrawFrameCanvas(canvasViewportSize * _frameZoom, scale);
                    if (_resetFrameCanvasScroll)
                    {
                        ImGui.SetScrollX(0f);
                        ImGui.SetScrollY(0f);
                        _resetFrameCanvasScroll = false;
                    }
                }
            }
            ImGui.SameLine();
            using var tools = ImRaii.Child(
                "##ProfileFrameTools",
                new Vector2(FrameToolPanelWidth * scale, canvasViewportSize.Y),
                true);
            if (tools)
                DrawFrameToolPanel(scale);
        }
    }

    private void DrawFrameToolPanel(float scale)
    {
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Tools");
        DrawFrameToolGrid();
        ImGui.Separator();
        DrawFramePalette(scale);
        DrawFrameDoneButton(scale);
    }

    private void DrawFrameToolGrid()
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float buttonSize = MathF.Max(1f, (ImGui.GetContentRegionAvail().X - spacing * 3f) / 4f);
        if (DrawFrameIconButton(FontAwesomeIcon.PencilAlt, "Pencil", _frameTool == FrameTool.Pencil, buttonSize))
            _frameTool = FrameTool.Pencil;
        ImGui.SameLine();
        if (DrawFrameIconButton(FontAwesomeIcon.Eraser, "Eraser", _frameTool == FrameTool.Eraser, buttonSize))
            _frameTool = FrameTool.Eraser;
        ImGui.SameLine();
        if (DrawFrameIconButton(FontAwesomeIcon.ArrowsAltH, "Mirror horizontally", _frameMirrorHorizontal, buttonSize))
            _frameMirrorHorizontal = !_frameMirrorHorizontal;
        ImGui.SameLine();
        if (DrawFrameIconButton(FontAwesomeIcon.ArrowsAltV, "Mirror vertically", _frameMirrorVertical, buttonSize))
            _frameMirrorVertical = !_frameMirrorVertical;

        using (ImRaii.Disabled(_frameUndo.Count == 0))
        {
            if (DrawFrameIconButton(FontAwesomeIcon.Undo, "Undo", false, buttonSize))
                UndoFrameEdit();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_frameRedo.Count == 0))
        {
            if (DrawFrameIconButton(FontAwesomeIcon.Redo, "Redo", false, buttonSize))
                RedoFrameEdit();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_activeFrameDraft?.Design.IsEmpty ?? true))
        {
            if (DrawFrameIconButton(FontAwesomeIcon.Trash, "Clear frame", false, buttonSize))
                ClearFrameDesign();
        }
        ImGui.SameLine();
        if (DrawFrameGridColorButton(buttonSize))
            _frameGridIsBlack = !_frameGridIsBlack;

        using (ImRaii.Disabled(_frameZoom <= FrameMinimumZoom))
        {
            if (DrawFrameIconButton(FontAwesomeIcon.SearchMinus, "Zoom out", false, buttonSize))
                SetFrameZoom(_frameZoom - FrameZoomStep);
        }
        ImGui.SameLine();
        DrawFrameZoomStatus(buttonSize);
        ImGui.SameLine();
        using (ImRaii.Disabled(_frameZoom >= FrameMaximumZoom))
        {
            if (DrawFrameIconButton(FontAwesomeIcon.SearchPlus, "Zoom in", false, buttonSize))
                SetFrameZoom(_frameZoom + FrameZoomStep);
        }
        ImGui.SameLine();
        if (DrawFrameIconButton(
                FontAwesomeIcon.CompressArrowsAlt,
                "Reset zoom to fit the canvas. Drag using the middle mouse button to pan.",
                _frameZoom <= FrameMinimumZoom,
                buttonSize))
        {
            SetFrameZoom(FrameMinimumZoom);
        }
    }

    private bool DrawFrameIconButton(FontAwesomeIcon icon, string tooltip, bool selected, float buttonSize)
    {
        bool clicked;
        using (_uiSharedService.IconFont.Push())
        {
            if (selected)
            {
                using var buttonColor = ImRaii.PushColor(ImGuiCol.Button, UIColors.Get("LightlessPurple"));
                clicked = ImGui.Button(_uiSharedService.GetIconText(icon), new Vector2(buttonSize));
            }
            else
            {
                clicked = ImGui.Button(_uiSharedService.GetIconText(icon), new Vector2(buttonSize));
            }
        }

        UiSharedService.AttachToolTip(tooltip);
        return clicked;
    }

    private bool DrawFrameGridColorButton(float buttonSize)
    {
        Vector4 color = _frameGridIsBlack ? new Vector4(0f, 0f, 0f, 1f) : Vector4.One;
        bool clicked = ImGui.ColorButton(
            "##ProfileFrameGridColor",
            color,
            ImGuiColorEditFlags.NoTooltip,
            new Vector2(buttonSize));
        UiSharedService.AttachToolTip(_frameGridIsBlack
            ? "Grid color: black. Click for white."
            : "Grid color: white. Click for black.");
        return clicked;
    }

    private void DrawFrameZoomStatus(float buttonSize)
    {
        string label = $"{_frameZoom:0.#}x";
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = min + new Vector2(buttonSize);
        ImGui.Dummy(new Vector2(buttonSize));

        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.FrameBg), ImGui.GetStyle().FrameRounding);
        drawList.AddRect(min, max, ImGui.GetColorU32(ImGuiCol.Border), ImGui.GetStyle().FrameRounding);
        Vector2 textSize = ImGui.CalcTextSize(label);
        drawList.AddText(min + (new Vector2(buttonSize) - textSize) * 0.5f, ImGui.GetColorU32(ImGuiCol.TextDisabled), label);
        UiSharedService.AttachToolTip("Current canvas zoom");
    }

    private void DrawFrameDoneButton(float scale)
    {
        float buttonHeight = FrameDoneButtonHeight * scale;
        float actionY = ImGui.GetWindowHeight() - ImGui.GetStyle().WindowPadding.Y - buttonHeight;
        if (ImGui.GetCursorPosY() < actionY)
            ImGui.SetCursorPosY(actionY);

        if (!ImGui.Button("Done", new Vector2(-1f, buttonHeight)))
            return;

        FinishFrameEdit();
        RefreshFramePreview(_activeFrameDraft!);
        CloseFrameEditor();
    }

    private void DrawFrameCanvas(Vector2 canvasSize, float scale)
    {
        ProfileFrameDesign design = _activeFrameDraft!.Design;
        ProfileFrameSpec spec = design.Spec;
        ImGui.InvisibleButton("##ProfileFrameCanvas", canvasSize, ImGuiButtonFlags.MouseButtonLeft);
        Vector2 canvasMin = ImGui.GetItemRectMin();
        Vector2 canvasMax = ImGui.GetItemRectMax();
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(canvasMin, canvasMax, ImGui.GetColorU32(ImGuiCol.FrameBg), 4f * scale);

        float cellWidth = canvasSize.X / spec.GridWidth;
        float cellHeight = canvasSize.Y / spec.GridHeight;
        Vector2 cardInset = new(spec.OutsetCells * cellWidth, spec.OutsetCells * cellHeight);
        Vector2 cardMin = canvasMin + cardInset;
        Vector2 cardMax = canvasMax - cardInset;
        IDalamudTextureWrap? portrait = _portraitTexture;
        if (portrait is not null)
        {
            (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(
                portrait.Width,
                portrait.Height,
                cardMax.X - cardMin.X,
                cardMax.Y - cardMin.Y);
            drawList.AddImageRounded(portrait.Handle, cardMin, cardMax, uvMin, uvMax, uint.MaxValue, 4f * scale);
        }
        else
        {
            drawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(ImGuiCol.WindowBg), 4f * scale);
        }

        DrawFramePixels(drawList, canvasMin, canvasSize);
        DrawFrameGrid(drawList, canvasMin, canvasSize, scale);
        HandleFrameCanvasInput(canvasMin, canvasSize);
        HandleFrameCanvasPan();
    }

    private void DrawFramePixels(ImDrawListPtr drawList, Vector2 canvasMin, Vector2 canvasSize)
    {
        ProfileFrameDesign design = _activeFrameDraft!.Design;
        ProfileFrameSpec spec = design.Spec;
        float cellWidth = canvasSize.X / spec.GridWidth;
        float cellHeight = canvasSize.Y / spec.GridHeight;
        for (int y = 0; y < spec.GridHeight; y++)
        {
            int runStart = -1;
            byte runColor = 0;
            for (int x = 0; x <= spec.GridWidth; x++)
            {
                byte color = x < spec.GridWidth ? design.GetPixel(x, y) : (byte)0;
                if (color == runColor)
                    continue;

                if (runColor != 0)
                {
                    Vector2 min = canvasMin + new Vector2(runStart * cellWidth, y * cellHeight);
                    Vector2 max = canvasMin + new Vector2(x * cellWidth, (y + 1) * cellHeight);
                    drawList.AddRectFilled(min, max, ImGui.GetColorU32(UnpackFrameColor(
                        design.GetPaletteColor(runColor - 1))));
                }

                runStart = x;
                runColor = color;
            }
        }
    }

    private void DrawFrameGrid(ImDrawListPtr drawList, Vector2 canvasMin, Vector2 canvasSize, float scale)
    {
        ProfileFrameSpec spec = _activeFrameDraft!.Design.Spec;
        float cellWidth = canvasSize.X / spec.GridWidth;
        float cellHeight = canvasSize.Y / spec.GridHeight;
        float gridValue = _frameGridIsBlack ? 0f : 1f;
        uint gridColor = ImGui.GetColorU32(new Vector4(gridValue, gridValue, gridValue, 0.18f));
        for (int x = 0; x <= spec.GridWidth; x++)
        {
            float cellX = canvasMin.X + x * cellWidth;
            drawList.AddLine(new Vector2(cellX, canvasMin.Y), new Vector2(cellX, canvasMin.Y + canvasSize.Y), gridColor);
        }
        for (int y = 0; y <= spec.GridHeight; y++)
        {
            float cellY = canvasMin.Y + y * cellHeight;
            drawList.AddLine(new Vector2(canvasMin.X, cellY), new Vector2(canvasMin.X + canvasSize.X, cellY), gridColor);
        }

        Vector2 protectedMin = canvasMin + new Vector2(spec.BorderDepth * cellWidth, spec.BorderDepth * cellHeight);
        Vector2 protectedMax = canvasMin + new Vector2(
            (spec.GridWidth - spec.BorderDepth) * cellWidth,
            (spec.GridHeight - spec.BorderDepth) * cellHeight);
        drawList.AddRect(
            protectedMin,
            protectedMax,
            ImGui.GetColorU32(new Vector4(gridValue, gridValue, gridValue, 0.65f)),
            0f,
            ImDrawFlags.None,
            MathF.Max(1f, scale));
        drawList.AddRect(
            canvasMin,
            canvasMin + canvasSize,
            ImGui.GetColorU32(ImGuiCol.Border),
            4f * scale,
            ImDrawFlags.None,
            MathF.Max(1f, scale));
    }

    private void HandleFrameCanvasInput(Vector2 canvasMin, Vector2 canvasSize)
    {
        if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            (int x, int y) = GetFrameCell(canvasMin, canvasSize, ImGui.GetIO().MousePos);
            BeginFrameEdit();
            _frameLastCell = (x, y);
            ApplyFrameStroke(x, y);
        }

        if (_frameEditStart is not null
            && _frameLastCell is not null
            && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            (int x, int y) = GetFrameCell(canvasMin, canvasSize, ImGui.GetIO().MousePos);
            ApplyFrameStroke(x, y);
        }

        if (_frameLastCell is not null && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            FinishFrameEdit();
    }

    private static void HandleFrameCanvasPan()
    {
        if (!ImGui.IsItemHovered() || !ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 0f))
            return;

        Vector2 delta = ImGui.GetIO().MouseDelta;
        ImGui.SetScrollX(ImGui.GetScrollX() - delta.X);
        ImGui.SetScrollY(ImGui.GetScrollY() - delta.Y);
    }

    private void ApplyFrameStroke(int x, int y)
    {
        if (_frameEditStart is null || _frameLastCell is not { } previous)
            return;

        _activeFrameDraft!.Design.DrawLine(
            previous.X,
            previous.Y,
            x,
            y,
            GetFramePaintValue(),
            _frameMirrorHorizontal,
            _frameMirrorVertical);
        _frameLastCell = (x, y);
    }

    private void DrawFramePalette(float scale)
    {
        ProfileFrameDesign design = _activeFrameDraft!.Design;
        ImGui.TextDisabled("Palette");
        float availableWidth = ImGui.GetContentRegionAvail().X;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float swatchSize = MathF.Min(34f * scale, (availableWidth - spacing * 3f) / 4f);
        for (int index = 0; index < ProfileFrameDesign.PaletteColorCount; index++)
        {
            using var id = ImRaii.PushId(index);
            Vector4 color = UnpackFrameColor(design.GetPaletteColor(index));
            if (ImGui.ColorButton("##ProfileFramePaletteColor", color, ImGuiColorEditFlags.AlphaPreviewHalf, new Vector2(swatchSize)))
                _framePaletteIndex = index;

            if (index == _framePaletteIndex)
            {
                ImGui.GetWindowDrawList().AddRect(
                    ImGui.GetItemRectMin() - new Vector2(2f * scale),
                    ImGui.GetItemRectMax() + new Vector2(2f * scale),
                    ImGui.GetColorU32(UIColors.Get("LightlessPurple")),
                    2f * scale,
                    ImDrawFlags.None,
                    MathF.Max(1f, 2f * scale));
            }

            if ((index + 1) % 4 != 0)
                ImGui.SameLine();
        }

        Vector4 selectedColor = UnpackFrameColor(design.GetPaletteColor(_framePaletteIndex));
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.ColorEdit4("##ProfileFrameSelectedColor", ref selectedColor, ImGuiColorEditFlags.AlphaPreviewHalf))
        {
            BeginFrameEdit();
            design.SetPaletteColor(_framePaletteIndex, PackFrameColor(selectedColor));
        }
        if (_frameEditStart is not null && _frameLastCell is null && ImGui.IsItemDeactivatedAfterEdit())
            FinishFrameEdit();
    }

    private void BeginFrameEdit()
        => _frameEditStart ??= _activeFrameDraft!.Design.Capture();

    private void FinishFrameEdit()
    {
        if (_frameEditStart is not { } start)
            return;

        _frameEditStart = null;
        _frameLastCell = null;
        if (_activeFrameDraft!.Design.Matches(start))
            return;

        _frameUndo.Add(start);
        if (_frameUndo.Count > FrameHistoryLimit)
            _frameUndo.RemoveAt(0);
        _frameRedo.Clear();
        RefreshFramePreview(_activeFrameDraft);
    }

    private void CancelFrameEdit()
    {
        if (_frameEditStart is { } start)
            _activeFrameDraft!.Design.Restore(start);
        _frameEditStart = null;
        _frameLastCell = null;
    }

    private void UndoFrameEdit()
    {
        if (_frameUndo.Count == 0)
            return;

        ProfileFrameDesign design = _activeFrameDraft!.Design;
        _frameRedo.Add(design.Capture());
        ProfileFrameSnapshot snapshot = _frameUndo[^1];
        _frameUndo.RemoveAt(_frameUndo.Count - 1);
        design.Restore(snapshot);
        RefreshFramePreview(_activeFrameDraft);
    }

    private void RedoFrameEdit()
    {
        if (_frameRedo.Count == 0)
            return;

        ProfileFrameDesign design = _activeFrameDraft!.Design;
        _frameUndo.Add(design.Capture());
        ProfileFrameSnapshot snapshot = _frameRedo[^1];
        _frameRedo.RemoveAt(_frameRedo.Count - 1);
        design.Restore(snapshot);
        RefreshFramePreview(_activeFrameDraft);
    }

    private void ClearFrameDesign()
    {
        if (_activeFrameDraft?.Design.IsEmpty != false)
            return;

        BeginFrameEdit();
        _activeFrameDraft.Design.Clear();
        FinishFrameEdit();
    }

    private void EnsureFrameLoaded(ProfileFrameDraft draft)
    {
        if (draft.IsLoaded || draft.LoadCancellation is not null || !IsCurrentUserEditor(_profileOpenVersion))
            return;

        if (_profileMediaClient.UnavailableReason is not null)
        {
            draft.Load(frame: null);
            return;
        }
        if (!string.IsNullOrEmpty(draft.Error))
            return;

        CancellationTokenSource loadCts = new();
        draft.LoadCancellation = loadCts;
        _ = LoadFrameAsync(draft, _profileOpenVersion, loadCts);
    }

    private async Task LoadFrameAsync(ProfileFrameDraft draft, int openVersion, CancellationTokenSource loadCts)
    {
        try
        {
            ProfileFrameDto? frame = await _profileMediaClient
                .GetFrameAsync(draft.Kind, loadCts.Token)
                .ConfigureAwait(false);
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (ReferenceEquals(draft.LoadCancellation, loadCts) && IsCurrentUserEditor(openVersion))
                    draft.Load(frame);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load the {FrameKind} profile frame", draft.Kind);
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (ReferenceEquals(draft.LoadCancellation, loadCts) && IsCurrentUserEditor(openVersion))
                    draft.Error = "Could not load your profile frame. Please try again.";
            }).ConfigureAwait(false);
        }
        finally
        {
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (ReferenceEquals(draft.LoadCancellation, loadCts))
                    draft.LoadCancellation = null;
            }).ConfigureAwait(false);
            loadCts.Dispose();
        }
    }

    private void OpenFrameEditor(ProfileFrameDraft draft)
    {
        if (!draft.IsLoaded || draft.IsSaving)
            return;

        _activeFrameDraft = draft;
        CancelFrameEdit();
        _frameSessionStart = draft.Design.Capture();
        _frameUndo.Clear();
        _frameRedo.Clear();
        _frameZoom = FrameMinimumZoom;
        _resetFrameCanvasScroll = true;
        draft.Error = string.Empty;
        _frameEditorModal.Open();
    }

    private void CancelFrameEditor()
    {
        if (_activeFrameDraft is not { } draft || _frameSessionStart is null)
            return;

        CancelFrameEdit();
        draft.Design.Restore(_frameSessionStart);
        _frameSessionStart = null;
        _frameUndo.Clear();
        _frameRedo.Clear();
        RefreshFramePreview(draft);
        _activeFrameDraft = null;
    }

    private void CloseFrameEditor()
    {
        _frameSessionStart = null;
        _frameUndo.Clear();
        _frameRedo.Clear();
        _activeFrameDraft = null;
        _frameEditorModal.Close();
    }

    private async Task<bool> SubmitProfileFrameAsync(ProfileFrameKind kind, ProfileFrameDto? frame)
    {
        await _profileUpdateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _profileMediaClient.SaveFrameAsync(kind, frame, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (ProfileMediaRequestException ex)
        {
            _logger.LogWarning(ex, "Server rejected the {FrameKind} profile frame update", kind);
            await ShowProfileUpdateErrorAsync(ex.Message).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update the {FrameKind} profile frame", kind);
            await ShowProfileUpdateErrorAsync("Could not update your profile frame. Please try again.").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _profileUpdateLock.Release();
        }
    }

    private void CommitProfileFrameDraft(ProfileFrameDraft draft, ProfileFrameDto? saved)
    {
        draft.Commit(saved);
        if (draft.HasChanges)
            RefreshFramePreview(draft);
        else
            RemoveFramePreview(draft);
    }

    private void RefreshFramePreview(ProfileFrameDraft draft)
    {
        if (!draft.HasChanges || draft.Design.IsEmpty)
        {
            RemoveFramePreview(draft);
            return;
        }

        byte[] bytes = ProfileFrameRenderer.RenderPng(draft.Design);
        if (!draft.PreviewAsset.IsEmpty)
            _imageAssets.Remove(draft.PreviewAsset);
        draft.PreviewAsset = _imageAssets.GetTransient(
            $"profile-editor-local-frame:{draft.Kind}",
            bytes,
            ImageAssetLimits.ForProfileFrame(draft.Kind));
        UpdateUserProfilePreview();
    }

    private void ResetProfileFrameDraft(ProfileFrameDraft draft)
    {
        if (ReferenceEquals(_activeFrameDraft, draft))
            CancelFrameEdit();
        draft.Revert();
        RemoveFramePreview(draft);
    }

    private void RemoveFramePreview(ProfileFrameDraft draft)
    {
        if (!draft.PreviewAsset.IsEmpty)
            _imageAssets.Remove(draft.PreviewAsset);
        draft.PreviewAsset = ImageAsset.Empty;
        UpdateUserProfilePreview();
    }

    private void ReleaseProfileFramePreviews()
    {
        CancelFrameEdit();
        _frameEditorModal.Close();
        _frameUndo.Clear();
        _frameRedo.Clear();
        _frameSessionStart = null;
        _activeFrameDraft = null;
        foreach (ProfileFrameDraft draft in FrameDrafts)
        {
            if (!draft.PreviewAsset.IsEmpty)
                _imageAssets.Remove(draft.PreviewAsset);
            draft.Clear();
        }
        UpdateUserProfilePreview();
    }

    private ProfileFrameDraft GetFrameDraft(ProfileFrameKind kind)
        => kind switch
        {
            ProfileFrameKind.Portrait => _portraitFrameDraft,
            ProfileFrameKind.QuickProfile => _quickProfileFrameDraft,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown profile frame kind")
        };

    private byte GetFramePaintValue()
        => _frameTool == FrameTool.Eraser ? (byte)0 : (byte)(_framePaletteIndex + 1);

    private void SetFrameZoom(float zoom)
    {
        _frameZoom = Math.Clamp(zoom, FrameMinimumZoom, FrameMaximumZoom);
        if (_frameZoom <= FrameMinimumZoom)
            _resetFrameCanvasScroll = true;
    }

    private (int X, int Y) GetFrameCell(Vector2 canvasMin, Vector2 canvasSize, Vector2 mousePosition)
    {
        ProfileFrameSpec spec = _activeFrameDraft!.Design.Spec;
        int x = Math.Clamp(
            (int)((mousePosition.X - canvasMin.X) / canvasSize.X * spec.GridWidth),
            0,
            spec.GridWidth - 1);
        int y = Math.Clamp(
            (int)((mousePosition.Y - canvasMin.Y) / canvasSize.Y * spec.GridHeight),
            0,
            spec.GridHeight - 1);
        return (x, y);
    }

    private static Vector4 UnpackFrameColor(uint color)
        => new(
            (byte)color / 255f,
            (byte)(color >> 8) / 255f,
            (byte)(color >> 16) / 255f,
            (byte)(color >> 24) / 255f);

    private static uint PackFrameColor(Vector4 color)
        => ProfileFrameDesign.PackColor(
            ToColorByte(color.X),
            ToColorByte(color.Y),
            ToColorByte(color.Z),
            ToColorByte(color.W));

    private static byte ToColorByte(float value)
        => (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * byte.MaxValue);

    private enum FrameTool
    {
        Pencil,
        Eraser
    }
}
