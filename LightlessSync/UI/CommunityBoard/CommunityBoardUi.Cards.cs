using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public partial class CommunityBoardUi
{
    private List<LightlessSync.API.Dto.CommunityBoard.PostingDto> _filteredCache = [];

    private void DrawMainColumn(float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurple");

        _filteredCache = FilteredPostings().ToList();

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(14f, 14f) * scale))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.085f, 0.085f, 0.095f, 0.92f)))
        using (ImRaii.PushColor(ImGuiCol.Border, accent with { W = 0.22f }))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
        using (var main = ImRaii.Child("##cboardMain", new Vector2(ImGui.GetContentRegionAvail().X, height), true))
        {
            if (!main) return;

            DrawTopRow();
            ImGuiHelpers.ScaledDummy(6f);
            DrawCardList();
        }
    }

    private void DrawTopRow()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var btnText = "Create posting";
        var btnIcon = FontAwesomeIcon.Plus;

        using (_uiSharedService.GameFont.Push())
            ImGui.TextUnformatted("Recent postings");

        var visibleCount = _filteredCache.Count + (_manager.OwnPosting != null ? 1 : 0);
        ImGui.SameLine();
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.6f))
            ImGui.TextUnformatted($"({visibleCount})");

        var ownPosting = _manager.OwnPosting;

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(14f, 7f) * scale))
        {
            var btnSize = _uiSharedService.GetIconTextButtonSize(btnIcon, btnText);
            ImGui.SameLine();
            ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - btnSize - (4f * scale));

            using (ImRaii.Disabled(ownPosting != null))
            {
                if (_uiSharedService.IconTextButton(btnIcon, btnText))
                {
                    Mediator.Publish(new OpenCreatePostingMessage());
                }
            }
        }

        if (ownPosting != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            UiSharedService.DrawLightlessTooltipText("You can only have one post active");
        }
    }

    private void DrawCardList()
    {
        using var scroll = ImRaii.Child("##cboardCards", Vector2.Zero, false);
        if (!scroll) return;

        var scale = ImGuiHelpers.GlobalScale;
        var own = _manager.OwnPosting;
        if (own != null)
        {
            var tex = GetTexture(own);
            if (PostingCard.Draw($"own_{own.Guid:N}", own, tex, true))
                Mediator.Publish(new OpenPostingDetailMessage(own));
            ImGuiHelpers.ScaledDummy(10f);
        }

        var filtered = _filteredCache;
        if (filtered.Count == 0)
        {
            if (own == null)
                DrawEmptyState();
            return;
        }

        var gap = PostingCard.ColumnGap * scale;
        var avail = ImGui.GetContentRegionAvail().X;
        var colWidth = PostingCard.ColumnWidth(avail);

        for (var i = 0; i < filtered.Count; i++)
        {
            var posting = filtered[i];
            var tex = GetTexture(posting);
            if (PostingCard.Draw(posting.Guid.ToString("N"), posting, tex, false, colWidth))
                Mediator.Publish(new OpenPostingDetailMessage(posting));

            var isLeftColumn = i % 2 == 0;
            var hasRightNeighbor = i + 1 < filtered.Count;
            if (isLeftColumn && hasRightNeighbor)
            {
                ImGui.SameLine(0f, gap);
            }
            else
            {
                ImGuiHelpers.ScaledDummy(4f);
            }
        }
    }

    private void DrawEmptyState()
    {
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.55f))
        {
            ImGui.Spacing();
            ImGui.Spacing();
            var msg = _manager.Postings.Count == 0
                ? "No postings yet. Be the first, hit 'Create posting'."
                : "No postings match these filters.";
            var size = ImGui.CalcTextSize(msg);
            ImGui.SetCursorPosX((ImGui.GetContentRegionAvail().X - size.X) * 0.5f);
            ImGui.TextUnformatted(msg);
        }
    }
}
