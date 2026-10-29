using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Globalization;

namespace LightlessSync.UI;

internal sealed class AnimationValidationExplorerWindow : WindowMediatorSubscriberBase
{
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(1.1);

    private readonly PairUiService _pairUiService;
    private readonly LightlessConfigService _configService;
    private string? _selectedPairUid;
    private float _splitRatio = 0.45f;
    private DateTime _lastAutoRefreshUtc = DateTime.MinValue;

    public AnimationValidationExplorerWindow(
        ILogger<AnimationValidationExplorerWindow> logger,
        LightlessMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        PairUiService pairUiService,
        LightlessConfigService configService)
        : base(logger, mediator, "Animation Validation Explorer", performanceCollectorService)
    {
        _pairUiService = pairUiService;
        _configService = configService;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(800, 400),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    protected override void DrawInternal()
    {
        DrawConfigBanner();
        ImGui.Separator();

        var snapshot = _pairUiService.GetSnapshot();
        var visiblePairs = snapshot.PairsByUid.Values
            .Where(p => p.IsVisible)
            .ToList();

        // Auto-refresh when the window is open
        var now = DateTime.UtcNow;
        if (visiblePairs.Count > 0 && now - _lastAutoRefreshUtc >= AutoRefreshInterval)
        {
            _lastAutoRefreshUtc = now;
            foreach (var p in visiblePairs)
            {
                p.RefreshRenderedSkeletonSnapshot();
            }
        }

        if (visiblePairs.Count > 0 && ImGui.SmallButton("Refresh All Rendered Skeletons"))
        {
            foreach (var p in visiblePairs)
            {
                p.RefreshRenderedSkeletonSnapshot();
            }
        }

        if (visiblePairs.Count == 0)
        {
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "No visible pairs.");
            return;
        }

        // Find selected pair's snapshot
        AnimationValidationSnapshot? selectedSnapshot = null;
        string? selectedName = null;
        Pair? selectedPair = null;
        if (_selectedPairUid != null)
        {
            selectedPair = visiblePairs.FirstOrDefault(p => string.Equals(p.UserData.UID, _selectedPairUid, StringComparison.Ordinal));
            if (selectedPair != null)
            {
                selectedSnapshot = selectedPair.LastAnimationValidationSnapshot;
                selectedName = selectedPair.UserData.AliasOrUID;
            }
            else
            {
                _selectedPairUid = null; // pair no longer visible
            }
        }

        if (selectedSnapshot == null)
        {
            DrawSummaryTable(visiblePairs, 0f);
            return;
        }

        // Split layout: summary table on top, detail panel below, with draggable splitter
        var availHeight = ImGui.GetContentRegionAvail().Y;
        const float splitterHeight = 6f;
        var tableHeight = availHeight * _splitRatio;

        // Top: summary table
        DrawSummaryTable(visiblePairs, tableHeight);

        // Draggable splitter
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.3f, 0.3f, 0.3f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.5f, 0.5f, 0.5f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.6f, 0.6f, 0.6f, 1f));
        ImGui.Button("##splitter", new Vector2(-1, splitterHeight));
        ImGui.PopStyleColor(3);
        if (ImGui.IsItemActive())
        {
            var delta = ImGui.GetIO().MouseDelta.Y;
            if (delta != 0)
            {
                _splitRatio = Math.Clamp(_splitRatio + delta / availHeight, 0.15f, 0.85f);
            }
        }

        // Detail header
        ImGui.TextColored(new Vector4(0.47f, 0.67f, 1f, 1f), $"Detail: {selectedName}");
        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.4f, 0.4f, 0.4f, 1f), $"({_selectedPairUid})");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy UID"))
        {
            ImGui.SetClipboardText(_selectedPairUid ?? "");
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh Rendered Skeleton"))
        {
            selectedPair?.RefreshRenderedSkeletonSnapshot();
        }
        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.4f, 0.4f, 0.4f, 1f),
            $"(captured {(DateTime.UtcNow - selectedSnapshot.CapturedAtUtc).TotalSeconds:F0}s ago)");
        ImGui.Separator();

        // Bottom: detail panel in scrolling child
        {
            using var child = ImRaii.Child("##detailPanel", new Vector2(-1, -1), false, ImGuiWindowFlags.HorizontalScrollbar);
            if (child)
            {
                DrawBodySkeletonComparison(selectedSnapshot);
                ImGui.Spacing();
                DrawRenderedPartials(selectedSnapshot);
                ImGui.Spacing();
                DrawBlockedAnimations(selectedSnapshot, _selectedPairUid ?? "");
                ImGui.Spacing();
                DrawPapBoneIndexSummary(selectedSnapshot);
            }
        }
    }

    private void DrawConfigBanner()
    {
        var config = _configService.Current;
        ImGui.TextColored(new Vector4(0.6f, 0.6f, 0.6f, 1f), "Mode:");
        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.47f, 0.67f, 1f, 1f), config.AnimationValidationModeV2.ToString());
    }

    private void DrawSummaryTable(List<Pair> visiblePairs, float tableHeight)
    {
        var size = tableHeight > 0 ? new Vector2(-1, tableHeight) : new Vector2(-1, -1);
        using var table = ImRaii.Table("##animValidationTable", 7,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp
            | ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX,
            size);
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 20f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Pair", ImGuiTableColumnFlags.WidthFixed, 120f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Rendered", ImGuiTableColumnFlags.WidthFixed, 200f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Data");
        ImGui.TableSetupColumn("Match?", ImGuiTableColumnFlags.WidthFixed, 90f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Blocked", ImGuiTableColumnFlags.WidthFixed, 60f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Total PAPs", ImGuiTableColumnFlags.WidthFixed, 70f * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();

        foreach (var pair in visiblePairs)
        {
            var animSnapshot = pair.LastAnimationValidationSnapshot;
            var uid = pair.UserData.UID;
            var isSelected = string.Equals(uid, _selectedPairUid, StringComparison.Ordinal);

            DrawPairRow(pair, animSnapshot, uid, isSelected);
        }
    }

    private void DrawPairRow(Pair pair, AnimationValidationSnapshot? snap, string uid, bool isSelected)
    {
        ImGui.TableNextRow();

        // Highlight rows with skeleton mismatch
        if (snap != null && !SkeletonsMatch(snap))
        {
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.ColorConvertFloat4ToU32(new Vector4(0.3f, 0.1f, 0.1f, 1f)));
        }

        // Selection indicator
        ImGui.TableNextColumn();
        if (snap != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, isSelected
                ? new Vector4(0.47f, 0.67f, 1f, 1f)
                : new Vector4(0.5f, 0.5f, 0.5f, 1f));
            if (ImGui.Selectable((isSelected ? "\u25b8##sel_" : " ##sel_") + uid, isSelected, ImGuiSelectableFlags.SpanAllColumns))
            {
                _selectedPairUid = isSelected ? null : uid;
            }
            ImGui.PopStyleColor();
        }

        // Pair ident
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(pair.UserData.AliasOrUID);

        if (snap == null)
        {
            ImGui.TableNextColumn();
            ImGui.TextColored(new Vector4(0.35f, 0.35f, 0.35f, 1f), "?");
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            return;
        }

        // Rendered body skeleton
        ImGui.TableNextColumn();
        DrawBodyBoneCountSummary(GetRenderedBodyBoneCount(snap), GetRenderedBodyBucket(snap));

        // Pair data body skeleton
        ImGui.TableNextColumn();
        DrawBodyBoneCountSummary(snap.PairDataBodyBoneCount, snap.PairDataBodyBucket);

        // Skel Match?
        ImGui.TableNextColumn();
        if (SkeletonsMatch(snap))
        {
            ImGui.TextColored(new Vector4(0.5f, 1f, 0.5f, 1f), "\u2713");
        }
        else
        {
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), "\u2717");
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 0.7f), "mismatch");
        }

        // Blocked
        ImGui.TableNextColumn();
        var blockedCount = snap.BlockedPaps.Count;
        ImGui.TextColored(blockedCount > 0
            ? new Vector4(1f, 0.5f, 0.5f, 1f)
            : new Vector4(0.5f, 1f, 0.5f, 1f), blockedCount.ToString(CultureInfo.InvariantCulture));

        // Total PAPs
        ImGui.TableNextColumn();
        ImGui.TextColored(new Vector4(0.67f, 0.67f, 0.67f, 1f), snap.ValidatedPaps.Count.ToString());
    }

    // Known-good base body bone counts for current skeleton mod versions.
    // Anything not in this set gets highlighted as potentially outdated.
    private static readonly HashSet<int> KnownGoodBoneCounts =
    [
        // Vanilla
        101, // No tail
        106, // With tail
        // IVCS 2.3+
        168,
        // YAS / YAB (current + updated w/ SE bone)
        172, 173,
        // Skelomae (base body)
        243,
        // Nofflebones v1.4
        450, // Standalone NFLB
        455, // NFLB + YAS
    ];

    private static int? GetRenderedBodyBoneCount(AnimationValidationSnapshot snap)
    {
        var body = snap.RenderedPartials.FirstOrDefault(p => p.PartialIndex == 0);
        if (body.Equals(default(RenderedPartialSkeleton))) return null;
        var count = body.HavokBoneCount > 0 ? body.HavokBoneCount : body.HandleBoneCount;
        return count > 0 ? count : null;
    }

    private static string? GetRenderedBodyBucket(AnimationValidationSnapshot snap)
    {
        var body = snap.RenderedPartials.FirstOrDefault(p => p.PartialIndex == 0);
        return body.Equals(default(RenderedPartialSkeleton)) ? null : body.BucketKey;
    }

    private static void DrawBodyBoneCountSummary(int? boneCount, string? bucket)
    {
        if (boneCount == null || bucket == null)
        {
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "\u2014");
            return;
        }

        var text = $"{bucket} ({boneCount})";
        if (!KnownGoodBoneCounts.Contains(boneCount.Value))
        {
            ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), text);
            if (ImGui.IsItemHovered())
                UiSharedService.DrawLightlessTooltipText($"Unrecognized bone count (possibly outdated skeleton mod):\n{bucket}: {boneCount} bones");
        }
        else
        {
            ImGui.TextUnformatted(text);
        }
    }

    private static void DrawBodySkeletonComparison(AnimationValidationSnapshot snap)
    {
        ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), "Body Skeleton Comparison");

        var renderedCount = GetRenderedBodyBoneCount(snap);
        var renderedBucket = GetRenderedBodyBucket(snap);
        var dataCount = snap.PairDataBodyBoneCount;
        var dataBucket = snap.PairDataBodyBucket;

        using var subTable = ImRaii.Table("##skelComparison", 3,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!subTable) return;

        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Bucket", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Bones", ImGuiTableColumnFlags.WidthFixed, 80f * ImGuiHelpers.GlobalScale);
        ImGui.TableHeadersRow();

        // Rendered row
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted("Rendered");
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(renderedBucket ?? "\u2014");
        ImGui.TableNextColumn();
        if (renderedCount != null)
            ImGui.TextUnformatted(renderedCount.Value.ToString());
        else
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "\u2014");

        // Pair data row
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted("Pair Data");
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(dataBucket ?? "\u2014");
        ImGui.TableNextColumn();
        if (dataCount is >= 0)
            ImGui.TextUnformatted(dataCount.Value.ToString());
        else if (dataCount != null)
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "?");
        else
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "\u2014");

        // Status row
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted("Status");
        ImGui.TableNextColumn();
        ImGui.TableNextColumn();
        if (renderedCount != null && dataCount is >= 0 && renderedCount == dataCount)
            ImGui.TextColored(new Vector4(0.5f, 1f, 0.5f, 1f), "Match");
        else if (renderedCount != null && dataCount is >= 0 && renderedCount != dataCount)
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), "Mismatch");
        else
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "\u2014");
    }

    private static void DrawRenderedPartials(AnimationValidationSnapshot snap)
    {
        var partials = snap.RenderedPartials;
        ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f),
            $"Rendered Partial Skeletons ({partials.Count})");

        if (partials.Count == 0)
        {
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "  No partial skeleton data available.");
            return;
        }

        using var subTable = ImRaii.Table("##renderedPartials", 4,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!subTable) return;

        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 25f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Bucket", ImGuiTableColumnFlags.WidthFixed, 60f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Bones", ImGuiTableColumnFlags.WidthFixed, 55f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Resource File");
        ImGui.TableHeadersRow();

        foreach (var partial in partials)
        {
            ImGui.TableNextRow();

            // #
            ImGui.TableNextColumn();
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), partial.PartialIndex.ToString());

            // Bucket
            ImGui.TableNextColumn();
            if (partial.HandleIsNull && string.IsNullOrEmpty(partial.BucketKey))
                ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "?");
            else
                ImGui.TextUnformatted(partial.BucketKey);

            // Bones (effective count)
            ImGui.TableNextColumn();
            var boneCount = partial.HavokBoneCount > 0 ? partial.HavokBoneCount : partial.HandleBoneCount;
            if (boneCount > 0)
                ImGui.TextUnformatted(boneCount.ToString());
            else
                ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "\u2014");

            // Resource file
            ImGui.TableNextColumn();
            if (partial.HandleIsNull)
                ImGui.TextColored(new Vector4(0.4f, 0.4f, 0.4f, 1f), "<null handle>");
            else
                ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), partial.RawFilename);
        }
    }

    private static void DrawBlockedAnimations(AnimationValidationSnapshot snap, string pairUid)
    {
        var blocked = snap.BlockedPaps;
        ImGui.TextColored(blocked.Count > 0
            ? new Vector4(1f, 0.5f, 0.5f, 1f)
            : new Vector4(0.8f, 0.8f, 0.8f, 1f),
            $"Blocked Animations ({blocked.Count})");

        if (blocked.Count == 0)
            return;

        using var subTable = ImRaii.Table($"##blockedAnims_{pairUid}", 3,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Borders);
        if (!subTable) return;

        ImGui.TableSetupColumn("Hash", ImGuiTableColumnFlags.WidthFixed, 100f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Game Paths");
        ImGui.TableSetupColumn("Reason");
        ImGui.TableHeadersRow();

        foreach (var entry in blocked)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), TruncateHash(entry.Hash));
            if (ImGui.IsItemHovered())
            {
                UiSharedService.DrawLightlessTooltipText(entry.Hash);
            }

            ImGui.TableNextColumn();
            var pathsText = string.Join("\n", entry.GamePaths);
            ImGui.TextWrapped(pathsText);

            ImGui.TableNextColumn();
            ImGui.TextWrapped(entry.Reason);
        }
    }

    private static void DrawPapBoneIndexSummary(AnimationValidationSnapshot snap)
    {
        var validated = snap.ValidatedPaps;
        var passed = validated.Count(v => !v.WasBlocked);
        var blocked = validated.Count(v => v.WasBlocked);

        ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), "PAP Bone Index Summary");
        ImGui.SameLine();

        var summaryParts = new List<string> { $"{validated.Count} validated" };
        if (passed > 0) summaryParts.Add($"{passed} passed");
        if (blocked > 0) summaryParts.Add($"{blocked} blocked");

        // Aggregate bone index ranges across all PAPs
        var bucketRanges = new Dictionary<string, (ushort Min, ushort Max)>(StringComparer.OrdinalIgnoreCase);
        foreach (var pap in validated)
        {
            foreach (var (bucket, info) in pap.BoneIndexInfo)
            {
                if (bucketRanges.TryGetValue(bucket, out var existing))
                {
                    bucketRanges[bucket] = (
                        Math.Min(existing.Min, info.MinIdx),
                        Math.Max(existing.Max, info.MaxIdx));
                }
                else
                {
                    bucketRanges[bucket] = (info.MinIdx, info.MaxIdx);
                }
            }
        }

        var rangeStr = string.Join(", ", bucketRanges
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}: {kv.Value.Min}\u2013{kv.Value.Max}"));

        if (!string.IsNullOrEmpty(rangeStr))
            summaryParts.Add($"Bone indices: {rangeStr}");

        ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), string.Join(" | ", summaryParts));
    }

    private static bool SkeletonsMatch(AnimationValidationSnapshot snap)
    {
        var renderedCount = GetRenderedBodyBoneCount(snap);
        if (renderedCount == null) return true;

        var dataCount = snap.PairDataBodyBoneCount;
        if (dataCount is not >= 0) return true;

        var renderedBucket = GetRenderedBodyBucket(snap);
        if (!string.Equals(renderedBucket, snap.PairDataBodyBucket, StringComparison.OrdinalIgnoreCase))
            return true; // different buckets (e.g. race-swap), not comparable

        return renderedCount == dataCount;
    }

    private static string TruncateHash(string hash)
        => hash.Length > 10 ? hash[..10] + "\u2026" : hash;
}
