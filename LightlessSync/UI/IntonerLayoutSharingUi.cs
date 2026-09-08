using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Components;
using LightlessSync.UI.Style;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;
using IntonerApi = global::Intoner.Objects.Api;

namespace LightlessSync.UI;

/// <summary>
/// Initial publication and manual recovery workflow for personal and managed
/// syncshell layouts. Later Intoner revisions publish automatically while the server
/// head still matches the last successful publication.
/// </summary>
internal sealed class IntonerLayoutSharingUi : WindowMediatorSubscriberBase
{
    private sealed record PublicationTargetChoice(
        string Key,
        string Label,
        IntonerLayoutPublicationTargetDto Target,
        IntonerLayoutSummaryDto? CurrentPublication,
        long CurrentPublicationRevision);
    private readonly IntonerLayoutPublisher _publisher;
    private readonly IIntonerIpcAdapter _intoner;
    private readonly IntonerLayoutCatalogService _catalog;
    private readonly IntonerLayoutConfigService _configuration;
    private readonly PairManager _pairManager;
    private readonly ApiController _apiController;
    private readonly IntonerLayoutSnapshotClient _snapshotClient;
    private readonly UiSharedService _uiSharedService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IntonerPublicationEditor _editor;

    private IntonerApi.SavedObjectLayoutsSnapshot? _savedLayouts;
    private IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot>? _completedSavedLayoutsRefresh;
    private IntonerApi.IntonerApiAvailability _intonerAvailability = new(
        IntonerApi.IntonerApiConnectionStatus.Unavailable);
    private string _selectedTargetKey = "personal";
    private bool _confirmUnpublish;
    private bool _disposed;
    private int _savedLayoutsRefreshRequested = 1;
    private int _savedLayoutsRefreshInProgress;

    public IntonerLayoutSharingUi(
        ILogger<IntonerLayoutSharingUi> logger,
        LightlessMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        IntonerLayoutPublisher publisher,
        IIntonerIpcAdapter intoner,
        IntonerLayoutCatalogService catalog,
        IntonerLayoutConfigService configuration,
        PairManager pairManager,
        ApiController apiController,
        IntonerLayoutSnapshotClient snapshotClient,
        UiSharedService uiSharedService,
        DalamudUtilService dalamudUtil)
        : base(
            logger,
            mediator,
            "Shared Intoner Layouts###LightlessIntonerLayoutSharing",
            performanceCollectorService)
    {
        _publisher = publisher;
        _editor = new IntonerPublicationEditor(publisher, configuration, apiController);
        _intoner = intoner;
        _catalog = catalog;
        _configuration = configuration;
        _pairManager = pairManager;
        _apiController = apiController;
        _snapshotClient = snapshotClient;
        _uiSharedService = uiSharedService;
        _dalamudUtil = dalamudUtil;

        SizeConstraints = new()
        {
            MinimumSize = new Vector2(520f, 540f),
            MaximumSize = new Vector2(760f, 900f),
        };
        Flags = ImGuiWindowFlags.NoCollapse;

        _intoner.AvailabilityChanged += OnIntonerAvailabilityChanged;
        _intoner.SavedLayoutsChanged += OnSavedLayoutsChanged;
        Mediator.Subscribe<DisconnectedMessage>(this, _ => _editor.Cancel());
    }

    public override void OnOpen()
    {
        base.OnOpen();
        Interlocked.Exchange(ref _savedLayoutsRefreshRequested, 1);
        _editor.Cancel();
    }

