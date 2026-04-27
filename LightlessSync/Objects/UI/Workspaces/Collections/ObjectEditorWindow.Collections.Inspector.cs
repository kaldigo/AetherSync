using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Objects.Collections;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.UI.Components;
using System.Numerics;
using static LightlessSync.Objects.UI.Components.ObjectCollectionStatusUi;
using static LightlessSync.Objects.UI.Components.ObjectEditorCard;

namespace LightlessSync.Objects.UI;

internal sealed partial class ObjectEditorWindow
{
    private void DrawObjectCollectionInspectorPanel(IReadOnlyList<ObjectCollectionSnapshot> collections)
    {
        if (!TryResolveSelectedObjectCollection(collections, out ObjectCollectionSnapshot selectedCollection))
        {
            DrawUtilityWorkspaceHero(
                "objectCollectionsInspectorHero",
                FontAwesomeIcon.Cubes,
                "Collection Editor",
                "select or create a collection to edit assigned Penumbra mods");
            DrawUtilityWorkspacePlaceholderCard("objectCollectionsInspectorPlaceholder", "Select a collection to edit.");
            return;
        }

        IReadOnlyList<ObjectSnapshot> selectedSnapshots = ResolveSelectedPersistedSnapshots();
        IReadOnlyList<ObjectSnapshot> assignedSnapshots = _sceneView.GetPlacedObjectSnapshots()
            .Where(snapshot => string.Equals(snapshot.CollectionId, selectedCollection.Record.CollectionId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        DrawObjectCollectionInspectorHero(selectedCollection, selectedSnapshots, assignedSnapshots.Count);
        DrawObjectCollectionIdentitySection(selectedCollection, assignedSnapshots.Count);

        var modsSectionHeight = ResolveRemainingRegionHeight(Scaled(160f), Scaled(4f));
        DrawObjectCollectionModsSection(selectedCollection, modsSectionHeight);
    }

    private void DrawObjectCollectionInspectorHero(
        ObjectCollectionSnapshot collection,
        IReadOnlyList<ObjectSnapshot> selectedSnapshots,
        int assignedObjectCount)
    {
        Vector4 accent = ResolveObjectCollectionAccentColor(collection.ResolveState);
        var actionButtonEdge = ResolveActionIconButtonEdge(FontAwesomeIcon.Redo, FontAwesomeIcon.Save, FontAwesomeIcon.Ban);
        var actionWidth = ResolveActionStripWidth(actionButtonEdge, 3);
        bool canApplyToSelected = HasObjectCollectionAssignmentChange(selectedSnapshots, collection.Record.CollectionId);
        bool canClearSelected = HasAnyObjectCollectionAssignment(selectedSnapshots);

        DrawPanelCard(
            "objectCollectionsInspectorHero",
            ObjectEditorColors.ButtonDefault with { W = 0.30f },
            accent with { W = 0.24f },
            Scaled(8f),
            ResolveObjectListCardPadding(),
            () =>
            {
                DrawCardHeader(
                    "objectCollectionsInspectorHeroHeader",
                    FontAwesomeIcon.Cubes,
                    collection.Record.Name,
                    BuildObjectCollectionInspectorStatus(collection, assignedObjectCount),
                    accent,
                    () =>
                    {
                        if (DrawAccentIconButton("objectCollectionRecompile", FontAwesomeIcon.Redo, "Reresolve this collection", ObjectEditorColors.LightlessBlue, actionButtonEdge))
                        {
                            RecompileObjectCollection(collection);
                        }

                        ImGui.SameLine();
                        using (ImRaii.Disabled(!canApplyToSelected))
                        {
                            if (DrawAccentIconButton("objectCollectionApplySelected", FontAwesomeIcon.Save, "Apply this collection to selected objects", ObjectEditorColors.LightlessGreen, actionButtonEdge))
                            {
                                ApplyObjectCollectionToSelectedObjects(collection.Record.CollectionId, selectedSnapshots);
                            }
                        }

                        ImGui.SameLine();
                        using (ImRaii.Disabled(!canClearSelected))
                        {
                            if (DrawAccentIconButton("objectCollectionClearSelected", FontAwesomeIcon.Ban, "Clear the selected objects collection assignment", ObjectEditorColors.LightlessYellow, actionButtonEdge))
                            {
                                ApplyObjectCollectionToSelectedObjects(string.Empty, selectedSnapshots);
                            }
                        }
                    },
                    actionWidth,
                    alignTitleToFramePadding: true,
                    drawAfterTitle: () =>
                    {
                        ObjectCollectionHeaderStatus? headerStatus = BuildObjectCollectionHeaderStatus(collection, assignedObjectCount);
                        if (headerStatus is null)
                        {
                            return;
                        }

                        ImGui.SameLine(0f, Scaled(8f));
                        bool noteHovered = DrawObjectCollectionHeaderNote(
                            "objectCollectionsInspectorHeroNote",
                            headerStatus.IssueText,
                            accent);
                        if (noteHovered)
                        {
                            DrawObjectCollectionStatusTooltip(headerStatus, accent);
                        }
                    });
            });
    }

    private void DrawObjectCollectionIdentitySection(
        ObjectCollectionSnapshot collection,
        int assignedObjectCount)
    {
        DrawPanelCard(
            "objectCollectionsIdentitySection",
            ObjectEditorColors.ButtonDefault with { W = 0.20f },
            ObjectEditorColors.LightlessPurple with { W = 0.14f },
            Scaled(6f),
            ScaledVector(8f, 6f),
            () =>
            {
                DrawCardHeader(
                    "objectCollectionsIdentityHeader",
                    FontAwesomeIcon.Cubes,
                    "Collection Details",
                    "Edit the collection name and review resolved runtime state.",
                    ObjectEditorColors.LightlessPurple,
                    wrapSubtitle: true);

                ImGuiHelpers.ScaledDummy(4f);

                using var settingsTable = CompactSettingsTable("objectCollectionIdentity");
                if (!settingsTable)
                {
                    return;
                }

                DrawCompactSettingsLabelCell("Name");
                bool nameSubmitted = ImGui.InputTextWithHint(
                    "##objectCollectionNameDraft",
                    "collection name",
                    ref _objectCollectionNameDraft,
                    ObjectCollectionNameMaxLength,
                    ImGuiInputTextFlags.EnterReturnsTrue);
                if (nameSubmitted || ImGui.IsItemDeactivatedAfterEdit())
                {
                    CommitObjectCollectionName(collection);
                }

                DrawStateRow("State", ResolveObjectCollectionStateLabel(collection.ResolveState));
                DrawStateRow("Assigned Objects", assignedObjectCount.ToString());
                DrawStateRow("Assigned Mods", collection.Record.Entries.Count.ToString());
                DrawStateRow("Redirects", collection.RedirectCount.ToString());
                DrawStateRow("Collection Id", collection.Record.CollectionId);
            });
    }

}
