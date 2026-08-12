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
    private const string PortraitFramePreviewScope = "profile-editor-local-portrait-frame";
    private const int PortraitFrameHistoryLimit = 32;
    private const float PortraitFrameToolPanelWidth = 180f;
    private const float PortraitFrameMaxCanvasHeight = 960f;
    private const float PortraitFrameDoneButtonHeight = 32f;

    private readonly CenteredModal _portraitFrameEditorModal = new();
    private readonly PortraitFrameDesign _portraitFrameDesign = new();
    private readonly List<PortraitFrameSnapshot> _portraitFrameUndo = [];
    private readonly List<PortraitFrameSnapshot> _portraitFrameRedo = [];
    private PortraitFrameSnapshot? _portraitFrameEditStart;
    private PortraitFrameSnapshot? _portraitFrameSessionStart;
    private PortraitFrameSnapshot? _savedPortraitFrame;
    private CancellationTokenSource? _portraitFrameLoadCts;
    private PortraitFrameTool _portraitFrameTool = PortraitFrameTool.Pencil;
    private (int X, int Y)? _portraitFrameLastCell;
    private int _portraitFramePaletteIndex = 2;
    private bool _portraitFrameMirrorHorizontal = true;
    private bool _portraitFrameMirrorVertical = true;
    private bool _portraitFrameGridIsBlack;
    private bool _portraitFrameLoaded;
    private bool _portraitFrameCanApply;
    private bool _portraitFrameSaving;
    private string _portraitFrameError = string.Empty;
    private ImageAsset _localPortraitFrameAsset;

    private void DrawPortraitFrameControls(LightlessUserProfileData profile)
    {
        bool hasPortrait = HasProfilePortrait(profile);
#if DEBUG
        bool mediaAvailable = DrawProfileMediaAvailability(showReason: false);
#else
        bool mediaAvailable = DrawProfileMediaAvailability();
#endif
        if (!mediaAvailable)
        {
#if DEBUG
            DrawPortraitFrameDebugControls(hasPortrait, allowWithoutServer: true);
#endif
            return;
        }

        EnsurePortraitFrameLoaded();
        _uiSharedService.DrawNoteLine(
            "# ",
            UIColors.Get("LightlessBlue"),
            "Create a small pixel frame that is clipped inside the outer edge of your portrait.");

        if (_portraitFrameLoadCts is not null)
            ImGui.TextDisabled("Loading portrait frame...");
        if (!string.IsNullOrEmpty(_portraitFrameError))
        {
            UiSharedService.ColorTextWrapped(_portraitFrameError, UIColors.Get("DimRed"));
            if (!_portraitFrameLoaded
                && _portraitFrameLoadCts is null
                && _uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Retry"))
            {
                _portraitFrameError = string.Empty;
                EnsurePortraitFrameLoaded();
            }
        }
#if DEBUG
        DrawPortraitFrameDebugControls(hasPortrait, allowWithoutServer: false);
#endif

        using (ImRaii.Disabled(!hasPortrait || !_portraitFrameLoaded || _portraitFrameSaving))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.PaintBrush, "Edit Portrait Frame"))
                OpenPortraitFrameEditor();
        }
        if (!hasPortrait)
            UiSharedService.AttachToolTip("Upload or locally preview a portrait before creating its frame.");

        ImGui.SameLine();
        bool hasChanges = _portraitFrameLoaded && HasPortraitFrameChanges();
        using (ImRaii.Disabled(!hasChanges || !_portraitFrameCanApply || _portraitFrameSaving))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Apply Frame"))
                SavePortraitFrame();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(!hasChanges || _portraitFrameSaving))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset"))
                ResetPortraitFrameDraft();
        }
    }

    private void DrawPortraitFrameEditor(float scale)
    {
        Vector2 workSize = ImGui.GetMainViewport().WorkSize;
        ImGuiStylePtr style = ImGui.GetStyle();
        float panelWidth = PortraitFrameToolPanelWidth * scale;
        float chromeWidth = style.WindowPadding.X * 2f + style.ItemSpacing.X + panelWidth;
        float chromeHeight = style.WindowPadding.Y * 2f + ImGui.GetFrameHeight();
        float availableCanvasHeight = MathF.Min(
            workSize.Y - chromeHeight,
            (workSize.X - chromeWidth) * PortraitFrameDesign.GridHeight / PortraitFrameDesign.GridWidth);
        float canvasHeight = MathF.Max(
            1f,
            MathF.Min(PortraitFrameMaxCanvasHeight * scale, availableCanvasHeight));
        Vector2 canvasSize = new(
            canvasHeight * PortraitFrameDesign.GridWidth / PortraitFrameDesign.GridHeight,
            canvasHeight);
        Vector2 windowSize = new(canvasSize.X + chromeWidth, canvasSize.Y + chromeHeight);
        if (!_portraitFrameEditorModal.Draw(
            "Portrait Frame Studio###LightlessSyncPortraitFrameEditor",
            windowSize,
            windowSize,
            () => DrawPortraitFrameEditorContent(canvasSize, scale),
            ImGuiWindowFlags.Popup | ImGuiWindowFlags.Modal | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
        {
            if (!_portraitFrameSaving && _portraitFrameSessionStart is not null)
                CancelPortraitFrameEditor();
        }
    }

    private void DrawPortraitFrameEditorContent(Vector2 canvasSize, float scale)
    {
        using (ImRaii.Disabled(_portraitFrameSaving))
        {
            DrawPortraitFrameCanvas(canvasSize, scale);
            ImGui.SameLine();
            using var tools = ImRaii.Child(
                "##PortraitFrameTools",
                new Vector2(PortraitFrameToolPanelWidth * scale, canvasSize.Y),
                true);
            if (tools)
                DrawPortraitFrameToolPanel(scale);
        }
    }

    private void DrawPortraitFrameToolPanel(float scale)
    {
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Tools");
        DrawPortraitFrameToolGrid();
        ImGui.Separator();

        DrawPortraitFramePalette(scale);
        DrawPortraitFrameDoneButton(scale);
    }

    private void DrawPortraitFrameToolGrid()
    {
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float buttonSize = MathF.Max(1f, (ImGui.GetContentRegionAvail().X - spacing * 3f) / 4f);
        if (DrawPortraitFrameIconButton(
                FontAwesomeIcon.PencilAlt,
                "Pencil",
                _portraitFrameTool == PortraitFrameTool.Pencil,
                buttonSize))
        {
            _portraitFrameTool = PortraitFrameTool.Pencil;
        }
        ImGui.SameLine();
        if (DrawPortraitFrameIconButton(
                FontAwesomeIcon.Eraser,
                "Eraser",
                _portraitFrameTool == PortraitFrameTool.Eraser,
                buttonSize))
        {
            _portraitFrameTool = PortraitFrameTool.Eraser;
        }
        ImGui.SameLine();
        if (DrawPortraitFrameIconButton(
                FontAwesomeIcon.ArrowsAltH,
                "Mirror horizontally",
                _portraitFrameMirrorHorizontal,
                buttonSize))
        {
            _portraitFrameMirrorHorizontal = !_portraitFrameMirrorHorizontal;
        }
        ImGui.SameLine();
        if (DrawPortraitFrameIconButton(
                FontAwesomeIcon.ArrowsAltV,
                "Mirror vertically",
                _portraitFrameMirrorVertical,
                buttonSize))
        {
            _portraitFrameMirrorVertical = !_portraitFrameMirrorVertical;
        }

        using (ImRaii.Disabled(_portraitFrameUndo.Count == 0))
        {
            if (DrawPortraitFrameIconButton(FontAwesomeIcon.Undo, "Undo", false, buttonSize))
                UndoPortraitFrameEdit();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_portraitFrameRedo.Count == 0))
        {
            if (DrawPortraitFrameIconButton(FontAwesomeIcon.Redo, "Redo", false, buttonSize))
                RedoPortraitFrameEdit();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_portraitFrameDesign.IsEmpty))
        {
            if (DrawPortraitFrameIconButton(FontAwesomeIcon.Trash, "Clear frame", false, buttonSize))
                ClearPortraitFrameDesign();
        }
        ImGui.SameLine();
        if (DrawPortraitFrameGridColorButton(buttonSize))
            _portraitFrameGridIsBlack = !_portraitFrameGridIsBlack;
    }

    private bool DrawPortraitFrameIconButton(
        FontAwesomeIcon icon,
        string tooltip,
        bool selected,
        float buttonSize)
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

    private bool DrawPortraitFrameGridColorButton(float buttonSize)
    {
        Vector4 color = _portraitFrameGridIsBlack ? new Vector4(0f, 0f, 0f, 1f) : Vector4.One;
        bool clicked = ImGui.ColorButton(
            "##PortraitFrameGridColor",
            color,
            ImGuiColorEditFlags.NoTooltip,
            new Vector2(buttonSize));
        UiSharedService.AttachToolTip(_portraitFrameGridIsBlack
            ? "Grid: black. Click for white."
            : "Grid: white. Click for black.");
        return clicked;
    }

    private void DrawPortraitFrameDoneButton(float scale)
    {
        float buttonHeight = PortraitFrameDoneButtonHeight * scale;
        float actionY = ImGui.GetWindowHeight() - ImGui.GetStyle().WindowPadding.Y - buttonHeight;
        if (ImGui.GetCursorPosY() < actionY)
            ImGui.SetCursorPosY(actionY);

        if (ImGui.Button("Done", new Vector2(-1f, buttonHeight)))
        {
            FinishPortraitFrameEdit();
            if (HasPortraitFrameChanges())
                RefreshLocalPortraitFramePreview();
            else
                RemoveLocalPortraitFramePreview();
            ClosePortraitFrameEditor();
        }
    }

    private void DrawPortraitFrameCanvas(Vector2 canvasSize, float scale)
    {
        ImGui.InvisibleButton("##PortraitFrameCanvas", canvasSize, ImGuiButtonFlags.MouseButtonLeft);
        Vector2 canvasMin = ImGui.GetItemRectMin();
        Vector2 canvasMax = ImGui.GetItemRectMax();
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        IDalamudTextureWrap? portrait = _portraitTexture;
        if (portrait is not null)
        {
            (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(
                portrait.Width,
                portrait.Height,
                canvasSize.X,
                canvasSize.Y);
            drawList.AddImageRounded(portrait.Handle, canvasMin, canvasMax, uvMin, uvMax, uint.MaxValue, 4f * scale);
        }
        else
        {
            drawList.AddRectFilled(canvasMin, canvasMax, ImGui.GetColorU32(ImGuiCol.FrameBg), 4f * scale);
        }

        DrawPortraitFramePixels(drawList, canvasMin, canvasSize);
        DrawPortraitFrameGrid(drawList, canvasMin, canvasSize, scale);
        HandlePortraitFrameCanvasInput(canvasMin, canvasSize);
    }

    private void DrawPortraitFramePixels(ImDrawListPtr drawList, Vector2 canvasMin, Vector2 canvasSize)
    {
        float cellWidth = canvasSize.X / PortraitFrameDesign.GridWidth;
        float cellHeight = canvasSize.Y / PortraitFrameDesign.GridHeight;
        for (int y = 0; y < PortraitFrameDesign.GridHeight; y++)
        {
            int runStart = -1;
            byte runColor = 0;
            for (int x = 0; x <= PortraitFrameDesign.GridWidth; x++)
            {
                byte color = x < PortraitFrameDesign.GridWidth ? _portraitFrameDesign.GetPixel(x, y) : (byte)0;
                if (color == runColor)
                    continue;

                if (runColor != 0)
                {
                    Vector2 min = canvasMin + new Vector2(runStart * cellWidth, y * cellHeight);
                    Vector2 max = canvasMin + new Vector2(x * cellWidth, (y + 1) * cellHeight);
                    drawList.AddRectFilled(min, max, ImGui.GetColorU32(UnpackPortraitFrameColor(
                        _portraitFrameDesign.GetPaletteColor(runColor - 1))));
                }

                runStart = x;
                runColor = color;
            }
        }
    }

    private void DrawPortraitFrameGrid(ImDrawListPtr drawList, Vector2 canvasMin, Vector2 canvasSize, float scale)
    {
        float cellWidth = canvasSize.X / PortraitFrameDesign.GridWidth;
        float cellHeight = canvasSize.Y / PortraitFrameDesign.GridHeight;
        float gridValue = _portraitFrameGridIsBlack ? 0f : 1f;
        uint gridColor = ImGui.GetColorU32(new Vector4(gridValue, gridValue, gridValue, 0.18f));
        for (int x = 0; x <= PortraitFrameDesign.GridWidth; x++)
        {
            float cellX = canvasMin.X + x * cellWidth;
            drawList.AddLine(new Vector2(cellX, canvasMin.Y), new Vector2(cellX, canvasMin.Y + canvasSize.Y), gridColor);
        }
        for (int y = 0; y <= PortraitFrameDesign.GridHeight; y++)
        {
            float cellY = canvasMin.Y + y * cellHeight;
            drawList.AddLine(new Vector2(canvasMin.X, cellY), new Vector2(canvasMin.X + canvasSize.X, cellY), gridColor);
        }

        Vector2 protectedMin = canvasMin + new Vector2(
            PortraitFrameDesign.BorderDepth * cellWidth,
            PortraitFrameDesign.BorderDepth * cellHeight);
        Vector2 protectedMax = canvasMin + new Vector2(
            (PortraitFrameDesign.GridWidth - PortraitFrameDesign.BorderDepth) * cellWidth,
            (PortraitFrameDesign.GridHeight - PortraitFrameDesign.BorderDepth) * cellHeight);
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

    private void HandlePortraitFrameCanvasInput(Vector2 canvasMin, Vector2 canvasSize)
    {
        bool hovered = ImGui.IsItemHovered();
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            (int x, int y) = GetPortraitFrameCell(canvasMin, canvasSize, ImGui.GetIO().MousePos);
            BeginPortraitFrameEdit();
            _portraitFrameLastCell = (x, y);
            ApplyPortraitFrameStroke(x, y);
        }

        if (_portraitFrameEditStart is not null
            && _portraitFrameLastCell is not null
            && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            (int x, int y) = GetPortraitFrameCell(canvasMin, canvasSize, ImGui.GetIO().MousePos);
            ApplyPortraitFrameStroke(x, y);
        }

        if (_portraitFrameLastCell is not null && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            FinishPortraitFrameEdit();
    }

    private void ApplyPortraitFrameStroke(int x, int y)
    {
        if (_portraitFrameEditStart is null || _portraitFrameLastCell is not { } previous)
            return;

        _portraitFrameDesign.DrawLine(
            previous.X,
            previous.Y,
            x,
            y,
            GetPortraitFramePaintValue(),
            _portraitFrameMirrorHorizontal,
            _portraitFrameMirrorVertical);
        _portraitFrameLastCell = (x, y);
    }

    private void DrawPortraitFramePalette(float scale)
    {
        ImGui.TextDisabled("Palette");
        float availableWidth = ImGui.GetContentRegionAvail().X;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float swatchSize = MathF.Min(34f * scale, (availableWidth - spacing * 3f) / 4f);
        for (int index = 0; index < PortraitFrameDesign.PaletteColorCount; index++)
        {
            using var id = ImRaii.PushId(index);
            Vector4 color = UnpackPortraitFrameColor(_portraitFrameDesign.GetPaletteColor(index));
            if (ImGui.ColorButton(
                    "##PortraitFramePaletteColor",
                    color,
                    ImGuiColorEditFlags.AlphaPreviewHalf,
                    new Vector2(swatchSize)))
            {
                _portraitFramePaletteIndex = index;
            }

            if (index == _portraitFramePaletteIndex)
            {
                ImDrawListPtr drawList = ImGui.GetWindowDrawList();
                drawList.AddRect(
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

        ImGui.TextDisabled("Selected color");
        Vector4 selectedColor = UnpackPortraitFrameColor(
            _portraitFrameDesign.GetPaletteColor(_portraitFramePaletteIndex));
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.ColorEdit4(
                "##PortraitFrameSelectedColor",
                ref selectedColor,
                ImGuiColorEditFlags.AlphaPreviewHalf))
        {
            BeginPortraitFrameEdit();
            _portraitFrameDesign.SetPaletteColor(
                _portraitFramePaletteIndex,
                PackPortraitFrameColor(selectedColor));
        }
        if (_portraitFrameEditStart is not null
            && _portraitFrameLastCell is null
            && ImGui.IsItemDeactivatedAfterEdit())
        {
            FinishPortraitFrameEdit();
        }
    }

    private void BeginPortraitFrameEdit()
    {
        _portraitFrameEditStart ??= _portraitFrameDesign.Capture();
    }

    private void FinishPortraitFrameEdit()
    {
        if (_portraitFrameEditStart is not { } start)
            return;

        _portraitFrameEditStart = null;
        _portraitFrameLastCell = null;
        if (_portraitFrameDesign.Matches(start))
            return;

        _portraitFrameUndo.Add(start);
        if (_portraitFrameUndo.Count > PortraitFrameHistoryLimit)
            _portraitFrameUndo.RemoveAt(0);
        _portraitFrameRedo.Clear();
        RefreshLocalPortraitFramePreview();
    }

    private void CancelPortraitFrameEdit()
    {
        if (_portraitFrameEditStart is { } start)
            _portraitFrameDesign.Restore(start);
        _portraitFrameEditStart = null;
        _portraitFrameLastCell = null;
    }

    private void UndoPortraitFrameEdit()
    {
        if (_portraitFrameUndo.Count == 0)
            return;

        _portraitFrameRedo.Add(_portraitFrameDesign.Capture());
        PortraitFrameSnapshot snapshot = _portraitFrameUndo[^1];
        _portraitFrameUndo.RemoveAt(_portraitFrameUndo.Count - 1);
        _portraitFrameDesign.Restore(snapshot);
        RefreshLocalPortraitFramePreview();
    }

    private void RedoPortraitFrameEdit()
    {
        if (_portraitFrameRedo.Count == 0)
            return;

        _portraitFrameUndo.Add(_portraitFrameDesign.Capture());
        PortraitFrameSnapshot snapshot = _portraitFrameRedo[^1];
        _portraitFrameRedo.RemoveAt(_portraitFrameRedo.Count - 1);
        _portraitFrameDesign.Restore(snapshot);
        RefreshLocalPortraitFramePreview();
    }

    private void ClearPortraitFrameDesign()
    {
        if (_portraitFrameDesign.IsEmpty)
            return;

        BeginPortraitFrameEdit();
        _portraitFrameDesign.Clear();
        FinishPortraitFrameEdit();
    }

    private void EnsurePortraitFrameLoaded()
    {
        if (_portraitFrameLoaded
            || _portraitFrameLoadCts is not null
            || !string.IsNullOrEmpty(_portraitFrameError)
            || !IsCurrentUserEditor(_profileOpenVersion))
        {
            return;
        }

        CancellationTokenSource loadCts = new();
        _portraitFrameLoadCts = loadCts;
        _ = LoadPortraitFrameAsync(_profileOpenVersion, loadCts);
    }

    private async Task LoadPortraitFrameAsync(int openVersion, CancellationTokenSource loadCts)
    {
        try
        {
            ProfilePortraitFrameDto? frame = await _profileMediaClient
                .GetPortraitFrameAsync(loadCts.Token)
                .ConfigureAwait(false);
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (!ReferenceEquals(_portraitFrameLoadCts, loadCts)
                    || !IsCurrentUserEditor(openVersion))
                {
                    return;
                }

                _portraitFrameDesign.Reset();
                if (frame is not null)
                    _portraitFrameDesign.Restore(frame);
                _savedPortraitFrame = frame is null ? null : _portraitFrameDesign.Capture();
                _portraitFrameLoaded = true;
                _portraitFrameCanApply = true;
                _portraitFrameError = string.Empty;
                _portraitFrameUndo.Clear();
                _portraitFrameRedo.Clear();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load the portrait frame editor data");
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (ReferenceEquals(_portraitFrameLoadCts, loadCts)
                    && IsCurrentUserEditor(openVersion))
                {
                    _portraitFrameError = "Could not load your portrait frame. Please try again.";
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (ReferenceEquals(_portraitFrameLoadCts, loadCts))
                    _portraitFrameLoadCts = null;
            }).ConfigureAwait(false);
            loadCts.Dispose();
        }
    }

    private void OpenPortraitFrameEditor()
    {
        if (!_portraitFrameLoaded || _portraitFrameSaving)
            return;

        CancelPortraitFrameEdit();
        _portraitFrameSessionStart = _portraitFrameDesign.Capture();
        _portraitFrameUndo.Clear();
        _portraitFrameRedo.Clear();
        _portraitFrameError = string.Empty;
        _portraitFrameEditorModal.Open();
    }

    private void CancelPortraitFrameEditor()
    {
        if (_portraitFrameSessionStart is null)
            return;

        CancelPortraitFrameEdit();
        _portraitFrameDesign.Restore(_portraitFrameSessionStart);
        _portraitFrameSessionStart = null;
        _portraitFrameUndo.Clear();
        _portraitFrameRedo.Clear();

        if (HasPortraitFrameChanges())
            RefreshLocalPortraitFramePreview();
        else
            RemoveLocalPortraitFramePreview();
    }

    private void ClosePortraitFrameEditor()
    {
        _portraitFrameSessionStart = null;
        _portraitFrameUndo.Clear();
        _portraitFrameRedo.Clear();
        _portraitFrameEditorModal.Close();
    }

    private bool HasPortraitFrameChanges()
    {
        if (_portraitFrameDesign.IsEmpty)
            return _savedPortraitFrame is not null;

        return _savedPortraitFrame is null || !_portraitFrameDesign.Matches(_savedPortraitFrame);
    }

    private void SavePortraitFrame()
    {
        if (_portraitFrameSaving
            || !_portraitFrameLoaded
            || !_portraitFrameCanApply
            || !HasPortraitFrameChanges()
            || !IsCurrentUserEditor(_profileOpenVersion))
        {
            return;
        }

        ProfilePortraitFrameDto? frame = _portraitFrameDesign.IsEmpty ? null : _portraitFrameDesign.ToDto();
        PortraitFrameSnapshot? accepted = _portraitFrameDesign.IsEmpty ? null : _portraitFrameDesign.Capture();
        _portraitFrameSaving = true;
        _portraitFrameError = string.Empty;
        _ = SubmitPortraitFrameAsync(
            frame,
            accepted,
            _profileOpenVersion);
    }

    private async Task SubmitPortraitFrameAsync(
        ProfilePortraitFrameDto? frame,
        PortraitFrameSnapshot? accepted,
        int openVersion)
    {
        bool success = false;
        await _profileUpdateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _profileMediaClient
                .SavePortraitFrameAsync(frame, CancellationToken.None)
                .ConfigureAwait(false);
            success = true;
        }
        catch (ProfileMediaRequestException ex)
        {
            _logger.LogWarning(ex, "Server rejected the portrait frame update");
            await ShowProfileUpdateErrorAsync(ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update the portrait frame");
            await ShowProfileUpdateErrorAsync(
                "Could not update your portrait frame. Please try again.").ConfigureAwait(false);
        }
        finally
        {
            _profileUpdateLock.Release();
        }

        await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!IsCurrentUserEditor(openVersion))
                return;

            _portraitFrameSaving = false;
            if (!success)
            {
                _portraitFrameError = "Could not save your portrait frame. Please try again.";
                return;
            }

            _portraitFrameDesign.Reset();
            if (accepted is not null)
                _portraitFrameDesign.Restore(accepted);
            _savedPortraitFrame = accepted;
            _portraitFrameUndo.Clear();
            _portraitFrameRedo.Clear();
            _portraitFrameError = string.Empty;
            UpdateProfilePresentationPreview();
        }).ConfigureAwait(false);
    }

    private void RefreshLocalPortraitFramePreview()
    {
        if (!HasPortraitFrameChanges())
        {
            RemoveLocalPortraitFramePreview();
            return;
        }

        byte[] bytes = PortraitFrameRenderer.RenderPng(_portraitFrameDesign);
        _localPortraitFrameAsset = _imageAssets.GetTransient(
            PortraitFramePreviewScope,
            bytes,
            ImageAssetLimits.Portrait);
        UpdateProfilePresentationPreview();
    }

    private void ResetPortraitFrameDraft()
    {
        CancelPortraitFrameEdit();
        _portraitFrameDesign.Reset();
        if (_savedPortraitFrame is not null)
            _portraitFrameDesign.Restore(_savedPortraitFrame);
        _portraitFrameUndo.Clear();
        _portraitFrameRedo.Clear();
        RemoveLocalPortraitFramePreview();
    }

    private void RemoveLocalPortraitFramePreview()
    {
        if (!_localPortraitFrameAsset.IsEmpty)
            _imageAssets.Remove(_localPortraitFrameAsset);
        _localPortraitFrameAsset = ImageAsset.Empty;
        UpdateProfilePresentationPreview();
    }

    private void ReleaseLocalPortraitFramePreview()
    {
        _portraitFrameLoadCts?.Cancel();
        _portraitFrameLoadCts = null;
        CancelPortraitFrameEdit();
        _portraitFrameEditorModal.Close();
        _portraitFrameUndo.Clear();
        _portraitFrameRedo.Clear();
        _portraitFrameSessionStart = null;
        _savedPortraitFrame = null;
        _portraitFrameDesign.Reset();
        _portraitFrameLoaded = false;
        _portraitFrameCanApply = false;
        _portraitFrameSaving = false;
        _portraitFrameError = string.Empty;
        RemoveLocalPortraitFramePreview();
    }

    private byte GetPortraitFramePaintValue()
        => _portraitFrameTool == PortraitFrameTool.Eraser
            ? (byte)0
            : (byte)(_portraitFramePaletteIndex + 1);

    private static (int X, int Y) GetPortraitFrameCell(
        Vector2 canvasMin,
        Vector2 canvasSize,
        Vector2 mousePosition)
    {
        int x = Math.Clamp(
            (int)((mousePosition.X - canvasMin.X) / canvasSize.X * PortraitFrameDesign.GridWidth),
            0,
            PortraitFrameDesign.GridWidth - 1);
        int y = Math.Clamp(
            (int)((mousePosition.Y - canvasMin.Y) / canvasSize.Y * PortraitFrameDesign.GridHeight),
            0,
            PortraitFrameDesign.GridHeight - 1);
        return (x, y);
    }

    private static Vector4 UnpackPortraitFrameColor(uint color)
        => new(
            (byte)color / 255f,
            (byte)(color >> 8) / 255f,
            (byte)(color >> 16) / 255f,
            (byte)(color >> 24) / 255f);

    private static uint PackPortraitFrameColor(Vector4 color)
        => PortraitFrameDesign.PackColor(
            ToColorByte(color.X),
            ToColorByte(color.Y),
            ToColorByte(color.Z),
            ToColorByte(color.W));

    private static byte ToColorByte(float value)
        => (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * byte.MaxValue);

    private enum PortraitFrameTool
    {
        Pencil,
        Eraser
    }
}