    public override void OnClose()
    {
        _editor.Cancel();
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        ApplyCompletedSavedLayoutsRefresh();
        StartSavedLayoutsRefresh();

        var catalog = _catalog.Current;
        var targets = GetPublicationTargets(catalog);
        var selectedTarget = EnsureSelectedTarget(targets);
        EnsureSelectedLayout(catalog, selectedTarget);

        using var pageChrome = SettingsPageChromeScope.Push();
        using var cards = SettingsCardScope.Push(_uiSharedService.SettingsRowTitleFont);
        using var buttons = SettingsActionButtonScope.Push();
        using var combos = SettingsComboScope.Push();

        DrawIntroduction();
        DrawAvailability(catalog, selectedTarget.Target);

        const string publicationCardTitle = "Server publication";
        var publicationCard = BeginCard(publicationCardTitle);
        DrawTargetPicker(targets, selectedTarget, publicationCard.ContentWidth);
        DrawCurrentPublication(selectedTarget);
        DrawPersonalAudience(catalog, selectedTarget, publicationCard.ContentWidth);
        EndCard(publicationCardTitle, UIColors.Get("LightlessPurple"), publicationCard);

        const string localCardTitle = "Local Intoner layout";
        var localCard = BeginCard(localCardTitle);
        DrawSavedLayoutPicker(localCard.ContentWidth);
        DrawRevisionStatus(selectedTarget);
        DrawDescription(selectedTarget, localCard.ContentWidth);
        DrawActions(catalog, selectedTarget, localCard.ContentWidth);
        EndCard(localCardTitle, UIColors.Get("LightlessPurple"), localCard);

        DrawPreparedConfirmation(selectedTarget);
        DrawOperationMessage();
    }

