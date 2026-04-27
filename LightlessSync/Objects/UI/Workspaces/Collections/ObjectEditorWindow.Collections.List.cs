using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using ImSharp;
using LightlessSync.Objects.Collections;
using System.Numerics;
using static LightlessSync.Objects.UI.Components.ObjectCollectionStatusUi;
using static LightlessSync.Objects.UI.Components.ObjectEditorCard;

namespace LightlessSync.Objects.UI;

internal sealed partial class ObjectEditorWindow
{
    private void DrawObjectCollectionListPanel(IReadOnlyList<ObjectCollectionSnapshot> collections)
    {
        ObjectCollectionSnapshot? selectedCollection = collections
            .FirstOrDefault(collection => string.Equals(collection.Record.CollectionId, _selectedObjectCollectionId, StringComparison.OrdinalIgnoreCase));
        DrawObjectCollectionListHero(collections, selectedCollection);
        DrawObjectCollectionListCard(collections);
        DrawObjectCollectionCreatePopup();
    }

    private void DrawObjectCollectionListHero(
        IReadOnlyList<ObjectCollectionSnapshot> collections,
        ObjectCollectionSnapshot? selectedCollection)
    {
        var accent = ObjectEditorColors.LightlessPurple;
        var actionButtonEdge = ResolveActionIconButtonEdge(FontAwesomeIcon.Swatchbook, FontAwesomeIcon.Trash);
        var actionWidth = ResolveActionStripWidth(actionButtonEdge, 2);

        DrawPanelCard(
            "objectCollectionsListHero",
            ObjectEditorColors.ButtonDefault with { W = 0.30f },
            accent with { W = 0.24f },
            Scaled(8f),
            ResolveObjectListCardPadding(),
            () =>
            {
                DrawCardHeader(
                    "objectCollectionsListHeroHeader",
                    FontAwesomeIcon.Swatchbook,
                    "Collections",
                    BuildObjectCollectionListStatus(collections, selectedCollection),
                    accent,
                    () =>
                    {
                        if (DrawAccentIconButton("objectCollectionCreate", FontAwesomeIcon.Swatchbook, "Create a new collection", ObjectEditorColors.LightlessPurple, actionButtonEdge))
                        {
                            QueueCreateObjectCollectionPopup();
                        }

                        ImGui.SameLine();
                        using (ImRaii.Disabled(selectedCollection is null))
                        {
                            if (DrawAccentIconButton("objectCollectionDelete", FontAwesomeIcon.Trash, "Delete the selected collection", ObjectEditorColors.DimRed, actionButtonEdge))
                            {
                                DeleteSelectedObjectCollection();
                            }
                        }
                    },
                    actionWidth,
                    wrapSubtitle: true);
            });
    }

    private void DrawObjectCollectionListCard(IReadOnlyList<ObjectCollectionSnapshot> collections)
    {
        var padding = ResolveObjectListCardPadding();
        var itemSpacingY = ResolveObjectListItemSpacingY();
        var innerHeight = ResolveObjectListCardInnerHeight(padding, itemSpacingY);

        DrawPanelCard(
            "objectCollectionsListCard",
            ObjectEditorColors.ButtonDefault with { W = 0.24f },
            ObjectEditorColors.LightlessPurple with { W = 0.18f },
            Scaled(8f),
            padding,
            () =>
            {
                if (collections.Count == 0)
                {
                    DrawPlacedObjectsEmptyState("Create a collection to start assigning Penumbra mods to objects.", innerHeight);
                    return;
                }

                using var childBg = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero);
                using var child = ImRaii.Child("##objectCollectionsListScroll", new Vector2(0f, innerHeight), false);
                if (!child)
                {
                    return;
                }

                ImGui.Dummy(new Vector2(0f, itemSpacingY));

                var itemHeight = ResolveObjectListEntryHeight();
                using var zeroItemSpacing = ImRaii.PushStyle(
                    ImGuiStyleVar.ItemSpacing,
                    new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f));
                using var clipper = new Im.ListClipper(collections.Count, itemHeight + itemSpacingY);
                while (clipper.Step())
                {
                    for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; ++index)
                    {
                        DrawObjectCollectionListEntry(collections[index], itemHeight);
                        if (index + 1 < collections.Count)
                        {
                            ImGui.Dummy(new Vector2(0f, itemSpacingY));
                        }
                    }
                }
            });
    }

    private void DrawObjectCollectionListEntry(ObjectCollectionSnapshot collection, float height)
    {
        bool selected = string.Equals(_selectedObjectCollectionId, collection.Record.CollectionId, StringComparison.OrdinalIgnoreCase);
        Vector4 accent = ResolveObjectCollectionAccentColor(collection.ResolveState);
        if (DrawObjectListEntryCard(
            $"objectCollectionEntry:{collection.Record.CollectionId}",
            collection.Record.Name,
            BuildObjectCollectionEntryDetail(collection),
            collection.Record.Entries.Count.ToString(),
            BuildAssignedModsSubtitle(collection.Record.Entries.Count),
            selected,
            accent,
            height))
        {
            _selectedObjectCollectionId = collection.Record.CollectionId;
            LoadObjectCollectionNameDraft(collection);
        }
    }
}
