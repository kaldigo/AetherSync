using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.UtilsEnum.Enum;
using System.Numerics;
using System.Runtime.InteropServices;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class GeneralSettingsTab
{
    private readonly SettingsContext _ctx;
    private static readonly LightlessConfig _defaultConfig = new();

    // Navigation state
    private readonly string[] _generalTreeNavOrder =
    [
        "Import & Export",
        "Popup & Auto Fill",
        "Behavior",
        "Lightfinder",
        "Pair List",
        "Blacklist",
        "Profiles",
        "Colors",
        "Server Info Bar",
        "Nameplate",
        "Animation & Bones",
        "Shaders"
    ];
    private static readonly HashSet<string> _generalNavSeparatorAfter = new(StringComparer.Ordinal)
    {
        "Popup & Auto Fill",
        "Profiles",
    };
    private string? _generalScrollTarget = null;
    private string? _generalOpenTreeTarget = null;
    private readonly Dictionary<string, double> _generalTreeHighlights = new(StringComparer.Ordinal);
    private const float _generalTreeHighlightDuration = 1.5f;
    private readonly SeluneBrush _generalSeluneBrush = new();

    // Lightfinder state
    private string _lightfinderIconInput = string.Empty;
    private bool _showLightfinderRendererWarning = false;
    private LightfinderLabelRenderer _pendingLightfinderRenderer = LightfinderLabelRenderer.Pictomancy;
    private bool _lightfinderIconInputInitialized = false;
    private int _lightfinderIconPresetIndex = -1;
    private static readonly (string Label, SeIconChar Icon)[] LightfinderIconPresets =
    [
        ("Link Marker", SeIconChar.LinkMarker), ("Hyadelyn", SeIconChar.Hyadelyn), ("Gil", SeIconChar.Gil),
        ("Quest Sync", SeIconChar.QuestSync), ("Glamoured", SeIconChar.Glamoured),
        ("Glamoured (Dyed)", SeIconChar.GlamouredDyed), ("Auto-Translate Open", SeIconChar.AutoTranslateOpen),
        ("Auto-Translate Close", SeIconChar.AutoTranslateClose), ("Boxed Star", SeIconChar.BoxedStar),
        ("Boxed Plus", SeIconChar.BoxedPlus)
    ];

    // Blacklist state
    private bool _blacklistAddInFlight;
    private string _blacklistUidInput = string.Empty;

    // Notes state
    private bool? _notesSuccessfullyApplied = null;
    private bool _overwriteExistingLabels = false;

    public GeneralSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    public void FocusSection(string label)
    {
        _generalOpenTreeTarget = label;
        _generalScrollTarget = label;
        _generalTreeHighlights[label] = ImGui.GetTime();
    }

    public void Draw(ref string lastTab)
    {
        if (!string.Equals(lastTab, "General", StringComparison.OrdinalIgnoreCase))
        {
            _notesSuccessfullyApplied = null;
        }

        lastTab = "General";

        using var generalSelune = Selune.Begin(_generalSeluneBrush, ImGui.GetWindowDrawList(), ImGui.GetWindowPos(), ImGui.GetWindowSize());

        var navAvailableWidth = ImGui.GetContentRegionAvail().X;
        var minNavWidth = 80f * ImGuiHelpers.GlobalScale;
        var maxNavWidth = 150f * ImGuiHelpers.GlobalScale;
        var navWidth = Math.Max(minNavWidth, Math.Min(maxNavWidth, navAvailableWidth * 0.24f));
        var navHeight = MathF.Max(ImGui.GetContentRegionAvail().Y, 400f * ImGuiHelpers.GlobalScale);
        var style = ImGui.GetStyle();

        ImGui.BeginGroup();
        ImGui.BeginChild("GeneralNavigation", new Vector2(navWidth, navHeight), true);
        DrawGeneralNavigation();
        ImGui.EndChild();
        ImGui.EndGroup();

        ImGui.SameLine(0, style.ItemSpacing.X * 1.75f);

        ImGui.BeginGroup();
        ImGui.BeginChild("GeneralSettingsContent", new Vector2(0, navHeight), false);

        _ctx.UiShared.UnderlinedBigText("General Settings", UIColors.Get("LightlessBlue"));
        ImGui.Dummy(new Vector2(10));
        _ctx.UiShared.BigText("Notes");

        DrawImportExportSection();
        ImGui.Separator();
        DrawPopupAutoFillSection();
        ImGui.Separator();
        ImGui.Dummy(new Vector2(10));
        _ctx.UiShared.BigText("UI");
        DrawBehaviorSection();
        ImGui.Separator();
        DrawLightfinderSection();
        ImGui.Separator();
        DrawPairListSection();
        ImGui.Separator();
        DrawBlacklistSection();
        ImGui.Separator();
        DrawProfilesSection();
        ImGui.Separator();
        ImGui.Dummy(new Vector2(10));
        _ctx.UiShared.BigText("UI Theme");
        DrawColorsSection();
        ImGui.Separator();
        DrawServerInfoBarSection();
        ImGui.Separator();
        DrawNameplateSection();
        ImGui.Separator();
        ImGui.Dummy(new Vector2(10));
        _ctx.UiShared.BigText("Animation");
        DrawAnimationBonesSection();
        ImGui.Separator();
        DrawShadersSection();

        ImGui.EndChild();
        ImGui.EndGroup();

        ImGui.Separator();
        generalSelune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
    }

    private void DrawGeneralNavigation()
    {
        var buttonWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
        var buttonHeight = Math.Max(ImGui.GetFrameHeight(), 36f * ImGuiHelpers.GlobalScale);
        for (var i = 0; i < _generalTreeNavOrder.Length; i++)
        {
            var label = _generalTreeNavOrder[i];
            using var id = ImRaii.PushId(label);
            var isTarget = string.Equals(_generalOpenTreeTarget, label, StringComparison.Ordinal) ||
                           string.Equals(_generalScrollTarget, label, StringComparison.Ordinal);
            using var activeColor = isTarget
                ? ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.TabActive])
                : null;
            using var activeHover = isTarget
                ? ImRaii.PushColor(ImGuiCol.ButtonHovered, ImGui.GetStyle().Colors[(int)ImGuiCol.TabHovered])
                : null;
            using var activeActive = isTarget
                ? ImRaii.PushColor(ImGuiCol.ButtonActive, ImGui.GetStyle().Colors[(int)ImGuiCol.TabActive])
                : null;

            if (ImGui.Button(label, new Vector2(buttonWidth, buttonHeight)))
            {
                FocusSection(label);
            }

            if (_generalNavSeparatorAfter.Contains(label) && i < _generalTreeNavOrder.Length - 1)
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
            }
        }
    }

    private GeneralTreeScope BeginGeneralTree(string label, Vector4 color)
    {
        var shouldForceOpen = string.Equals(_generalOpenTreeTarget, label, StringComparison.Ordinal);
        if (shouldForceOpen)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        var open = _ctx.UiShared.MediumTreeNode(label, color);
        if (shouldForceOpen)
        {
            _generalOpenTreeTarget = null;
        }

        var headerMin = ImGui.GetItemRectMin();
        var headerMax = ImGui.GetItemRectMax();
        var windowPos = ImGui.GetWindowPos();
        var contentRegionMin = windowPos + ImGui.GetWindowContentRegionMin();
        var contentRegionMax = windowPos + ImGui.GetWindowContentRegionMax();

        if (open && string.Equals(_generalScrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _generalScrollTarget = null;
        }

        return new GeneralTreeScope(open, color, GetGeneralTreeHighlightAlpha(label), headerMin, headerMax, contentRegionMin, contentRegionMax);
    }

    private float GetGeneralTreeHighlightAlpha(string label)
    {
        if (!_generalTreeHighlights.TryGetValue(label, out var startTime))
            return 0f;

        var elapsed = (float)(ImGui.GetTime() - startTime);
        if (elapsed >= _generalTreeHighlightDuration)
        {
            _generalTreeHighlights.Remove(label);
            return 0f;
        }

        return 1f - (elapsed / _generalTreeHighlightDuration);
    }

    private void DrawImportExportSection()
    {
        using var importExportTree = BeginGeneralTree("Import & Export", UIColors.Get("LightlessPurple"));
        if (importExportTree.Visible)
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.StickyNote, "Export all your user notes to clipboard"))
            {
                var snapshot = _ctx.PairUiService.GetSnapshot();
                ImGui.SetClipboardText(UiSharedService.GetNotes(snapshot.DirectPairs
                    .UnionBy(snapshot.GroupPairs.SelectMany(p => p.Value), p => p.UserData,
                        LightlessSync.API.Data.Comparer.UserDataComparer.Instance).ToList()));
            }

            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileImport, "Import notes from clipboard"))
            {
                _notesSuccessfullyApplied = null;
                var notes = ImGui.GetClipboardText();
                _notesSuccessfullyApplied = _ctx.UiShared.ApplyNotesFromClipboard(notes, _overwriteExistingLabels);
            }

            ImGui.SameLine();
            ImGui.Checkbox("Overwrite existing notes", ref _overwriteExistingLabels);
            _ctx.UiShared.DrawHelpText(
                "If this option is selected all already existing notes for UIDs will be overwritten by the imported notes.");
            if (_notesSuccessfullyApplied.HasValue && _notesSuccessfullyApplied.Value)
            {
                UiSharedService.ColorTextWrapped("User Notes successfully imported", UIColors.Get("LightlessBlue"));
            }
            else if (_notesSuccessfullyApplied.HasValue && !_notesSuccessfullyApplied.Value)
            {
                UiSharedService.ColorTextWrapped(
                    "Attempt to import notes from clipboard failed. Check formatting and try again",
                    ImGuiColors.DalamudRed);
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            importExportTree.MarkContentEnd();
        }
    }

    private void DrawPopupAutoFillSection()
    {
        var openPopupOnAddition = _ctx.ConfigService.Current.OpenPopupOnAdd;

        using var popupTree = BeginGeneralTree("Popup & Auto Fill", UIColors.Get("LightlessPurple"));
        if (popupTree.Visible)
        {
            if (ImGui.Checkbox("Open Notes Popup on user addition", ref openPopupOnAddition))
            {
                _ctx.ConfigService.Current.OpenPopupOnAdd = openPopupOnAddition;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will open a popup that allows you to set the notes for a user after successfully adding them to your individual pairs.");

            var autoPopulateNotes = _ctx.ConfigService.Current.AutoPopulateEmptyNotesFromCharaName;
            if (ImGui.Checkbox("Automatically populate notes using player names", ref autoPopulateNotes))
            {
                _ctx.ConfigService.Current.AutoPopulateEmptyNotesFromCharaName = autoPopulateNotes;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will automatically populate user notes using the first encountered player name if the note was not set prior");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            popupTree.MarkContentEnd();
        }
    }

    private void DrawBehaviorSection()
    {
        var showUiWhenUiHidden = _ctx.ConfigService.Current.ShowUiWhenUiHidden;
        var showUiInGpose = _ctx.ConfigService.Current.ShowUiInGpose;
        var enableParticleEffects = _ctx.ConfigService.Current.EnableParticleEffects;
        var enableRightClickMenu = _ctx.ConfigService.Current.EnableRightClickMenus;
        var enableDtrEntry = _ctx.ConfigService.Current.EnableDtrEntry;
        var showUidInDtrTooltip = _ctx.ConfigService.Current.ShowUidInDtrTooltip;
        var preferNoteInDtrTooltip = _ctx.ConfigService.Current.PreferNoteInDtrTooltip;

        using var behaviorTree = BeginGeneralTree("Behavior", UIColors.Get("LightlessPurple"));
        if (behaviorTree.Visible)
        {
            if (ImGui.Checkbox("Show Lightless windows when game UI is hidden", ref showUiWhenUiHidden))
            {
                _ctx.ConfigService.Current.ShowUiWhenUiHidden = showUiWhenUiHidden;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("When disabled, Lightless windows (except chat) are hidden when the game UI is hidden.");

            if (ImGui.Checkbox("Show Lightless windows in group pose", ref showUiInGpose))
            {
                _ctx.ConfigService.Current.ShowUiInGpose = showUiInGpose;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("When disabled, Lightless windows (except chat) are hidden while in group pose.");

            if (ImGui.Checkbox("Enable Particle Effects", ref enableParticleEffects))
            {
                _ctx.ConfigService.Current.EnableParticleEffects = enableParticleEffects;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("This will enable particle effects in the UI.");

            if (ImGui.Checkbox("Enable Game Right Click Menu Entries", ref enableRightClickMenu))
            {
                _ctx.ConfigService.Current.EnableRightClickMenus = enableRightClickMenu;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("This will add all Lightless related right click menu entries in the game UI.");

            if (ImGui.Checkbox("Display status and visible pair count in Server Info Bar", ref enableDtrEntry))
            {
                _ctx.ConfigService.Current.EnableDtrEntry = enableDtrEntry;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will add Lightless connection status and visible pair count in the Server Info Bar.\nYou can further configure this through your Dalamud Settings.");

            using (ImRaii.Disabled(!enableDtrEntry))
            {
                using var indent = ImRaii.PushIndent();
                if (ImGui.Checkbox("Show visible character's UID in tooltip", ref showUidInDtrTooltip))
                {
                    _ctx.ConfigService.Current.ShowUidInDtrTooltip = showUidInDtrTooltip;
                    _ctx.ConfigService.Save();
                }

                if (ImGui.Checkbox("Prefer notes over player names in tooltip", ref preferNoteInDtrTooltip))
                {
                    _ctx.ConfigService.Current.PreferNoteInDtrTooltip = preferNoteInDtrTooltip;
                    _ctx.ConfigService.Save();
                }
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            behaviorTree.MarkContentEnd();
        }
    }

    private void DrawLightfinderSection()
    {
        using var lightfinderTree = BeginGeneralTree("Lightfinder", UIColors.Get("LightlessPurple"));
        if (lightfinderTree.Visible)
        {
            bool autoEnable = _ctx.ConfigService.Current.LightfinderAutoEnableOnConnect;
            var autoAlign = _ctx.ConfigService.Current.LightfinderAutoAlign;
            var offsetX = (int)_ctx.ConfigService.Current.LightfinderLabelOffsetX;
            var offsetY = (int)_ctx.ConfigService.Current.LightfinderLabelOffsetY;
            var labelScale = _ctx.ConfigService.Current.LightfinderLabelScale;
            bool showLightfinderInDtr = _ctx.ConfigService.Current.ShowLightfinderInDtr;
            var dtrLightfinderEnabled = SwapColorChannels(_ctx.ConfigService.Current.DtrColorsLightfinderEnabled);
            var dtrLightfinderDisabled = SwapColorChannels(_ctx.ConfigService.Current.DtrColorsLightfinderDisabled);
            var dtrLightfinderCooldown = SwapColorChannels(_ctx.ConfigService.Current.DtrColorsLightfinderCooldown);
            var dtrLightfinderUnavailable = SwapColorChannels(_ctx.ConfigService.Current.DtrColorsLightfinderUnavailable);

            ImGui.TextUnformatted("Connection");
            if (ImGui.Checkbox("Auto-enable Lightfinder on server connection", ref autoEnable))
            {
                _ctx.ConfigService.Current.LightfinderAutoEnableOnConnect = autoEnable;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("When enabled, Lightfinder will automatically turn on after reconnecting to the Lightless server.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderNameplateColors();
            ImGui.Spacing();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderInfoBar(showLightfinderInDtr, ref dtrLightfinderEnabled, ref dtrLightfinderDisabled, ref dtrLightfinderCooldown, ref dtrLightfinderUnavailable);
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderRenderMode();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderAlignment(autoAlign, ref offsetX, ref offsetY, ref labelScale);
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderVisibility();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            DrawLightfinderLabel();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            lightfinderTree.MarkContentEnd();
        }
    }

    private void DrawLightfinderNameplateColors()
    {
        ImGui.TextUnformatted("Lightfinder Nameplate Colors");
        if (ImGui.BeginTable("##LightfinderColorTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("Color", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 40f);
            ImGui.TableHeadersRow();

            var lightfinderColors = new (string Key, string Label, string Description)[]
            {
                ("Lightfinder", "Nameplate Text", "Color used for Lightfinder nameplate text."),
                ("LightfinderEdge", "Nameplate Outline", "Outline color applied around Lightfinder nameplate text.")
            };

            foreach (var (key, label, description) in lightfinderColors)
            {
                ImGui.TableNextRow();

                ImGui.TableSetColumnIndex(0);
                var colorValue = UIColors.Get(key);
                if (ImGui.ColorEdit4($"##color_{key}", ref colorValue, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
                {
                    UIColors.Set(key, colorValue);
                }
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(label);

                ImGui.TableSetColumnIndex(1);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(description);

                ImGui.TableSetColumnIndex(2);
                using var resetId = ImRaii.PushId($"Reset_{key}");
                var availableWidth = ImGui.GetContentRegionAvail().X;
                var isCustom = UIColors.IsCustom(key);
                using (ImRaii.Disabled(!isCustom))
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        if (ImGui.Button(FontAwesomeIcon.Undo.ToIconString(), new Vector2(availableWidth, 0)))
                        {
                            UIColors.Reset(key);
                        }
                    }
                }
                UiSharedService.AttachToolTip(isCustom ? "Reset this color to default" : "Color is already at default value");
            }

            ImGui.EndTable();
        }
    }

    private void DrawLightfinderInfoBar(bool showLightfinderInDtr, ref DtrEntry.Colors dtrLightfinderEnabled, ref DtrEntry.Colors dtrLightfinderDisabled, ref DtrEntry.Colors dtrLightfinderCooldown, ref DtrEntry.Colors dtrLightfinderUnavailable)
    {
        ImGui.TextUnformatted("Lightfinder Info Bar");
        var showInDtr = showLightfinderInDtr;
        if (ImGui.Checkbox("Show Lightfinder status in Server info bar", ref showInDtr))
        {
            _ctx.ConfigService.Current.ShowLightfinderInDtr = showInDtr;
            _ctx.ConfigService.Save();
        }
        _ctx.UiShared.DrawHelpText("Adds a Lightfinder status to the Server info bar. Left click toggles Lightfinder when visible.");

        var lightfinderDisplayMode = _ctx.ConfigService.Current.LightfinderDtrDisplayMode;
        var lightfinderDisplayLabel = lightfinderDisplayMode switch
        {
            LightfinderDtrDisplayMode.PendingPairRequests => "Pending pair requests",
            _ => "Nearby Lightfinder users",
        };

        ImGui.BeginDisabled(!showInDtr);
        if (ImGui.BeginCombo("Info display", lightfinderDisplayLabel))
        {
            foreach (var option in Enum.GetValues<LightfinderDtrDisplayMode>())
            {
                var optionLabel = option switch
                {
                    LightfinderDtrDisplayMode.PendingPairRequests => "Pending pair requests",
                    _ => "Nearby Lightfinder users",
                };

                var selected = option == lightfinderDisplayMode;
                if (ImGui.Selectable(optionLabel, selected))
                {
                    _ctx.ConfigService.Current.LightfinderDtrDisplayMode = option;
                    _ctx.ConfigService.Save();
                }

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }
        ImGui.EndDisabled();
        _ctx.UiShared.DrawHelpText("Choose what the Lightfinder info bar displays while Lightfinder is active.");

        bool useLightfinderColors = _ctx.ConfigService.Current.UseLightfinderColorsInDtr;
        if (ImGui.Checkbox("Color-code the Lightfinder info bar according to status", ref useLightfinderColors))
        {
            _ctx.ConfigService.Current.UseLightfinderColorsInDtr = useLightfinderColors;
            _ctx.ConfigService.Save();
        }

        ImGui.BeginDisabled(!showInDtr || !useLightfinderColors);
        const ImGuiTableFlags lightfinderInfoTableFlags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit;
        if (ImGui.BeginTable("##LightfinderInfoBarColorTable", 3, lightfinderInfoTableFlags))
        {
            ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 220f);
            ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 40f);
            ImGui.TableHeadersRow();

            DrawDtrColorRow(
                "enabled",
                "Enabled",
                "Displayed when Lightfinder is active.",
                ref dtrLightfinderEnabled,
                SwapColorChannels(_defaultConfig.DtrColorsLightfinderEnabled),
                value => _ctx.ConfigService.Current.DtrColorsLightfinderEnabled = SwapColorChannels(value));

            DrawDtrColorRow(
                "disabled",
                "Disabled",
                "Shown when Lightfinder is turned off.",
                ref dtrLightfinderDisabled,
                SwapColorChannels(_defaultConfig.DtrColorsLightfinderDisabled),
                value => _ctx.ConfigService.Current.DtrColorsLightfinderDisabled = SwapColorChannels(value));

            DrawDtrColorRow(
                "cooldown",
                "Cooldown",
                "Displayed while Lightfinder is on cooldown.",
                ref dtrLightfinderCooldown,
                SwapColorChannels(_defaultConfig.DtrColorsLightfinderCooldown),
                value => _ctx.ConfigService.Current.DtrColorsLightfinderCooldown = SwapColorChannels(value));

            DrawDtrColorRow(
                "unavailable",
                "Unavailable",
                "Used when Lightfinder is not available on the current server.",
                ref dtrLightfinderUnavailable,
                SwapColorChannels(_defaultConfig.DtrColorsLightfinderUnavailable),
                value => _ctx.ConfigService.Current.DtrColorsLightfinderUnavailable = SwapColorChannels(value));

            ImGui.EndTable();
        }
        ImGui.EndDisabled();
    }

    private void DrawLightfinderRenderMode()
    {
        ImGui.TextUnformatted("Nameplate Label Rendering");
        var labelRenderer = _ctx.ConfigService.Current.LightfinderLabelRenderer;
        var labelRendererLabel = labelRenderer switch
        {
            LightfinderLabelRenderer.SignatureHook => "Native Nameplate Rendering",
            _ => "ImGui Overlay",
        };

        if (ImGui.BeginCombo("Render mode", labelRendererLabel))
        {
            foreach (var option in Enum.GetValues<LightfinderLabelRenderer>())
            {
                var optionLabel = option switch
                {
                    LightfinderLabelRenderer.SignatureHook => "Native Nameplate Rendering",
                    _ => "ImGui Overlay",
                };

                var selected = option == labelRenderer;
                if (ImGui.Selectable(optionLabel, selected))
                {
                    if (option == LightfinderLabelRenderer.SignatureHook)
                    {
                        _pendingLightfinderRenderer = option;
                        _showLightfinderRendererWarning = true;
                    }
                    else
                    {
                        _ctx.ConfigService.Current.LightfinderLabelRenderer = option;
                        _ctx.ConfigService.Save();
                        _ctx.NameplateService.RequestRedraw();
                    }
                }
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        if (_showLightfinderRendererWarning)
        {
            ImGui.SetNextWindowSize(new Vector2(450f, 0f), ImGuiCond.Appearing);
            ImGui.OpenPopup("Nameplate Warning");
        }

        if (ImGui.BeginPopupModal("Nameplate Warning", ref _showLightfinderRendererWarning, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextColored(UIColors.Get("DimRed"), "USE AT YOUR RISK!");
            ImGui.Spacing();
            ImGui.TextWrapped("Writing on to the native Nameplates is known to be unstable and MAY cause crashes. DO NOT REPORT THOSE CRASHES TO DALAMUD. We will also not be supporting Nameplate crashes. You have been warned.");
            ImGui.Spacing();
            ImGui.TextWrapped("By accepting this warning, you understand that you are using this feature at risk of crashing.");
            ImGui.Spacing();

            var buttonWidth = ImGui.GetContentRegionAvail().X;
            if (ImGui.Button("I Understand", new Vector2(buttonWidth, 0)))
            {
                _ctx.ConfigService.Current.LightfinderLabelRenderer = _pendingLightfinderRenderer;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
                _showLightfinderRendererWarning = false;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        _ctx.UiShared.DrawHelpText("Choose how Lightfinder labels render: the default ImGui overlay or native nameplate nodes via signature hook.");
    }

    private void DrawLightfinderAlignment(bool autoAlign, ref int offsetX, ref int offsetY, ref float labelScale)
    {
        ImGui.TextUnformatted("Alignment");
        var currentAutoAlign = autoAlign;
        ImGui.BeginDisabled(currentAutoAlign);
        if (ImGui.SliderInt("Label Offset X", ref offsetX, -200, 200))
        {
            _ctx.ConfigService.Current.LightfinderLabelOffsetX = (short)offsetX;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.LightfinderLabelOffsetX = 0;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default.");
        ImGui.EndDisabled();
        _ctx.UiShared.DrawHelpText(
            "Moves the Lightfinder label horizontally on player nameplates.\nUnavailable when automatic alignment is enabled.");

        if (ImGui.SliderInt("Label Offset Y", ref offsetY, -200, 200))
        {
            _ctx.ConfigService.Current.LightfinderLabelOffsetY = (short)offsetY;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.LightfinderLabelOffsetY = 0;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default.");
        _ctx.UiShared.DrawHelpText("Moves the Lightfinder label vertically on player nameplates.");

        if (ImGui.SliderFloat("Label Size", ref labelScale, 0.5f, 2.0f, "%.2fx"))
        {
            _ctx.ConfigService.Current.LightfinderLabelScale = labelScale;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.LightfinderLabelScale = 1.0f;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default.");
        _ctx.UiShared.DrawHelpText("Adjusts the Lightfinder label size for both text and icon modes.");

        ImGui.Dummy(new Vector2(8));

        if (ImGui.Checkbox("Automatically align with nameplate", ref currentAutoAlign))
        {
            _ctx.ConfigService.Current.LightfinderAutoAlign = currentAutoAlign;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        _ctx.UiShared.DrawHelpText(
            "Automatically position the label relative to the in-game nameplate. Turn off to rely entirely on manual offsets.");

        if (currentAutoAlign)
        {
            var alignmentOption = _ctx.ConfigService.Current.LabelAlignment;
            var alignmentLabel = alignmentOption switch
            {
                LabelAlignment.Left => "Left",
                LabelAlignment.Right => "Right",
                _ => "Center",
            };

            if (ImGui.BeginCombo("Horizontal Alignment", alignmentLabel))
            {
                foreach (LabelAlignment option in Enum.GetValues<LabelAlignment>())
                {
                    var optionLabel = option switch
                    {
                        LabelAlignment.Left => "Left",
                        LabelAlignment.Right => "Right",
                        _ => "Center",
                    };
                    var selected = option == alignmentOption;
                    if (ImGui.Selectable(optionLabel, selected))
                    {
                        _ctx.ConfigService.Current.LabelAlignment = option;
                        _ctx.ConfigService.Save();
                        _ctx.NameplateService.RequestRedraw();
                    }

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }
        }
    }

    private void DrawLightfinderVisibility()
    {
        ImGui.TextUnformatted("Visibility");
        var showOwn = _ctx.ConfigService.Current.LightfinderLabelShowOwn;
        if (ImGui.Checkbox("Show your own Lightfinder label", ref showOwn))
        {
            _ctx.ConfigService.Current.LightfinderLabelShowOwn = showOwn;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        _ctx.UiShared.DrawHelpText("Toggles your own Lightfinder label.");

        var showPaired = _ctx.ConfigService.Current.LightfinderLabelShowPaired;
        if (ImGui.Checkbox("Show paired player(s) Lightfinder label", ref showPaired))
        {
            _ctx.ConfigService.Current.LightfinderLabelShowPaired = showPaired;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }

        _ctx.UiShared.DrawHelpText("Toggles paired player(s) Lightfinder label.");

        var showHidden = _ctx.ConfigService.Current.LightfinderLabelShowHidden;
        if (ImGui.Checkbox("Show Lightfinder label when no nameplate(s) is visible", ref showHidden))
        {
            _ctx.ConfigService.Current.LightfinderLabelShowHidden = showHidden;
            _ctx.ConfigService.Save();
            _ctx.NameplateService.RequestRedraw();
        }
        _ctx.UiShared.DrawHelpText("Toggles Lightfinder label when no nameplate(s) is visible.");
    }

    private void DrawLightfinderLabel()
    {
        ImGui.TextUnformatted("Label");
        var useIcon = _ctx.ConfigService.Current.LightfinderLabelUseIcon;
        if (ImGui.Checkbox("Show icon instead of text", ref useIcon))
        {
            _ctx.ConfigService.Current.LightfinderLabelUseIcon = useIcon;
            _ctx.ConfigService.Save();

            if (useIcon)
            {
                RefreshLightfinderIconState();
            }
            else
            {
                _lightfinderIconInputInitialized = false;
                _lightfinderIconPresetIndex = -1;
            }
        }

        _ctx.UiShared.DrawHelpText("Switch between the Lightfinder text label and an icon on nameplates.");

        if (useIcon)
        {
            if (!_lightfinderIconInputInitialized)
            {
                RefreshLightfinderIconState();
            }

            var currentPresetLabel = _lightfinderIconPresetIndex >= 0
                ? $"{GetLightfinderPresetGlyph(_lightfinderIconPresetIndex)} {LightfinderIconPresets[_lightfinderIconPresetIndex].Label}"
                : "Custom";

            if (ImGui.BeginCombo("Preset Icon", currentPresetLabel))
            {
                for (int i = 0; i < LightfinderIconPresets.Length; i++)
                {
                    var optionGlyph = GetLightfinderPresetGlyph(i);
                    var preview = $"{optionGlyph} {LightfinderIconPresets[i].Label}";
                    var selected = i == _lightfinderIconPresetIndex;
                    if (ImGui.Selectable(preview, selected))
                    {
                        _lightfinderIconInput = LightFinderPlateHandler.NormalizeIconGlyph(optionGlyph);
                        _lightfinderIconPresetIndex = i;
                    }
                }

                if (ImGui.Selectable("Custom", _lightfinderIconPresetIndex == -1))
                {
                    _lightfinderIconPresetIndex = -1;
                }

                ImGui.EndCombo();
            }

            var editorBuffer = _lightfinderIconInput;
            if (ImGui.InputText("Icon Glyph", ref editorBuffer, 16))
            {
                _lightfinderIconInput = editorBuffer;
                _lightfinderIconPresetIndex = -1;
            }

            if (ImGui.Button("Apply Icon"))
            {
                var normalized = LightFinderPlateHandler.NormalizeIconGlyph(_lightfinderIconInput);
                ApplyLightfinderIcon(normalized, _lightfinderIconPresetIndex);
            }

            ImGui.SameLine();
            if (ImGui.Button("Reset Icon"))
            {
                var defaultGlyph = LightFinderPlateHandler.NormalizeIconGlyph(null);
                var defaultIndex = -1;
                for (int i = 0; i < LightfinderIconPresets.Length; i++)
                {
                    if (string.Equals(GetLightfinderPresetGlyph(i), defaultGlyph, StringComparison.Ordinal))
                    {
                        defaultIndex = i;
                        break;
                    }
                }

                if (defaultIndex < 0)
                {
                    defaultIndex = 0;
                }

                ApplyLightfinderIcon(GetLightfinderPresetGlyph(defaultIndex), defaultIndex);
            }

            var previewGlyph = LightFinderPlateHandler.NormalizeIconGlyph(_lightfinderIconInput);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.Text($"Preview: {previewGlyph}");
            _ctx.UiShared.DrawHelpText(
                "Enter a hex code (e.g. E0BB), pick a preset, or paste an icon character directly.");
        }
        else
        {
            _lightfinderIconInputInitialized = false;
            _lightfinderIconPresetIndex = -1;
        }
    }

    private static string GetLightfinderPresetGlyph(int index)
    {
        return LightFinderPlateHandler.NormalizeIconGlyph(
            SeIconCharExtensions.ToIconString(LightfinderIconPresets[index].Icon));
    }

    private void RefreshLightfinderIconState()
    {
        var normalized = LightFinderPlateHandler.NormalizeIconGlyph(_ctx.ConfigService.Current.LightfinderLabelIconGlyph);
        _lightfinderIconInput = LightFinderPlateHandler.NormalizeIconGlyph(normalized);
        _lightfinderIconInputInitialized = true;

        _lightfinderIconPresetIndex = -1;
        for (int i = 0; i < LightfinderIconPresets.Length; i++)
        {
            if (string.Equals(GetLightfinderPresetGlyph(i), normalized, StringComparison.Ordinal))
            {
                _lightfinderIconPresetIndex = i;
                break;
            }
        }
    }

    private void ApplyLightfinderIcon(string normalizedGlyph, int presetIndex)
    {
        _ctx.ConfigService.Current.LightfinderLabelIconGlyph = normalizedGlyph;
        _ctx.ConfigService.Save();
        _lightfinderIconInput = LightFinderPlateHandler.NormalizeIconGlyph(normalizedGlyph);
        _lightfinderIconPresetIndex = presetIndex;
        _lightfinderIconInputInitialized = true;
    }

    private void DrawPairListSection()
    {
        var showNameInsteadOfNotes = _ctx.ConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible;
        var showVisibleSeparate = _ctx.ConfigService.Current.ShowVisibleUsersSeparately;
        var showOfflineSeparate = _ctx.ConfigService.Current.ShowOfflineUsersSeparately;
        var groupUpSyncshells = _ctx.ConfigService.Current.GroupUpSyncshells;
        var groupedSyncshells = _ctx.ConfigService.Current.ShowGroupedSyncshellsInAll;
        var groupInVisible = _ctx.ConfigService.Current.ShowSyncshellUsersInVisible;
        var syncshellOfflineSeparate = _ctx.ConfigService.Current.ShowSyncshellOfflineUsersSeparately;
        var preferNotesInsteadOfName = _ctx.ConfigService.Current.PreferNotesOverNamesForVisible;
        var useFocusTarget = _ctx.ConfigService.Current.UseFocusTarget;
        var greenVisiblePair = _ctx.ConfigService.Current.ShowVisiblePairsGreenEye;

        using var pairListTree = BeginGeneralTree("Pair List", UIColors.Get("LightlessPurple"));
        if (pairListTree.Visible)
        {
            if (ImGui.Checkbox("Show separate Visible group", ref showVisibleSeparate))
            {
                _ctx.ConfigService.Current.ShowVisibleUsersSeparately = showVisibleSeparate;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText(
                "This will show all currently visible users in a special 'Visible' group in the main UI.");

            using (ImRaii.Disabled(!showVisibleSeparate))
            {
                using var indent = ImRaii.PushIndent();
                if (ImGui.Checkbox("Show Syncshell Users in Visible Group", ref groupInVisible))
                {
                    _ctx.ConfigService.Current.ShowSyncshellUsersInVisible = groupInVisible;
                    _ctx.ConfigService.Save();
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                }
            }

            if (ImGui.Checkbox("Show separate Offline group", ref showOfflineSeparate))
            {
                _ctx.ConfigService.Current.ShowOfflineUsersSeparately = showOfflineSeparate;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText(
                "This will show all currently offline users in a special 'Offline' group in the main UI.");

            using (ImRaii.Disabled(!showOfflineSeparate))
            {
                using var indent = ImRaii.PushIndent();
                if (ImGui.Checkbox("Show separate Offline group for Syncshell users", ref syncshellOfflineSeparate))
                {
                    _ctx.ConfigService.Current.ShowSyncshellOfflineUsersSeparately = syncshellOfflineSeparate;
                    _ctx.ConfigService.Save();
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                }
            }

            if (ImGui.Checkbox("Group up all syncshells in one folder", ref groupUpSyncshells))
            {
                _ctx.ConfigService.Current.GroupUpSyncshells = groupUpSyncshells;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText(
                "This will group up all Syncshells in a special 'All Syncshells' folder in the main UI.");

            if (ImGui.Checkbox("Show grouped syncshells in main screen/all syncshells", ref groupedSyncshells))
            {
                _ctx.ConfigService.Current.ShowGroupedSyncshellsInAll = groupedSyncshells;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText("This will show grouped syncshells in main screen or group 'All Syncshells'.");

            if (ImGui.Checkbox("Show player name for visible players", ref showNameInsteadOfNotes))
            {
                _ctx.ConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible = showNameInsteadOfNotes;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText(
                "This will show the character name instead of custom set note when a character is visible");

            ImGui.Indent();
            if (!_ctx.ConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible) ImGui.BeginDisabled();
            if (ImGui.Checkbox("Prefer notes over player names for visible players", ref preferNotesInsteadOfName))
            {
                _ctx.ConfigService.Current.PreferNotesOverNamesForVisible = preferNotesInsteadOfName;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new RefreshUiMessage());
            }

            _ctx.UiShared.DrawHelpText("If you set a note for a player it will be shown instead of the player name");
            if (!_ctx.ConfigService.Current.ShowCharacterNameInsteadOfNotesForVisible) ImGui.EndDisabled();
            ImGui.Unindent();

            if (ImGui.Checkbox("Set visible pairs as focus targets when clicking the eye", ref useFocusTarget))
            {
                _ctx.ConfigService.Current.UseFocusTarget = useFocusTarget;
                _ctx.ConfigService.Save();
            }

            if (ImGui.Checkbox("Set visible pair icon to an green color", ref greenVisiblePair))
            {
                _ctx.ConfigService.Current.ShowVisiblePairsGreenEye = greenVisiblePair;
                _ctx.ConfigService.Save();
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            pairListTree.MarkContentEnd();
        }
    }

    private void DrawBlacklistSection()
    {
        using var blacklistTree = BeginGeneralTree("Blacklist", UIColors.Get("LightlessPurple"));
        if (blacklistTree.Visible)
        {
            ImGui.TextUnformatted("Blacklisted UIDs cannot be paired with you and are ignored by pairing requests.");
            _ctx.UiShared.DrawHelpText("Use the pair menu or type UID below to blacklist someone. Use the buttons in list to unblock.");

            ImGui.Separator();

            ImGui.TextUnformatted("Manually blacklist a UID:");
            ImGui.SetNextItemWidth(260f * ImGuiHelpers.GlobalScale);

            var submitViaEnter = ImGui.InputTextWithHint(
                "##blacklist_uid_add",
                "Enter UID...",
                ref _blacklistUidInput,
                64,
                ImGuiInputTextFlags.EnterReturnsTrue);

            ImGui.SameLine();

            var submitViaButton = _ctx.UiShared.IconTextButton(
                FontAwesomeIcon.Ban,
                "Blacklist",
                120f * ImGuiHelpers.GlobalScale,
                true);

            if (submitViaEnter || submitViaButton)
            {
                var uid = (_blacklistUidInput ?? string.Empty).Trim();
                if (uid.Length > 0)
                {
                    _blacklistUidInput = string.Empty;
                    _ = UserBlacklist(uid);
                    _ctx.Mediator.Publish(new RefreshUiMessage());
                }
            }

            ImGui.Spacing();

            var uids = _ctx.BlacklistService.GetAll();
            if (uids.Length == 0)
            {
                ImGui.TextDisabled("No blacklisted UIDs.");
            }
            else if (ImGui.BeginTable("##blacklistTable", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("UID", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 120f * ImGuiHelpers.GlobalScale);
                ImGui.TableHeadersRow();

                foreach (var uid in uids)
                {
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    ImGui.TextUnformatted(uid);

                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextUnformatted(_ctx.ServerConfigurationManager.GetNoteForUid(uid));

                    ImGui.TableSetColumnIndex(2);
                    ImGui.PushID(uid);

                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Undo, "Unblock"))
                    {
                        _ = _ctx.BlacklistService.UnblockAsync(uid);
                        _ctx.Mediator.Publish(new RefreshUiMessage());
                    }

                    ImGui.PopID();
                }

                ImGui.EndTable();
            }

            ImGui.TreePop();
            blacklistTree.MarkContentEnd();
        }
    }

    private async Task UserBlacklist(string uid)
    {
        if (_blacklistAddInFlight)
            return;

        _blacklistAddInFlight = true;
        try
        {
            await _ctx.ApiController.UserBlacklist(uid).ConfigureAwait(false);
            await _ctx.BlacklistService.RefreshFromServerAsync().ConfigureAwait(false);
            _ctx.Mediator.Publish(new RefreshUiMessage());
            _ctx.Mediator.Publish(new VisibilityChange());
        }
        catch (Exception ex)
        {
            _ctx.Mediator.Publish(new NotificationMessage(
                "Failed to blacklist user",
                ex.Message,
                NotificationType.Error,
                TimeSpan.FromSeconds(5)));
        }
        finally
        {
            _blacklistAddInFlight = false;
        }
    }

    private void DrawProfilesSection()
    {
        var showProfiles = _ctx.ConfigService.Current.ProfilesShow;
        var showNsfwProfiles = _ctx.ConfigService.Current.ProfilesAllowNsfw;
        var profileDelay = _ctx.ConfigService.Current.ProfileDelay;
        var profileOnRight = _ctx.ConfigService.Current.ProfilePopoutRight;

        using var profilesTree = BeginGeneralTree("Profiles", UIColors.Get("LightlessPurple"));
        if (profilesTree.Visible)
        {
            if (ImGui.Checkbox("Show Lightless Profiles on Hover", ref showProfiles))
            {
                _ctx.Mediator.Publish(new ClearProfileUserDataMessage());
                _ctx.ConfigService.Current.ProfilesShow = showProfiles;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("This will show the configured user profile after a set delay");
            ImGui.Indent();
            if (!showProfiles) ImGui.BeginDisabled();
            if (ImGui.Checkbox("Popout profiles on the right", ref profileOnRight))
            {
                _ctx.ConfigService.Current.ProfilePopoutRight = profileOnRight;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new CompactUiChange(Vector2.Zero, Vector2.Zero));
            }

            _ctx.UiShared.DrawHelpText("Will show profiles on the right side of the main UI");
            if (ImGui.SliderFloat("Hover Delay", ref profileDelay, 1, 10))
            {
                _ctx.ConfigService.Current.ProfileDelay = profileDelay;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("Delay until the profile should be displayed");
            if (!showProfiles) ImGui.EndDisabled();
            ImGui.Unindent();
            if (ImGui.Checkbox("Show profiles marked as NSFW", ref showNsfwProfiles))
            {
                _ctx.Mediator.Publish(new ClearProfileUserDataMessage());
                _ctx.ConfigService.Current.ProfilesAllowNsfw = showNsfwProfiles;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("Will show profiles that have the NSFW tag enabled");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            profilesTree.MarkContentEnd();
        }
    }

    private void DrawColorsSection()
    {
        var useLightlessRedesign = _ctx.ConfigService.Current.UseLightlessRedesign;

        using var colorsTree = BeginGeneralTree("Colors", UIColors.Get("LightlessPurple"));
        if (colorsTree.Visible)
        {
            ImGui.TextUnformatted("UI Theme Colors");

            var colorNames = new[]
            {
                ("LightlessPurple", "Primary Purple", "Section titles and dividers"),
                ("LightlessPurpleActive", "Primary Purple (Active)", "Active tabs and hover highlights"),
                ("LightlessPurpleDefault", "Primary Purple (Inactive)", "Inactive tabs and default dividers"),
                ("LightlessBlue", "Secondary Blue", "Secondary title colors, visable pairs"),
                ("LightlessGreen", "Success Green", "Join buttons and success messages"),
                ("LightlessYellow", "Warning Yellow", "Warning colors"),
                ("LightlessOrange", "Performance Orange", "Performance notifications and warnings"),
                ("PairBlue", "Syncshell Blue", "Syncshell headers, toggle highlights, and moderator actions"),
                ("DimRed", "Error Red", "Error and offline colors"),
                ("HeaderGradientTop", "Header Gradient (Top)", "Top color of the animated header background"),
                ("HeaderGradientBottom", "Header Gradient (Bottom)", "Bottom color of the animated header background"),
                ("HeaderStaticStar", "Header Stars", "Tint color for the static background stars in the header"),
                ("HeaderShootingStar", "Header Shooting Star", "Tint color for the shooting star effect"),
            };

            if (ImGui.BeginTable("##ColorTable", 3,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("Color", ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableHeadersRow();

                foreach (var (colorKey, displayName, description) in colorNames)
                {
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    var currentColor = UIColors.Get(colorKey);
                    var colorToEdit = currentColor;
                    if (ImGui.ColorEdit4($"##color_{colorKey}", ref colorToEdit,
                            ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
                    {
                        UIColors.Set(colorKey, colorToEdit);
                    }

                    ImGui.SameLine();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted(displayName);

                    ImGui.TableSetColumnIndex(1);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted(description);

                    ImGui.TableSetColumnIndex(2);
                    using var resetId = ImRaii.PushId($"Reset_{colorKey}");
                    var availableWidth = ImGui.GetContentRegionAvail().X;
                    var isCustom = UIColors.IsCustom(colorKey);

                    using (ImRaii.Disabled(!isCustom))
                    {
                        using (ImRaii.PushFont(UiBuilder.IconFont))
                        {
                            if (ImGui.Button(FontAwesomeIcon.Undo.ToIconString(), new Vector2(availableWidth, 0)))
                            {
                                UIColors.Reset(colorKey);
                            }
                        }
                    }

                    UiSharedService.AttachToolTip(isCustom
                        ? "Reset this color to default"
                        : "Color is already at default value");
                }

                ImGui.EndTable();
            }

            ImGui.Spacing();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Undo, "Reset All Theme Colors"))
            {
                UIColors.ResetAll();
            }

            _ctx.UiShared.DrawHelpText("This will reset all theme colors to their default values");

            ImGui.Spacing();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurpleDefault"), 1.5f);

            ImGui.TextUnformatted("UI Theme");

            if (ImGui.Checkbox("Use the redesign of the UI for Lightless client", ref useLightlessRedesign))
            {
                _ctx.ConfigService.Current.UseLightlessRedesign = useLightlessRedesign;
                _ctx.ConfigService.Save();
            }

            var usePairColoredUIDs = _ctx.ConfigService.Current.useColoredUIDs;

            if (ImGui.Checkbox("Toggle the colored UID's in pair list", ref usePairColoredUIDs))
            {
                _ctx.ConfigService.Current.useColoredUIDs = usePairColoredUIDs;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText("This changes the vanity colored UID's in pair list.");

            DrawThemeOverridesSection();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            colorsTree.MarkContentEnd();
        }
    }

    private void DrawThemeOverridesSection()
    {
        ImGui.TextUnformatted("Lightless Theme Overrides");
        _ctx.UiShared.DrawHelpText("Adjust the Lightless redesign theme. Overrides only apply when the redesign is enabled.");

        if (!_ctx.ConfigService.Current.UseLightlessRedesign)
            UiSharedService.ColorTextWrapped("The Lightless redesign is currently disabled. Enable it to see these changes take effect.", UIColors.Get("DimRed"));

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("##ThemeOverridesTable", 3, flags))
            return;

        ImGui.TableSetupColumn("Element", ImGuiTableColumnFlags.WidthFixed, 325f);
        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 70f);
        ImGui.TableHeadersRow();

        DrawThemeCategoryRow("Colors");
        foreach (var option in MainStyle.ColorOptions)
            DrawThemeColorRow(option);

        DrawThemeCategoryRow("Spacing & Padding");
        foreach (var option in MainStyle.Vector2Options)
            DrawThemeVectorRow(option);

        DrawThemeCategoryRow("Rounding & Sizes");
        foreach (var option in MainStyle.FloatOptions)
            DrawThemeFloatRow(option);

        ImGui.EndTable();
    }

    private static void DrawThemeCategoryRow(string label)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextColored(UIColors.Get("LightlessPurple"), label);
        ImGui.TableSetColumnIndex(1);
        ImGui.TableSetColumnIndex(2);
    }

    private void DrawThemeColorRow(MainStyle.StyleColorOption option)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextUnformatted(option.Label);
        bool showTooltip = ImGui.IsItemHovered();

        var tooltip = string.Empty;
        if (!string.IsNullOrEmpty(option.Description))
            tooltip = option.Description;

        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;
        overrides.TryGetValue(option.Key, out var existing);

        if (!string.IsNullOrEmpty(option.UiColorKey))
        {
            if (!string.IsNullOrEmpty(tooltip))
                tooltip += "\n";
            tooltip += $"Default uses UIColors[\"{option.UiColorKey}\"]";

            ImGui.SameLine();
            ImGui.TextDisabled($"(UIColors.{option.UiColorKey})");
            if (ImGui.IsItemHovered())
                showTooltip = true;
        }

        ImGui.TableSetColumnIndex(2);
        if (SettingsHelper.DrawStyleResetButton(option.Key, existing?.Color is not null))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Color = null;
                entry.Float = null;
                entry.Vector2 = null;
            });

            existing = null;
        }

        if (showTooltip && !string.IsNullOrEmpty(tooltip))
            ImGui.SetTooltip(tooltip);

        var defaultColor = MainStyle.NormalizeColorVector(option.DefaultValue());
        var current = existing?.Color is { } packed ? SettingsHelper.PackedThemeColorToVector4(packed) : defaultColor;
        var edit = current;

        ImGui.TableSetColumnIndex(1);
        if (ImGui.ColorEdit4($"##theme-color-{option.Key}", ref edit, ImGuiColorEditFlags.AlphaPreviewHalf))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Color = SettingsHelper.ThemeVector4ToPackedColor(edit);
                entry.Float = null;
                entry.Vector2 = null;
            });
        }
    }

    private void DrawThemeVectorRow(MainStyle.StyleVector2Option option)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextUnformatted(option.Label);
        if (!string.IsNullOrEmpty(option.Description) && ImGui.IsItemHovered())
            ImGui.SetTooltip(option.Description);

        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;
        overrides.TryGetValue(option.Key, out var existing);

        ImGui.TableSetColumnIndex(2);
        if (SettingsHelper.DrawStyleResetButton(option.Key, existing?.Vector2 is not null))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Vector2 = null;
                entry.Color = null;
                entry.Float = null;
            });
            existing = null;
        }

        var defaultValue = option.DefaultValue();
        var current = existing?.Vector2 is { } vectorOverride ? (Vector2)vectorOverride : defaultValue;
        var edit = current;

        ImGui.TableSetColumnIndex(1);
        if (ImGui.DragFloat2($"##theme-vector-{option.Key}", ref edit, option.Speed))
        {
            if (option.Min is { } min)
                edit = Vector2.Max(edit, min);
            if (option.Max is { } max)
                edit = Vector2.Min(edit, max);

            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Vector2 = new Vector2Config(edit.X, edit.Y);
                entry.Color = null;
                entry.Float = null;
            });
        }
    }

    private void DrawThemeFloatRow(MainStyle.StyleFloatOption option)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextUnformatted(option.Label);
        if (!string.IsNullOrEmpty(option.Description) && ImGui.IsItemHovered())
            ImGui.SetTooltip(option.Description);

        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;
        overrides.TryGetValue(option.Key, out var existing);

        ImGui.TableSetColumnIndex(2);
        if (SettingsHelper.DrawStyleResetButton(option.Key, existing?.Float is not null))
        {
            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Float = null;
                entry.Color = null;
                entry.Vector2 = null;
            });
            existing = null;
        }

        var current = existing?.Float ?? option.DefaultValue;
        var edit = current;

        var min = option.Min ?? float.MinValue;
        var max = option.Max ?? float.MaxValue;

        ImGui.TableSetColumnIndex(1);
        if (ImGui.DragFloat($"##theme-float-{option.Key}", ref edit, option.Speed, min, max, "%.2f"))
        {
            if (option.Min.HasValue)
                edit = MathF.Max(option.Min.Value, edit);
            if (option.Max.HasValue)
                edit = MathF.Min(option.Max.Value, edit);

            UpdateStyleOverride(option.Key, entry =>
            {
                entry.Float = edit;
                entry.Color = null;
                entry.Vector2 = null;
            });
        }
    }

    private void UpdateStyleOverride(string key, Action<UiStyleOverride> updater)
    {
        var overrides = _ctx.ThemeConfigService.Current.StyleOverrides;

        if (!overrides.TryGetValue(key, out var entry))
            entry = new UiStyleOverride();

        updater(entry);

        if (entry.IsEmpty)
            overrides.Remove(key);
        else
            overrides[key] = entry;

        _ctx.ThemeConfigService.Save();
    }

    private void DrawServerInfoBarSection()
    {
        var useColorsInDtr = _ctx.ConfigService.Current.UseColorsInDtr;
        var dtrColorsDefault = _ctx.ConfigService.Current.DtrColorsDefault;
        var dtrColorsNotConnected = _ctx.ConfigService.Current.DtrColorsNotConnected;
        var dtrColorsPairsInRange = _ctx.ConfigService.Current.DtrColorsPairsInRange;

        using var serverInfoTree = BeginGeneralTree("Server Info Bar", UIColors.Get("LightlessPurple"));
        if (serverInfoTree.Visible)
        {
            ImGui.TextUnformatted("Server Info Bar Colors");

            if (ImGui.Checkbox("Color-code the Server Info Bar entry according to status", ref useColorsInDtr))
            {
                _ctx.ConfigService.Current.UseColorsInDtr = useColorsInDtr;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "This will color the Server Info Bar entry based on connection status and visible pairs.");

            ImGui.BeginDisabled(!useColorsInDtr);
            const ImGuiTableFlags serverInfoTableFlags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit;
            if (ImGui.BeginTable("##ServerInfoBarColorTable", 3, serverInfoTableFlags))
            {
                ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 220f);
                ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Reset", ImGuiTableColumnFlags.WidthFixed, 40f);
                ImGui.TableHeadersRow();

                DrawDtrColorRow(
                    "server-default",
                    "Default",
                    "Displayed when connected without any special status.",
                    ref dtrColorsDefault,
                    _defaultConfig.DtrColorsDefault,
                    value => _ctx.ConfigService.Current.DtrColorsDefault = value);

                DrawDtrColorRow(
                    "server-not-connected",
                    "Not Connected",
                    "Shown while disconnected from the Lightless server.",
                    ref dtrColorsNotConnected,
                    _defaultConfig.DtrColorsNotConnected,
                    value => _ctx.ConfigService.Current.DtrColorsNotConnected = value);

                DrawDtrColorRow(
                    "server-pairs",
                    "Pairs in Range",
                    "Used when nearby paired players are detected.",
                    ref dtrColorsPairsInRange,
                    _defaultConfig.DtrColorsPairsInRange,
                    value => _ctx.ConfigService.Current.DtrColorsPairsInRange = value);

                ImGui.EndTable();
            }
            ImGui.EndDisabled();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            serverInfoTree.MarkContentEnd();
        }
    }

    private void DrawNameplateSection()
    {
        using var nameplateTree = BeginGeneralTree("Nameplate", UIColors.Get("LightlessPurple"));
        if (nameplateTree.Visible)
        {
            ImGui.TextUnformatted("Nameplate Colors");

            var nameColorsEnabled = _ctx.ConfigService.Current.IsNameplateColorsEnabled;
            var nameColors = _ctx.ConfigService.Current.NameplateColors;
            var isFriendOverride = _ctx.ConfigService.Current.overrideFriendColor;
            var isPartyOverride = _ctx.ConfigService.Current.overridePartyColor;

            if (ImGui.Checkbox("Override name color of visible paired players", ref nameColorsEnabled))
            {
                _ctx.ConfigService.Current.IsNameplateColorsEnabled = nameColorsEnabled;
                _ctx.ConfigService.Save();
                _ctx.NameplateService.RequestRedraw();
            }

            _ctx.UiShared.DrawHelpText("This will override the nameplate colors for visible paired players in-game.");

            using (ImRaii.Disabled(!nameColorsEnabled))
            {
                using var indent = ImRaii.PushIndent();
                if (InputDtrColors("Name color", ref nameColors))
                {
                    _ctx.ConfigService.Current.NameplateColors = nameColors;
                    _ctx.ConfigService.Save();
                    _ctx.NameplateService.RequestRedraw();
                }

                if (ImGui.Checkbox("Override friend color", ref isFriendOverride))
                {
                    _ctx.ConfigService.Current.overrideFriendColor = isFriendOverride;
                    _ctx.ConfigService.Save();
                    _ctx.NameplateService.RequestRedraw();
                }

                if (ImGui.Checkbox("Override party color", ref isPartyOverride))
                {
                    _ctx.ConfigService.Current.overridePartyColor = isPartyOverride;
                    _ctx.ConfigService.Save();
                    _ctx.NameplateService.RequestRedraw();
                }
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            nameplateTree.MarkContentEnd();
        }
    }

    private void DrawAnimationBonesSection()
    {
        using var animationTree = BeginGeneralTree("Animation & Bones", UIColors.Get("LightlessPurple"));
        if (animationTree.Visible)
        {
            ImGui.TextUnformatted("Animation Options");

            var modes = new[]
            {
                AnimationValidationMode.Unsafe,
                AnimationValidationMode.Safe,
                AnimationValidationMode.Safest,
            };

            var labels = new[]
            {
                "Unsafe (Off)",
                "Safe (Race Check)",
                "Safest (Race + Bones Check)",
            };

            var tooltips = new[]
            {
                "No validation. Fastest, but may allow incompatible animations.",
                "Validates skeleton race + modded skeleton check. Will be safer to use but will block some animations",
                "Requires matching skeleton race + bone compatibility. Will block alot, not recommended.",
            };

            var currentMode = _ctx.ConfigService.Current.AnimationValidationMode;
            int selectedIndex = Array.IndexOf(modes, currentMode);
            if (selectedIndex < 0) selectedIndex = 1;

            ImGui.SetNextItemWidth(140 * ImGuiHelpers.GlobalScale);

            bool open = ImGui.BeginCombo("Animation validation", labels[selectedIndex]);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tooltips[selectedIndex]);

            if (open)
            {
                for (int i = 0; i < modes.Length; i++)
                {
                    bool isSelected = (i == selectedIndex);

                    if (ImGui.Selectable(labels[i], isSelected))
                    {
                        selectedIndex = i;
                        _ctx.ConfigService.Current.AnimationValidationMode = modes[i];
                        _ctx.ConfigService.Save();
                    }

                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(tooltips[i]);

                    if (isSelected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);

            var cfg = _ctx.ConfigService.Current;

            bool oneBased = cfg.AnimationAllowOneBasedShift;
            if (ImGui.Checkbox("Treat 1-based PAP indices as compatible", ref oneBased))
            {
                cfg.AnimationAllowOneBasedShift = oneBased;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Fixes off-by-one PAPs (one bone differance in bones and PAP). Can also increase crashing, toggle off if alot of crashing is happening");

            bool neighbor = cfg.AnimationAllowNeighborIndexTolerance;
            if (ImGui.Checkbox("Allow 1+- bone index tolerance", ref neighbor))
            {
                cfg.AnimationAllowNeighborIndexTolerance = neighbor;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Looser matching on bone matching. Can reduce false blocks happening but also reduces safety and more prone to crashing.");

            ImGui.TreePop();
            animationTree.MarkContentEnd();
        }
    }

    private void DrawShadersSection()
    {
        using var shadersTree = BeginGeneralTree("Shaders", UIColors.Get("LightlessPurple"));
        if (shadersTree.Visible)
        {
            ImGui.TextUnformatted("Shader File Options");

            bool blockCharacterLegacy = _ctx.ConfigService.Current.BlockCharacterLegacyShpk;
            if (ImGui.Checkbox("Block characterlegacy.shpk", ref blockCharacterLegacy))
            {
                _ctx.ConfigService.Current.BlockCharacterLegacyShpk = blockCharacterLegacy;
                _ctx.ConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "characterlegacy.shpk is a highly experimental shader file used by advanced mod makers. " +
                "If you are getting ReshadeEffectShadderToggler crashes, enable this to block that file from syncing.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
            shadersTree.MarkContentEnd();
        }
    }

    #region DTR Color Helpers

    private static Vector3 PackedColorToVector3(uint color)
        => new(
            (color & 0xFF) / 255f,
            ((color >> 8) & 0xFF) / 255f,
            ((color >> 16) & 0xFF) / 255f);

    private static uint Vector3ToPackedColor(Vector3 color)
    {
        static byte ToByte(float channel)
        {
            var scaled = MathF.Round(Math.Clamp(channel, 0f, 1f) * 255.0f);
            return (byte)Math.Clamp((int)scaled, 0, 255);
        }

        var r = ToByte(color.X);
        var g = ToByte(color.Y);
        var b = ToByte(color.Z);
        return (uint)(r | (g << 8) | (b << 16));
    }

    private static bool DrawDtrColorEditors(ref DtrEntry.Colors colors)
    {
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var foregroundColor = PackedColorToVector3(colors.Foreground);
        var glowColor = PackedColorToVector3(colors.Glow);

        const ImGuiColorEditFlags colorFlags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel;
        var changed = ImGui.ColorEdit3("###foreground", ref foregroundColor, colorFlags);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Foreground Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        changed |= ImGui.ColorEdit3("###glow", ref glowColor, colorFlags);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Glow Color - Set to pure black (#000000) to use the default color");

        if (changed)
            colors = new(Vector3ToPackedColor(foregroundColor), Vector3ToPackedColor(glowColor));

        return changed;
    }

    private void DrawDtrColorRow(string id, string label, string description, ref DtrEntry.Colors colors, DtrEntry.Colors defaultDisplay, Action<DtrEntry.Colors> applyConfig)
    {
        ImGui.TableNextRow();

        ImGui.TableSetColumnIndex(0);
        using (ImRaii.PushId(id))
        {
            var edited = DrawDtrColorEditors(ref colors);
            ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);

            if (edited)
            {
                applyConfig(colors);
                _ctx.ConfigService.Save();
            }
        }

        ImGui.TableSetColumnIndex(1);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(description);

        ImGui.TableSetColumnIndex(2);
        using var resetId = ImRaii.PushId($"reset-{id}");
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var isDefault = colors == defaultDisplay;

        using (ImRaii.Disabled(isDefault))
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                if (ImGui.Button(FontAwesomeIcon.Undo.ToIconString(), new Vector2(availableWidth, 0)))
                {
                    colors = defaultDisplay;
                    applyConfig(defaultDisplay);
                    _ctx.ConfigService.Save();
                }
            }
        }

        UiSharedService.AttachToolTip(isDefault ? "Colors already match the default value." : "Reset these colors to their default values.");
    }

    private static bool InputDtrColors(string label, ref DtrEntry.Colors colors)
    {
        using var id = ImRaii.PushId(label);
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var ret = DrawDtrColorEditors(ref colors);

        ImGui.SameLine(0.0f, innerSpacing);
        ImGui.TextUnformatted(label);

        return ret;
    }

    private static DtrEntry.Colors SwapColorChannels(DtrEntry.Colors colors)
        => new(SwapColorChannels(colors.Foreground), SwapColorChannels(colors.Glow));

    private static uint SwapColorChannels(uint color)
    {
        if (color == 0)
            return 0;

        return ((color & 0xFFu) << 16) | (color & 0xFF00u) | ((color >> 16) & 0xFFu);
    }

    #endregion

    [StructLayout(LayoutKind.Auto)]
    private struct GeneralTreeScope : IDisposable
    {
        private readonly bool _visible;
        private readonly Vector4 _color;
        private readonly float _highlightAlpha;
        private readonly Vector2 _headerMin;
        private readonly Vector2 _headerMax;
        private readonly Vector2 _contentRegionMin;
        private readonly Vector2 _contentRegionMax;
        private Vector2 _contentEnd;
        private bool _hasContentEnd;

        public bool Visible => _visible;

        public GeneralTreeScope(bool visible, Vector4 color, float highlightAlpha, Vector2 headerMin, Vector2 headerMax, Vector2 contentRegionMin, Vector2 contentRegionMax)
        {
            _visible = visible;
            _color = color;
            _highlightAlpha = highlightAlpha;
            _headerMin = headerMin;
            _headerMax = headerMax;
            _contentRegionMin = contentRegionMin;
            _contentRegionMax = contentRegionMax;
            _contentEnd = Vector2.Zero;
            _hasContentEnd = false;
        }

        public void MarkContentEnd()
        {
            if (!_visible)
                return;

            _contentEnd = ImGui.GetCursorScreenPos();
            _hasContentEnd = true;
        }

        public void Dispose()
        {
            if (_highlightAlpha <= 0f)
                return;

            var style = ImGui.GetStyle();
            var rectMin = new Vector2(_contentRegionMin.X, _headerMin.Y) - new Vector2(0f, 2f);
            var rectMax = new Vector2(_contentRegionMax.X, _headerMax.Y) + new Vector2(0f, 2f);

            if (_visible)
            {
                var contentEnd = _hasContentEnd ? _contentEnd : ImGui.GetCursorScreenPos();
                rectMax.Y = Math.Max(rectMax.Y, contentEnd.Y + style.ItemSpacing.Y + 2f);
            }

            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                SeluneHighlightMode.Both,
                borderOnly: false,
                exactSize: true,
                clipToElement: true,
                clipPadding: new Vector2(0f, 4f),
                highlightColorOverride: new Vector4(_color.X, _color.Y, _color.Z, 0.4f),
                highlightAlphaOverride: _highlightAlpha);
        }
    }
}