    private void DrawIntroduction()
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurpleActive")))
            ImGui.TextUnformatted(FontAwesomeIcon.Cubes.ToIconString());
        ImGui.SameLine();
        using (_uiSharedService.SettingsRowTitleFont.Push())
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurpleActive")))
            ImGui.TextUnformatted("Publish an Intoner saved layout through Lightless");
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            UiSharedService.TextWrapped(
                "Once published, edits to the same Intoner layout are published automatically unless overwritten by someone else.");
        ImGuiHelpers.ScaledDummy(8f);
    }

    private void DrawAvailability(IntonerLayoutCatalogSnapshot catalog, IntonerLayoutPublicationTargetDto target)
    {
        List<string> messages = [];
        var serverReason = _snapshotClient.UnavailableReason;
        if (serverReason is not null)
        {
            messages.Add(serverReason);
        }
        else if (!catalog.IsPublicationKnown(target))
        {
            messages.Add("Catalog still refreshing. Publishing paused until the refresh completes.");
        }

        if (!_intonerAvailability.IsAvailable)
        {
            var message = _intonerAvailability.Status switch
            {
                IntonerApi.IntonerApiConnectionStatus.Incompatible =>
                    "The installed Intoner API is incompatible with this Lightless build.",
                IntonerApi.IntonerApiConnectionStatus.Faulted when !string.IsNullOrWhiteSpace(_intonerAvailability.Message) =>
                    _intonerAvailability.Message,
                IntonerApi.IntonerApiConnectionStatus.Unavailable =>
                    "Intoner is not installed, is not running, or is outdated.",
                _ => "Intoner is not currently available.",
            };
            messages.Add(message);
        }

        if (messages.Count == 0)
            return;

        InfoCallout.Draw(messages, ImGuiColors.DalamudYellow);
        ImGuiHelpers.ScaledDummy(2f);
    }

    private void DrawTargetPicker(
        IReadOnlyList<PublicationTargetChoice> targets,
        PublicationTargetChoice selected,
        float contentWidth)
    {
        ImGui.TextUnformatted("Publication owner");
        ImGui.SetNextItemWidth(contentWidth);
        using var disabled = ImRaii.Disabled(_editor.Current.IsRunning);
        using var combo = UiSharedService.BeginCombo("##intonerPublicationOwner", selected.Label);
        if (!combo)
            return;
        foreach (var choice in targets)
        {
            var isSelected = string.Equals(choice.Key, selected.Key, StringComparison.Ordinal);
            if (ImGui.Selectable(choice.Label, isSelected) && !isSelected)
                SelectTarget(choice);
            if (isSelected)
                ImGui.SetItemDefaultFocus();
        }
    }

    private void DrawCurrentPublication(PublicationTargetChoice target)
    {
        ImGuiHelpers.ScaledDummy(6f);
        ImGui.TextUnformatted("Current server publication");
        if (target.CurrentPublication is not { } summary)
        {
            ImGui.TextDisabled(target.CurrentPublicationRevision == 0
                ? "No layout has been published."
                : $"Unpublished (head revision {target.CurrentPublicationRevision}).");
            return;
        }

        ImGui.TextUnformatted($"{summary.Name} · server revision {target.CurrentPublicationRevision}");
        ImGui.TextDisabled(
            $"{summary.ObjectCount:N0} objects · {summary.ResourceCount:N0} mod files · "
            + UiSharedService.ByteToString(summary.TotalResourceBytes));
        var territories = IntonerLayoutUiText.FormatTerritories(
            summary,
            _dalamudUtil.TerritoryData.Value);
        ImGui.TextDisabled(territories.Length > 0
            ? territories
            : $"{summary.LocationCount:N0} locations");
        if (!string.IsNullOrWhiteSpace(summary.Description))
            UiSharedService.TextWrapped(summary.Description);
    }

    private void DrawPersonalAudience(
        IntonerLayoutCatalogSnapshot catalog,
        PublicationTargetChoice target,
        float contentWidth)
    {
        if (target.Target.Kind != IntonerLayoutPublicationTargetKind.Personal)
        {
            return;
        }

        ImGuiHelpers.ScaledDummy(8f);
        ImGui.TextUnformatted("Who can see this publication");
        var audience = catalog.PersonalAudience;
        var canChange = _snapshotClient.UnavailableReason is null && !_editor.Current.IsRunning;
        ImGui.SetNextItemWidth(contentWidth);
        using (ImRaii.Disabled(!canChange))
        using (var combo = UiSharedService.BeginCombo(
                   "##intonerPersonalAudience",
                   PersonalAudienceLabel(audience.Audience)))
        {
            if (combo)
            {
                foreach (var choice in Enum.GetValues<IntonerLayoutPersonalAudience>())
                {
                    var selected = choice == audience.Audience;
                    if (ImGui.Selectable(PersonalAudienceLabel(choice), selected) && !selected)
                    {
                        _ = _editor.UpdateAudienceAsync(new IntonerLayoutPersonalAudienceDto(
                            choice,
                            audience.SelectedPairUIDs.ToList()));
                    }
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
            }
        }

        ImGui.TextDisabled(audience.Audience switch
        {
            IntonerLayoutPersonalAudience.SelectedDirectPairs =>
                "Only the direct pairs selected below can see and subscribe to it.",
            IntonerLayoutPersonalAudience.DirectPairs =>
                "Only people you are directly paired with can see and subscribe to it.",
            IntonerLayoutPersonalAudience.AllPairs =>
                "Everyone you sync with can see it, including people connected through Syncshells.",
            _ => string.Empty,
        });

        if (audience.Audience == IntonerLayoutPersonalAudience.SelectedDirectPairs)
            DrawSelectedPersonalAudience(audience, contentWidth, canChange);
    }

    private void DrawSelectedPersonalAudience(
        IntonerLayoutPersonalAudienceSnapshot audience,
        float contentWidth,
        bool canChange)
    {
        var directPairs = _pairManager.GetDirectPairs()
            .Where(static pair => pair.IndividualPairStatus == IndividualPairStatus.Bidirectional)
            .OrderBy(static pair => pair.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static pair => pair.UserData.UID, StringComparer.Ordinal)
            .ToArray();
        var selectedUids = audience.SelectedPairUIDs.ToHashSet(StringComparer.Ordinal);
        var preview = selectedUids.Count switch
        {
            0 => "Select direct pairs",
            1 => "1 direct pair selected",
            _ => $"{selectedUids.Count:N0} direct pairs selected",
        };

        ImGui.SetNextItemWidth(contentWidth);
        using (ImRaii.Disabled(!canChange || directPairs.Length == 0))
        using (var combo = UiSharedService.BeginCombo("##intonerSelectedPersonalAudience", preview))
        {
            if (combo)
            {
                foreach (var pair in directPairs)
                {
                    var uid = pair.UserData.UID;
                    var selected = selectedUids.Contains(uid);
                    var label = string.Equals(pair.UserData.AliasOrUID, uid, StringComparison.Ordinal)
                        ? uid
                        : $"{pair.UserData.AliasOrUID} ({uid})";
                    using var id = ImRaii.PushId(uid);
                    if (!ImGui.Selectable(label, selected, ImGuiSelectableFlags.DontClosePopups))
                        continue;

                    if (selected)
                        selectedUids.Remove(uid);
                    else
                        selectedUids.Add(uid);
                    _ = _editor.UpdateAudienceAsync(new IntonerLayoutPersonalAudienceDto(
                        audience.Audience,
                        selectedUids.Order(StringComparer.Ordinal).ToList()));
                }
            }
        }

        if (directPairs.Length == 0)
            ImGui.TextDisabled("You have no direct pairs to select.");
    }

    private static string PersonalAudienceLabel(IntonerLayoutPersonalAudience audience)
        => audience switch
        {
            IntonerLayoutPersonalAudience.SelectedDirectPairs => "Selected direct pairs",
            IntonerLayoutPersonalAudience.DirectPairs => "All direct pairs",
            IntonerLayoutPersonalAudience.AllPairs => "Everyone I sync with",
            _ => "Unknown",
        };

    private void DrawSavedLayoutPicker(float contentWidth)
    {
        ImGui.TextUnformatted("Saved layout");
        var layouts = _savedLayouts?.Layouts ?? Array.Empty<IntonerApi.SavedObjectLayoutInfo>();
        var selected = layouts.FirstOrDefault(layout => layout.Id == SelectedLayoutId);
        var preview = selected is null ? "Select a saved layout" : $"{selected.Name} (local revision {selected.Revision})";
        var scale = ImGuiHelpers.GlobalScale;
        var refreshSize = ImGui.GetTextLineHeight() + (10f * scale);
        var refreshStyle = new ActionButtonStyle { Height = refreshSize / scale };
        var comboWidth = MathF.Max(1f, contentWidth - refreshSize - ImGui.GetStyle().ItemSpacing.X);

        ImGui.SetNextItemWidth(comboWidth);
        using (ImRaii.Disabled(_editor.Current.IsRunning || !_intonerAvailability.IsAvailable || layouts.Count == 0))
        {
            using var combo = UiSharedService.BeginCombo("##intonerSavedLayout", preview);
            if (combo)
            {
                foreach (var layout in layouts.OrderBy(static layout => layout.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var isSelected = layout.Id == SelectedLayoutId;
                    if (ImGui.Selectable($"{layout.Name} (revision {layout.Revision})", isSelected) && !isSelected)
                        SelectLayout(layout.Id);
                    if (isSelected)
                        ImGui.SetItemDefaultFocus();
                }
            }
        }

        ImGui.SameLine();
        var accent = SettingsActionButtonScope.AccentOverride
            ?? SettingsPageChromeScope.ResolveAccent(UIColors.Get("LightlessPurpleActive"));
        if (ActionButton.Draw(
                "##refresh-saved-layouts",
                FontAwesomeIcon.Sync,
                string.Empty,
                accent,
                refreshSize,
                center: true,
                styleOverride: refreshStyle))
            Interlocked.Exchange(ref _savedLayoutsRefreshRequested, 1);
        UiSharedService.AttachToolTip("Refresh saved layouts");

        if (layouts.Count == 0 && _intonerAvailability.IsAvailable)
            ImGui.TextDisabled("No Intoner saved layouts are available.");
    }

    private void DrawRevisionStatus(PublicationTargetChoice target)
    {
        var session = _apiController.ConnectionSession;
        if (session is null || SelectedLayoutId == Guid.Empty)
            return;
        var binding = _configuration.GetBinding(
            session.ServiceUri,
            session.Connection.User.UID,
            target.Target);
        var local = _savedLayouts?.Layouts.FirstOrDefault(layout => layout.Id == SelectedLayoutId);
        if (binding is null || local is null)
            return;

        if (binding.LastPublication is not { } accepted)
        {
            ImGui.TextDisabled("Publish once to link this local layout.");
            return;
        }

        var localChanged = accepted.LocalRevision != local.Revision;
        var sameEffectiveContent = target.CurrentPublication is { } current
            && string.Equals(
                current.LayoutRef.SnapshotSha256,
                accepted.SnapshotSha256,
                StringComparison.Ordinal);
        var serverChanged = target.CurrentPublication is null
            || accepted.ServerPublicationRevision != target.CurrentPublicationRevision
            || !sameEffectiveContent;

        var status = (localChanged, serverChanged) switch
        {
            (true, true) => "Local and server revisions both changed; review before replacing the server publication.",
            (true, false) => "The selected local layout changed and will publish automatically.",
            (false, true) when sameEffectiveContent =>
                "The server publication changed elsewhere, but its snapshot matches the last local publication.",
            (false, true) => "The server publication changed elsewhere; publishing will use its current revision.",
            (false, false) when target.CurrentPublication is not null => "The local layout and server publication are up to date.",
            _ => "Publish once to link this local layout to the server publication.",
        };
        ImGui.TextDisabled(status);
    }

    private void DrawDescription(PublicationTargetChoice target, float contentWidth)
    {
        if (target.Target.Kind != IntonerLayoutPublicationTargetKind.Syncshell)
            return;
        ImGuiHelpers.ScaledDummy(8f);
        ImGui.TextUnformatted("Syncshell description");
        var maximum = _apiController.ServerCapabilities.IntonerLayouts.MaxDescriptionCharacters;
        if (maximum <= 0)
        {
            ImGui.TextDisabled("Unavailable until this server supports shared Intoner layouts.");
            return;
        }
        var description = _editor.Current.Draft?.Description ?? string.Empty;
        using (ImRaii.Disabled(_editor.Current.IsRunning))
        {
            if (ImGui.InputTextMultiline(
                "##intonerPublicationDescription",
                ref description,
                maximum,
                new Vector2(contentWidth, 64f * ImGuiHelpers.GlobalScale)))
            {
                _editor.EditDescription(description);
            }
        }
        ImGui.TextDisabled($"{description.Length:N0}/{maximum:N0} characters");
    }

    private void DrawActions(
        IntonerLayoutCatalogSnapshot catalog,
        PublicationTargetChoice target,
        float contentWidth)
    {
        ImGuiHelpers.ScaledDummy(10f);
        var serverReady = _snapshotClient.UnavailableReason is null
            && catalog.IsPublicationKnown(target.Target);
        var canPrepare = serverReady
            && _intonerAvailability.IsAvailable
            && SelectedLayoutId != Guid.Empty
            && !_editor.Current.IsRunning
            && _editor.Current.Preview is null;

        using (ImRaii.Disabled(!canPrepare))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Eye, "Preview publication"))
                _ = _editor.PrepareAsync();
        }

        if (target.CurrentPublication is null || target.CurrentPublicationRevision <= 0)
            return;

        ImGui.SameLine();
        using (ImRaii.Disabled(!serverReady || _editor.Current.IsRunning))
        using (SettingsActionButtonScope.PushAccent(ImGuiColors.DalamudRed))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Unpublish"))
                _confirmUnpublish = true;
        }

        if (!_confirmUnpublish)
            return;
        InfoCallout.Draw(
            [$"Unpublish {target.CurrentPublication.Name}? Any subscribers will unload this layout."],
            ImGuiColors.DalamudYellow,
            contentWidth,
            InfoCalloutStyle.InsideCard);
        using (SettingsActionButtonScope.PushAccent(ImGuiColors.DalamudRed))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Confirm unpublish"))
            {
                _confirmUnpublish = false;
                _ = _editor.UnpublishAsync();
            }
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Keep publication"))
            _confirmUnpublish = false;
    }

    private void DrawPreparedConfirmation(PublicationTargetChoice target)
    {
        var prepared = _editor.Current.Preview;
        if (prepared is null)
            return;

        const string cardTitle = "Publication preview";
        var card = BeginCard(cardTitle);
        InfoCallout.Draw(
            ["For your review, this layout contains:"],
            UIColors.Get("LightlessYellow"),
            card.ContentWidth,
            InfoCalloutStyle.InsideCard);
        ImGui.TextUnformatted(prepared.Name);
        ImGui.BulletText($"Objects: {prepared.ObjectCount:N0}");
        ImGui.BulletText($"Mod files: {prepared.ResourceCount:N0}");
        ImGui.BulletText($"Total mod-file size: {UiSharedService.ByteToString(prepared.TotalResourceBytes)}");
        var authoredLocations = IntonerLayoutUiText.FormatAuthoredLocations(
            prepared.AuthoredLocations,
            _dalamudUtil.TerritoryData.Value,
            maximumLocations: 20);
        ImGui.Bullet();
        ImGui.SameLine();
        UiSharedService.TextWrapped(authoredLocations.Length == 0
            ? "Authored locations: 0"
            : $"Authored locations: {authoredLocations}");

        foreach (var diagnostic in prepared.BuildDiagnostics)
        {
            var color = diagnostic.Severity == IntonerApi.TemporarySourceBuildDiagnosticSeverity.Error
                ? ImGuiColors.DalamudRed
                : ImGuiColors.DalamudYellow;
            UiSharedService.ColorTextWrapped(diagnostic.Message, color);
        }

        var overwritesCurrent = target.CurrentPublication is not null;
        using (ImRaii.Disabled(_editor.Current.IsRunning
            || (overwritesCurrent && !UiSharedService.CtrlPressed())))
        using (SettingsActionButtonScope.PushAccent(
                   overwritesCurrent ? ImGuiColors.DalamudRed : UIColors.Get("LightlessGreen")))
        {
            if (_uiSharedService.IconTextButton(
                    FontAwesomeIcon.Check,
                    overwritesCurrent ? "Overwrite publication" : "Publish this revision"))
                _ = _editor.PublishAsync();
        }
        if (overwritesCurrent)
            UiSharedService.AttachToolTip("Hold CTRL and click to replace the current publication.");

        ImGui.SameLine();
        using (ImRaii.Disabled(_editor.Current.IsRunning))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Discard preview"))
                _editor.DiscardPreview();
        }
        EndCard(cardTitle, UIColors.Get("LightlessYellow"), card);
    }

    private void DrawOperationMessage()
    {
        var state = _editor.Current;
        var message = state.Message;
        var failed = state.Failed;
        var running = state.IsRunning;

        if (!running && message.Length == 0)
            return;

        var displayMessage = message.Length > 0 ? message : "Working...";
        var accent = running
            ? UIColors.Get("LightlessPurpleActive")
            : failed
                ? ImGuiColors.DalamudRed
                : UIColors.Get("LightlessGreenDefault");
        InfoCallout.Draw([displayMessage], accent);
    }

    private readonly record struct CardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float ContentWidth);

    private static CardLayout BeginCard(string title)
    {
        var style = new SettingsCardStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var inset = style.ContentInsetX * scale;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        ImGui.Indent(inset);
        return new CardLayout(style, min, width, MathF.Max(1f, width - (inset * 2f)));
    }

    private static void EndCard(string title, Vector4 accent, in CardLayout layout)
    {
        ImGui.Unindent(layout.Style.ContentInsetX * ImGuiHelpers.GlobalScale);
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * ImGuiHelpers.GlobalScale));
        var max = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, max, layout.Style);
        ImGuiHelpers.ScaledDummy(layout.Style.CardGap);
    }

    private IReadOnlyList<PublicationTargetChoice> GetPublicationTargets(
        IntonerLayoutCatalogSnapshot catalog)
    {
        List<PublicationTargetChoice> choices =
        [
            new(
                "personal",
                "Personal publication",
                new IntonerLayoutPublicationTargetDto(IntonerLayoutPublicationTargetKind.Personal),
                catalog.LastKnownOwnPersonalPublication,
                catalog.LastKnownOwnPersonalPublicationRevision),
        ];

        foreach (var group in _pairManager.GetManagedGroups(_apiController.UID)
                     .OrderBy(static group => group.AliasOrGID, StringComparer.OrdinalIgnoreCase))
        {
            var key = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, group.GID);
            catalog.LastKnownEntries.TryGetValue(key, out var entry);
            choices.Add(new PublicationTargetChoice(
                $"shell:{group.GID}",
                $"Syncshell: {group.AliasOrGID}",
                new IntonerLayoutPublicationTargetDto(
                    IntonerLayoutPublicationTargetKind.Syncshell,
                    group.GID),
                entry?.Summary,
                entry?.PublicationRevision ?? 0));
        }
        return choices;
    }

    private PublicationTargetChoice EnsureSelectedTarget(IReadOnlyList<PublicationTargetChoice> choices)
    {
        var selected = choices.FirstOrDefault(choice =>
            string.Equals(choice.Key, _selectedTargetKey, StringComparison.Ordinal));
        if (selected is not null)
            return selected;
        _selectedTargetKey = choices[0].Key;
        return choices[0];
    }

    private void SelectTarget(PublicationTargetChoice choice)
    {
        _selectedTargetKey = choice.Key;
        EnsureSelectedLayout(_catalog.Current, choice);
    }

    private Guid SelectedLayoutId => _editor.Current.Draft?.LayoutId ?? Guid.Empty;

    private void EnsureSelectedLayout(
        IntonerLayoutCatalogSnapshot catalog,
        PublicationTargetChoice target)
    {
        var session = _apiController.ConnectionSession;
        if (session is not null && !Equals(
                catalog.Scope,
                IntonerLayoutCatalogScope.ForSession(session.ServiceUri, session.Connection.User.UID)))
        {
            session = null;
        }

        var previous = _editor.Current.Draft;
        _editor.Observe(session, target.Target, target.CurrentPublicationRevision,
            target.CurrentPublication?.Description,
            _savedLayouts?.Layouts ?? Array.Empty<IntonerApi.SavedObjectLayoutInfo>());
        if (!ReferenceEquals(previous?.Session, session) || previous?.Target != target.Target)
            _confirmUnpublish = false;
    }

    private void SelectLayout(Guid layoutId)
    {
        _confirmUnpublish = false;
        _editor.SelectLayout(layoutId);
    }

    private void StartSavedLayoutsRefresh()
    {
        if (Volatile.Read(ref _savedLayoutsRefreshRequested) == 0
            || Interlocked.CompareExchange(ref _savedLayoutsRefreshInProgress, 1, 0) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _savedLayoutsRefreshRequested, 0) == 0)
        {
            Volatile.Write(ref _savedLayoutsRefreshInProgress, 0);
            return;
        }

        _ = RefreshSavedLayoutsAsync();
    }

    private async Task RefreshSavedLayoutsAsync()
    {
        try
        {
            var result = await Task.Run(_publisher.GetSavedLayouts).ConfigureAwait(false);
            if (!Volatile.Read(ref _disposed))
                Interlocked.Exchange(ref _completedSavedLayoutsRefresh, result);
        }
        catch (Exception exception)
        {
            if (!Volatile.Read(ref _disposed))
                _logger.LogWarning(exception, "Could not refresh Intoner saved layouts");
        }
        finally
        {
            Volatile.Write(ref _savedLayoutsRefreshInProgress, 0);
        }
    }

    private void ApplyCompletedSavedLayoutsRefresh()
    {
        var result = Interlocked.Exchange(ref _completedSavedLayoutsRefresh, null);
        if (result is null)
            return;

        _intonerAvailability = result.Availability;
        _savedLayouts = result.IsSuccess ? result.Value : null;

        var catalog = _catalog.Current;
        var targets = GetPublicationTargets(catalog);
        var target = EnsureSelectedTarget(targets);
        EnsureSelectedLayout(catalog, target);
    }

    private void OnIntonerAvailabilityChanged(IntonerApi.IntonerApiAvailability availability)
    {
        _intonerAvailability = availability;
        Interlocked.Exchange(ref _savedLayoutsRefreshRequested, 1);
    }

    private void OnSavedLayoutsChanged(IntonerApi.SavedObjectLayoutsChanged _)
    {
        Interlocked.Exchange(ref _savedLayoutsRefreshRequested, 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _intoner.AvailabilityChanged -= OnIntonerAvailabilityChanged;
            _intoner.SavedLayoutsChanged -= OnSavedLayoutsChanged;
            _editor.Dispose();
        }
        base.Dispose(disposing);
    }
}
