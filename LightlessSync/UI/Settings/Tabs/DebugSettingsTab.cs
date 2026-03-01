using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lifestream.Enums;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Models;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class DebugSettingsTab
{
    private readonly SettingsContext _ctx;

    private string _pairDebugFilter = string.Empty;
    private bool _pairDebugVisibleOnly = true;
    private bool _pairDiagnosticsEnabled;
    private string? _selectedPairDebugUid;
    private DateTime _nextTrackingUiStatsAt = DateTime.MinValue;
    private ActorObjectService.TrackingStats _trackingUiStats = default;
    private PairUiStats _pairUiStats = default;

    private static readonly JsonSerializerOptions DebugJsonOptions = new() { WriteIndented = true };

    public DebugSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    public void Draw(ref string lastTab)
    {
        lastTab = "Debug";

        _ctx.UiShared.UnderlinedBigText("Debug", UIColors.Get("LightlessYellow"));
        ImGuiHelpers.ScaledDummy(10);

#if DEBUG
        DrawDebugOnlySection();
#endif

        _ctx.UiShared.DrawCombo("Log Level", Enum.GetValues<LogLevel>(), (l) => l.ToString(), (l) =>
        {
            _ctx.ConfigService.Current.LogLevel = l;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.LogLevel);

        bool logPerformance = _ctx.ConfigService.Current.LogPerformance;
        if (ImGui.Checkbox("Log Performance Counters", ref logPerformance))
        {
            _ctx.ConfigService.Current.LogPerformance = logPerformance;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "Enabling this can incur a (slight) performance impact. Enabling this for extended periods of time is not recommended.");

        using (ImRaii.Disabled(!logPerformance))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.StickyNote, "Print Performance Stats to /xllog"))
            {
                _ctx.PerformanceCollector.PrintPerformanceStats();
            }

            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.StickyNote, "Print Performance Stats (last 60s) to /xllog"))
            {
                _ctx.PerformanceCollector.PrintPerformanceStats(60);
            }

            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Performance Stats to Clipboard"))
            {
                ImGui.SetClipboardText(_ctx.PerformanceCollector.GetPerformanceStatsText());
            }

            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Performance Stats (last 60s) to Clipboard"))
            {
                ImGui.SetClipboardText(_ctx.PerformanceCollector.GetPerformanceStatsText(60));
            }

            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ChartLine, "Open Performance Graph"))
            {
                _ctx.Mediator.Publish(new UiToggleMessage(typeof(PerformanceGraphUi)));
            }
        }

        bool stopWhining = _ctx.ConfigService.Current.DebugStopWhining;
        if (ImGui.Checkbox("Do not notify for modified game files or enabled LOD", ref stopWhining))
        {
            _ctx.ConfigService.Current.DebugStopWhining = stopWhining;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "Having modified game files will still mark your logs with UNSUPPORTED and you will not receive support, message shown or not." +
            UiSharedService.TooltipSeparator
            + "Keeping LOD enabled can lead to more crashes. Use at your own risk.");

        DrawTrackingStatsPanel();

        ImGuiHelpers.ScaledDummy(10f);
        if (ImGui.CollapsingHeader("Shard Health", ImGuiTreeNodeFlags.CollapsingHeader))
        {
            DrawShardHealthPanel();
            ImGuiHelpers.ScaledDummy(10f);
        }
        DrawPairDebugPanel();

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessYellow"), 2f);
    }

#if DEBUG
    private void DrawDebugOnlySection()
    {
        var lastCreatedCharacterData = _ctx.LastCreatedCharacterData;
        if (lastCreatedCharacterData != null && ImGui.TreeNode("Last created character data"))
        {
            foreach (var l in JsonSerializer
                         .Serialize(lastCreatedCharacterData, new JsonSerializerOptions() { WriteIndented = true })
                         .Split('\n'))
            {
                ImGui.TextUnformatted($"{l}");
            }

            ImGui.TreePop();
        }

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "[DEBUG] Copy Last created Character Data to clipboard"))
        {
            if (lastCreatedCharacterData != null)
            {
                ImGui.SetClipboardText(JsonSerializer.Serialize(lastCreatedCharacterData,
                    new JsonSerializerOptions() { WriteIndented = true }));
            }
            else
            {
                ImGui.SetClipboardText("ERROR: No created character data, cannot copy.");
            }
        }

        UiSharedService.AttachToolTip("Use this when reporting mods being rejected from the server.");

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Home, "Teleport to Limsa [LIFESTREAM TEST]") && _ctx.IpcManager.Lifestream.APIAvailable)
        {
            _ctx.IpcManager.Lifestream.ExecuteLifestreamCommand("limsa");
        }

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Home, "Teleport to JoyHouse [LIFESTREAM TEST]") && _ctx.IpcManager.Lifestream.APIAvailable)
        {
            var twintania = _ctx.DalamudUtilService.WorldData.Value
               .FirstOrDefault(kvp => kvp.Value.Equals("Twintania", StringComparison.OrdinalIgnoreCase));

            int ward = 29;
            int plot = 7;

            AddressBookEntryTuple addressEntry = (
                Name: "",
                World: (int)twintania.Key,
                City: (int)ResidentialAetheryteKind.Kugane,
                Ward: ward,
                PropertyType: 0,
                Plot: plot,
                Apartment: 1,
                ApartmentSubdivision: false,
                AliasEnabled: false,
                Alias: ""
            );

            _ctx.Logger.LogInformation("going to: {address}", addressEntry);

            _ctx.IpcManager.Lifestream.GoToHousingAddress(addressEntry);
        }
    }
#endif

    private void DrawTrackingStatsPanel()
    {
        if (!ImGui.CollapsingHeader("Tracking Stats", ImGuiTreeNodeFlags.CollapsingHeader))
        {
            return;
        }

        RefreshTrackingUiStatsIfNeeded();

        if (ImGui.BeginTable("##trackingStats", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            DrawActorTrackingStats();

            ImGui.TableNextColumn();
            DrawPairTrackingStats();

            ImGui.EndTable();
        }

        ImGuiHelpers.ScaledDummy(6f);
    }

    private void DrawActorTrackingStats()
    {
        ImGui.TextUnformatted("Actor Tracking");
        ImGui.Separator();

        var stats = _trackingUiStats;
        ImGui.TextUnformatted($"Active: {stats.Active}");
        ImGui.TextUnformatted($"Players: {stats.Players}");
        ImGui.TextUnformatted($"GPose: {stats.Gpose}");
        ImGui.TextUnformatted($"Visible: {stats.Visible}");
        ImGui.TextUnformatted($"Hashes: {stats.Hashes}");
        ImGui.TextUnformatted($"Pending Hash: {stats.PendingHash}");
        ImGui.TextUnformatted($"Rendered Players: {stats.RenderedPlayers}");
        ImGui.TextUnformatted($"Rendered Companions: {stats.RenderedCompanions}");
        ImGui.TextUnformatted($"Hooks: {(stats.HooksActive ? "On" : "Off")}");
        ImGui.TextUnformatted($"In GPose: {(stats.IsGpose ? "Yes" : "No")}");
    }

    private void DrawPairTrackingStats()
    {
        ImGui.TextUnformatted("Pairs / Handlers");
        ImGui.Separator();

        var stats = _pairUiStats;
        ImGui.TextUnformatted($"Pairs: {stats.Total}");
        ImGui.TextUnformatted($"Online: {stats.Online}");
        ImGui.TextUnformatted($"Paused: {stats.Paused}");
        ImGui.TextUnformatted($"Direct: {stats.Direct}");
        ImGui.TextUnformatted($"Visible: {stats.Visible}");
        ImGui.TextUnformatted($"Groups: {stats.Groups}");
        ImGui.TextUnformatted($"Handlers: {stats.Handlers}");
        ImGui.TextUnformatted($"Handlers Visible: {stats.VisibleHandlers}");
        ImGui.TextUnformatted($"Handlers Deleting: {stats.DeletingHandlers}");
        ImGui.TextUnformatted($"Handlers Applying: {stats.ApplyingHandlers}");
        ImGui.TextUnformatted($"Handlers Downloading: {stats.DownloadingHandlers}");
    }

    private void RefreshTrackingUiStatsIfNeeded()
    {
        var now = DateTime.UtcNow;
        if (now < _nextTrackingUiStatsAt)
        {
            return;
        }

        _nextTrackingUiStatsAt = now + TimeSpan.FromSeconds(1);
        _trackingUiStats = _ctx.ActorObjectService.GetTrackingStatsSnapshot();
        _pairUiStats = BuildPairUiStats();
    }

    private PairUiStats BuildPairUiStats()
    {
        var snapshot = _ctx.PairUiService.GetSnapshot();
        var total = snapshot.PairsByUid.Count;
        var groups = snapshot.Groups.Count;
        var online = 0;
        var paused = 0;
        var direct = 0;
        var visible = 0;

        var handlers = new HashSet<string>(StringComparer.Ordinal);
        var visibleHandlers = new HashSet<string>(StringComparer.Ordinal);
        var deletingHandlers = new HashSet<string>(StringComparer.Ordinal);
        var applyingHandlers = new HashSet<string>(StringComparer.Ordinal);
        var downloadingHandlers = new HashSet<string>(StringComparer.Ordinal);

        foreach (var pair in snapshot.PairsByUid.Values)
        {
            if (pair.IsOnline)
            {
                online++;
            }

            if (pair.IsPaused)
            {
                paused++;
            }

            if (pair.IsDirectlyPaired)
            {
                direct++;
            }

            if (pair.IsVisible)
            {
                visible++;
            }

            var debug = pair.GetDebugInfo();
            if (!debug.HasHandler)
            {
                continue;
            }

            var ident = pair.Ident;
            if (string.IsNullOrEmpty(ident))
            {
                continue;
            }

            handlers.Add(ident);

            if (debug.HandlerVisible)
            {
                visibleHandlers.Add(ident);
            }

            if (debug.HandlerScheduledForDeletion)
            {
                deletingHandlers.Add(ident);
            }

            if (debug.IsApplying)
            {
                applyingHandlers.Add(ident);
            }

            if (debug.IsDownloading)
            {
                downloadingHandlers.Add(ident);
            }
        }

        return new PairUiStats(
            total,
            online,
            paused,
            direct,
            visible,
            groups,
            handlers.Count,
            visibleHandlers.Count,
            deletingHandlers.Count,
            applyingHandlers.Count,
            downloadingHandlers.Count);
    }

    private readonly record struct PairUiStats(
        int Total,
        int Online,
        int Paused,
        int Direct,
        int Visible,
        int Groups,
        int Handlers,
        int VisibleHandlers,
        int DeletingHandlers,
        int ApplyingHandlers,
        int DownloadingHandlers);

    private void DrawShardHealthPanel()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));
        ImGui.TextUnformatted("Shard Health");
        ImGui.PopStyleColor();
        ImGuiHelpers.ScaledDummy(3f);

        var snapshot = _ctx.ShardHealthTracker.GetSnapshot()
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (snapshot.Count == 0)
        {
            UiSharedService.ColorTextWrapped("No shard health data collected yet.", UIColors.Get("LightlessYellow"));
            return;
        }

        var tuning = FileDownloadManager.BuildDirectDownloadDebugSnapshot(_ctx.ConfigService.Current);
        ImGui.TextUnformatted($"Entries: {snapshot.Count}");
        ImGui.TextUnformatted($"Blacklist window: {ShardHealthTracker.HostBlacklistDuration.TotalMinutes:0} min");
        ImGui.TextUnformatted(
            $"Stall detection: {tuning.NoProgressTimeout.TotalSeconds:0}s no-progress, {tuning.ThroughputWindow.TotalSeconds:0}s window");
        ImGui.TextUnformatted(
            $"Min throughput: {FormatBytesPerSecond(tuning.MinBytesPerSecond)} (files >= {FormatBytes(tuning.MinTrackedBytes)})");
        ImGui.TextUnformatted(
            $"Seeding: {tuning.MinSeedPercent}-{tuning.MaxSeedPercent}% based on pull/(has+pull)");

        if (ImGui.BeginTable("##shardHealthTable", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupColumn("Host");
            ImGui.TableSetupColumn("Score");
            ImGui.TableSetupColumn("Smoothed B/s");
            ImGui.TableSetupColumn("Failures");
            ImGui.TableSetupColumn("Last Failure");
            ImGui.TableSetupColumn("Blacklisted");
            ImGui.TableHeadersRow();

            foreach (var entry in snapshot)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.Host);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FormatBytesPerSecond(entry.Score));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FormatBytesPerSecond(entry.SmoothedBytesPerSecond));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.FailureCount.ToString(CultureInfo.InvariantCulture));

                ImGui.TableNextColumn();
                if (entry.LastFailureUtc == default)
                {
                    ImGui.TextUnformatted("never");
                }
                else
                {
                    var age = DateTime.UtcNow - entry.LastFailureUtc;
                    ImGui.TextUnformatted($"{age.TotalSeconds:0}s ago");
                }
                if (!string.IsNullOrWhiteSpace(entry.LastFailureReason) && ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(entry.LastFailureReason);
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.IsBlacklisted ? "yes" : "no");
            }

            ImGui.EndTable();
        }
    }

    private void DrawPairDebugPanel()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));
        ImGui.TextUnformatted("Pair Diagnostics");
        ImGui.PopStyleColor();
        ImGuiHelpers.ScaledDummy(3f);

        ImGui.Checkbox("Enable Pair Diagnostics", ref _pairDiagnosticsEnabled);
        UiSharedService.AttachToolTip("When disabled the UI stops querying pair handlers and no diagnostics are processed.");

        if (!_pairDiagnosticsEnabled)
        {
            UiSharedService.ColorTextWrapped("Diagnostics are disabled. Enable the toggle above to inspect active pairs.", UIColors.Get("LightlessYellow"));
            return;
        }

        var snapshot = _ctx.PairUiService.GetSnapshot();
        if (snapshot.PairsByUid.Count == 0)
        {
            UiSharedService.ColorTextWrapped("No pairs are currently tracked. Connect to the service and re-open this panel.", UIColors.Get("LightlessYellow"));
            return;
        }

        ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##pairDebugFilter", "Search by UID, alias, or player name...", ref _pairDebugFilter, 96);
        UiSharedService.AttachToolTip("Filters the list by UID, aliases, or currently cached player name.");
        ImGui.SameLine();
        ImGui.Checkbox("Visible pairs only", ref _pairDebugVisibleOnly);
        UiSharedService.AttachToolTip("When enabled only currently visible pairs remain in the list.");

        var pairs = snapshot.PairsByUid.Values;
        var filteredPairs = pairs
            .Where(p => !_pairDebugVisibleOnly || p.IsVisible)
            .Where(p => PairMatchesFilter(p, _pairDebugFilter))
            .OrderByDescending(p => p.IsVisible)
            .ThenByDescending(p => p.IsOnline)
            .ThenBy(p => p.UserData.AliasOrUID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (filteredPairs.Count == 0)
        {
            UiSharedService.ColorTextWrapped("No pairs match the current filters.", UIColors.Get("LightlessYellow"));
            _selectedPairDebugUid = null;
            return;
        }

        if (_selectedPairDebugUid is null || !filteredPairs.Any(p => string.Equals(p.UserData.UID, _selectedPairDebugUid, StringComparison.Ordinal)))
        {
            _selectedPairDebugUid = filteredPairs[0].UserData.UID;
        }

        if (_selectedPairDebugUid is null || !snapshot.PairsByUid.TryGetValue(_selectedPairDebugUid, out var selectedPair))
        {
            selectedPair = filteredPairs[0];
        }

        var visibleCount = pairs.Count(p => p.IsVisible);
        var onlineCount = pairs.Count(p => p.IsOnline);
        var totalPairs = snapshot.PairsByUid.Count;
        ImGui.TextUnformatted($"Visible: {visibleCount} / {totalPairs}; Online: {onlineCount}");

        var mainChildHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 12f, ImGui.GetContentRegionAvail().Y * 0.95f);
        if (ImGui.BeginChild("##pairDebugPanel", new Vector2(-1, mainChildHeight), true, ImGuiWindowFlags.HorizontalScrollbar))
        {
            var childAvail = ImGui.GetContentRegionAvail();
            var leftWidth = MathF.Max(220f * ImGuiHelpers.GlobalScale, childAvail.X * 0.35f);
            leftWidth = MathF.Min(leftWidth, childAvail.X * 0.6f);
            if (ImGui.BeginChild("##pairDebugList", new Vector2(leftWidth, 0), true, ImGuiWindowFlags.HorizontalScrollbar))
            {
                if (ImGui.BeginTable("##pairDebugTable", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX))
                {
                    ImGui.TableSetupScrollFreeze(0, 1);
                    ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 20f * ImGuiHelpers.GlobalScale);
                    ImGui.TableSetupColumn("Pair");
                    ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 90f * ImGuiHelpers.GlobalScale);
                    ImGui.TableHeadersRow();

                    foreach (var entry in filteredPairs)
                    {
                        var isSelected = string.Equals(entry.UserData.UID, _selectedPairDebugUid, StringComparison.Ordinal);
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        DrawPairStateIndicator(entry);

                        ImGui.TableNextColumn();
                        if (ImGui.Selectable($"{entry.UserData.AliasOrUID}##pairDebugSelect_{entry.UserData.UID}", isSelected, ImGuiSelectableFlags.SpanAllColumns))
                        {
                            _selectedPairDebugUid = entry.UserData.UID;
                        }

                        if (ImGui.IsItemHovered())
                        {
                            ImGui.SetTooltip($"UID: {entry.UserData.UID}\nVisible: {entry.IsVisible}\nOnline: {entry.IsOnline}\nDirect pair: {entry.IsDirectlyPaired}");
                        }

                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(entry.IsVisible ? "Visible" : entry.IsOnline ? "Online" : "Offline");
                    }

                    ImGui.EndTable();
                }
            }
            ImGui.EndChild();

            ImGui.SameLine();

            if (ImGui.BeginChild("##pairDebugDetails", new Vector2(0, 0), true, ImGuiWindowFlags.HorizontalScrollbar))
            {
                DrawPairDebugDetails(selectedPair, snapshot);
            }
            ImGui.EndChild();
        }
        ImGui.EndChild();
    }

    private static bool PairMatchesFilter(Pair pair, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        return pair.UserData.UID.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || pair.UserData.AliasOrUID.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrEmpty(pair.PlayerName) && pair.PlayerName.Contains(filter, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(pair.Ident) && pair.Ident.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    private static void DrawPairStateIndicator(Pair pair)
    {
        var color = pair.IsVisible
            ? UIColors.Get("LightlessGreen")
            : pair.IsOnline ? UIColors.Get("LightlessYellow")
            : UIColors.Get("DimRed");

        var drawList = ImGui.GetWindowDrawList();
        var cursor = ImGui.GetCursorScreenPos();
        var radius = ImGui.GetTextLineHeight() * 0.35f;
        var center = cursor + new Vector2(radius, radius);
        drawList.AddCircleFilled(center, radius, ImGui.ColorConvertFloat4ToU32(color));
        ImGui.Dummy(new Vector2(radius * 2f, radius * 2f));
    }

    private void DrawPairDebugDetails(Pair pair, PairUiSnapshot snapshot)
    {
        var debugInfo = pair.GetDebugInfo();
        var statusColor = pair.IsVisible
            ? UIColors.Get("LightlessGreen")
            : pair.IsOnline ? UIColors.Get("LightlessYellow")
            : UIColors.Get("DimRed");

        ImGui.TextColored(statusColor, pair.UserData.AliasOrUID);
        ImGui.SameLine();
        ImGui.TextColored(statusColor, $"[{(pair.IsVisible ? "Visible" : pair.IsOnline ? "Online" : "Offline")}]");

        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Pair Diagnostics##pairDebugCopy"))
        {
            ImGui.SetClipboardText(BuildPairDiagnosticsClipboard(pair, snapshot));
        }

        UiSharedService.AttachToolTip("Copies the current pair diagnostics to the clipboard.");

        ImGui.SameLine();
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Copy, "Copy Last Data JSON##pairDebugCopyLastData"))
        {
            var lastDataForClipboard = pair.LastReceivedCharacterData;
            ImGui.SetClipboardText(lastDataForClipboard is null
                ? "ERROR: No character data has been received for this pair."
                : JsonSerializer.Serialize(lastDataForClipboard, DebugJsonOptions));
        }

        UiSharedService.AttachToolTip("Copies the last received character data JSON to the clipboard.");

        if (ImGui.BeginTable("##pairDebugProperties", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("UID", pair.UserData.UID);
            DrawPairPropertyRow("Alias", string.IsNullOrEmpty(pair.UserData.Alias) ? "(none)" : pair.UserData.Alias!);
            DrawPairPropertyRow("Player Name", pair.PlayerName ?? "(not cached)");
            DrawPairPropertyRow("Handler Ident", string.IsNullOrEmpty(pair.Ident) ? "(not bound)" : pair.Ident);
            DrawPairPropertyRow("Character Id", FormatCharacterId(pair.PlayerCharacterId));
            DrawPairPropertyRow("Direct Pair", FormatBool(pair.IsDirectlyPaired));
            DrawPairPropertyRow("Individual Status", pair.IndividualPairStatus.ToString());
            DrawPairPropertyRow("Any Connection", FormatBool(pair.HasAnyConnection()));
            DrawPairPropertyRow("Paused", FormatBool(pair.IsPaused));
            DrawPairPropertyRow("Visible", FormatBool(pair.IsVisible), statusColor);
            DrawPairPropertyRow("Online", FormatBool(pair.IsOnline));
            DrawPairPropertyRow("Has Handler", FormatBool(debugInfo.HasHandler));
            DrawPairPropertyRow("Handler Initialized", FormatBool(debugInfo.HandlerInitialized));
            DrawPairPropertyRow("Handler Visible", FormatBool(debugInfo.HandlerVisible));
            DrawPairPropertyRow("Handler Scheduled For Deletion", FormatBool(debugInfo.HandlerScheduledForDeletion));

            DrawPairPropertyRow("Note", pair.GetNote() ?? "(none)");
            ImGui.EndTable();
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Applied Data");
        if (ImGui.BeginTable("##pairDebugDataStats", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Last Data Size", FormatBytes(pair.LastAppliedDataBytes));
            DrawPairPropertyRow("Approx. VRAM", FormatBytes(pair.LastAppliedApproximateVRAMBytes));
            DrawPairPropertyRow("Effective VRAM", FormatBytes(pair.LastAppliedApproximateEffectiveVRAMBytes));
            DrawPairPropertyRow("Last Triangles", pair.LastAppliedDataTris < 0 ? "n/a" : pair.LastAppliedDataTris.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Effective Triangles", pair.LastAppliedApproximateEffectiveTris < 0 ? "n/a" : pair.LastAppliedApproximateEffectiveTris.ToString(CultureInfo.InvariantCulture));
            ImGui.EndTable();
        }

        var lastData = pair.LastReceivedCharacterData;
        if (lastData is null)
        {
            ImGui.TextDisabled("No character data has been received for this pair.");
        }
        else
        {
            var fileReplacementCount = lastData.FileReplacements.Values.Sum(list => list?.Count ?? 0);
            var totalGamePaths = lastData.FileReplacements.Values.Sum(list => list?.Sum(replacement => replacement.GamePaths.Length) ?? 0);
            ImGui.BulletText($"File replacements: {fileReplacementCount} entries across {totalGamePaths} game paths.");
            ImGui.BulletText($"Customize+: {lastData.CustomizePlusData.Count}, Glamourer entries: {lastData.GlamourerData.Count}");
            ImGui.BulletText($"Manipulation length: {lastData.ManipulationData.Length}, Heels set: {FormatBool(!string.IsNullOrEmpty(lastData.HeelsData))}");

            if (ImGui.TreeNode("Last Received Character Data (JSON)"))
            {
                DrawJsonBlob(lastData);
                ImGui.TreePop();
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Application Timeline");
        if (ImGui.BeginTable("##pairDebugTimeline", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Last Data Received", FormatTimestamp(debugInfo.LastDataReceivedAt));
            DrawPairPropertyRow("Last Apply Attempt", FormatTimestamp(debugInfo.LastApplyAttemptAt));
            DrawPairPropertyRow("Last Successful Apply", FormatTimestamp(debugInfo.LastSuccessfulApplyAt));
            DrawPairPropertyRow("Last Download Cancel", FormatTimestamp(debugInfo.LastDownloadCancelAt));
            if (!string.IsNullOrEmpty(debugInfo.LastDownloadCancelReason))
            {
                DrawPairPropertyRow("Cancel Reason", debugInfo.LastDownloadCancelReason);
            }
            ImGui.EndTable();
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Visibility Debug");
        if (ImGui.BeginTable("##pairDebugVisibility", 2, ImGuiTableFlags.SizingStretchProp))
        {
            var visibility = debugInfo.Visibility;
            DrawPairPropertyRow("Hooks Active", FormatBool(visibility.HooksActive));
            DrawPairPropertyRow("Handler Address", FormatAddress(visibility.HandlerAddress));
            DrawPairPropertyRow("Current Tracked Address", FormatAddress(visibility.CurrentTrackedAddress));
            DrawPairPropertyRow("Last Known Address", FormatAddress(visibility.LastKnownAddress));
            DrawPairPropertyRow("Last Known Name", string.IsNullOrEmpty(visibility.LastKnownName) ? "(none)" : visibility.LastKnownName);
            DrawPairPropertyRow("Actor Tracked", FormatBool(visibility.IsTracked));
            DrawPairPropertyRow("Tracked Address (by Hash)", FormatAddress(visibility.TrackedAddressByHash));
            DrawPairPropertyRow("Resolved Hash", string.IsNullOrEmpty(visibility.ResolvedHash) ? "(none)" : visibility.ResolvedHash);
            DrawPairPropertyRow("Last Visibility Loss", FormatTimestamp(visibility.LastVisibilityLossAt));
            if (!string.IsNullOrEmpty(visibility.LastVisibilityLossReason))
            {
                DrawPairPropertyRow("Visibility Loss Reason", visibility.LastVisibilityLossReason);
            }
            ImGui.EndTable();
        }

        if (!string.IsNullOrEmpty(debugInfo.LastFailureReason))
        {
            UiSharedService.ColorTextWrapped($"Last failure: {debugInfo.LastFailureReason}", UIColors.Get("DimRed"));
            if (debugInfo.BlockingConditions.Count > 0)
            {
                ImGui.TextUnformatted("Blocking conditions:");
                foreach (var condition in debugInfo.BlockingConditions)
                {
                    ImGui.BulletText(condition);
                }
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Application & Download State");
        if (ImGui.BeginTable("##pairDebugProcessing", 2, ImGuiTableFlags.SizingStretchProp))
        {
            DrawPairPropertyRow("Applying Data", FormatBool(debugInfo.IsApplying));
            DrawPairPropertyRow("Downloading", FormatBool(debugInfo.IsDownloading));
            DrawPairPropertyRow("Pending Downloads", debugInfo.PendingDownloadCount.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Forbidden Downloads", debugInfo.ForbiddenDownloadCount.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Critical Mods", debugInfo.MissingCriticalMods.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Non-Critical Mods", debugInfo.MissingNonCriticalMods.ToString(CultureInfo.InvariantCulture));
            DrawPairPropertyRow("Missing Forbidden Mods", debugInfo.MissingForbiddenMods.ToString(CultureInfo.InvariantCulture));
            ImGui.EndTable();
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Syncshell Memberships");
        if (snapshot.PairsWithGroups.TryGetValue(pair, out var groups) && groups.Count > 0)
        {
            foreach (var group in groups.OrderBy(g => g.Group.AliasOrGID, StringComparer.OrdinalIgnoreCase))
            {
                var flags = group.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var info) ? info : GroupPairUserInfo.None;
                var flagLabel = flags switch
                {
                    GroupPairUserInfo.None => string.Empty,
                    _ => $" ({string.Join(", ", GetGroupInfoFlags(flags))})"
                };
                ImGui.BulletText($"{group.Group.AliasOrGID} [{group.Group.GID}]{flagLabel}");
            }
        }
        else
        {
            ImGui.TextDisabled("Not a member of any syncshells.");
        }

        if (pair.UserPair is null)
        {
            ImGui.TextDisabled("Pair DTO snapshot unavailable.");
        }
        else if (ImGui.TreeNode("Pair DTO Snapshot"))
        {
            DrawJsonBlob(pair.UserPair);
            ImGui.TreePop();
        }

        ImGui.Separator();
        DrawPairEventLog(pair);
    }

    private string BuildPairDiagnosticsClipboard(Pair pair, PairUiSnapshot snapshot)
    {
        var debugInfo = pair.GetDebugInfo();
        StringBuilder sb = new();
        sb.AppendLine("Lightless Pair Diagnostics");
        sb.AppendLine($"Generated: {DateTime.Now.ToString("G", CultureInfo.CurrentCulture)}");
        sb.AppendLine();

        sb.AppendLine("Pair");
        sb.AppendLine($"Alias/UID: {pair.UserData.AliasOrUID}");
        sb.AppendLine($"UID: {pair.UserData.UID}");
        sb.AppendLine($"Alias: {(string.IsNullOrEmpty(pair.UserData.Alias) ? "(none)" : pair.UserData.Alias)}");
        sb.AppendLine($"Player Name: {pair.PlayerName ?? "(not cached)"}");
        sb.AppendLine($"Handler Ident: {(string.IsNullOrEmpty(pair.Ident) ? "(not bound)" : pair.Ident)}");
        sb.AppendLine($"Character Id: {FormatCharacterId(pair.PlayerCharacterId)}");
        sb.AppendLine($"Direct Pair: {FormatBool(pair.IsDirectlyPaired)}");
        sb.AppendLine($"Individual Status: {pair.IndividualPairStatus}");
        sb.AppendLine($"Any Connection: {FormatBool(pair.HasAnyConnection())}");
        sb.AppendLine($"Paused: {FormatBool(pair.IsPaused)}");
        sb.AppendLine($"Visible: {FormatBool(pair.IsVisible)}");
        sb.AppendLine($"Online: {FormatBool(pair.IsOnline)}");
        sb.AppendLine($"Has Handler: {FormatBool(debugInfo.HasHandler)}");
        sb.AppendLine($"Handler Initialized: {FormatBool(debugInfo.HandlerInitialized)}");
        sb.AppendLine($"Handler Visible: {FormatBool(debugInfo.HandlerVisible)}");
        sb.AppendLine($"Handler Scheduled For Deletion: {FormatBool(debugInfo.HandlerScheduledForDeletion)}");
        sb.AppendLine($"Note: {pair.GetNote() ?? "(none)"}");

        sb.AppendLine();
        sb.AppendLine("Applied Data");
        sb.AppendLine($"Last Data Size: {FormatBytes(pair.LastAppliedDataBytes)}");
        sb.AppendLine($"Approx. VRAM: {FormatBytes(pair.LastAppliedApproximateVRAMBytes)}");
        sb.AppendLine($"Effective VRAM: {FormatBytes(pair.LastAppliedApproximateEffectiveVRAMBytes)}");
        sb.AppendLine($"Last Triangles: {(pair.LastAppliedDataTris < 0 ? "n/a" : pair.LastAppliedDataTris.ToString(CultureInfo.InvariantCulture))}");
        sb.AppendLine($"Effective Triangles: {(pair.LastAppliedApproximateEffectiveTris < 0 ? "n/a" : pair.LastAppliedApproximateEffectiveTris.ToString(CultureInfo.InvariantCulture))}");

        sb.AppendLine();
        sb.AppendLine("Last Received Character Data");
        var lastData = pair.LastReceivedCharacterData;
        if (lastData is null)
        {
            sb.AppendLine("None");
        }
        else
        {
            var fileReplacementCount = lastData.FileReplacements.Values.Sum(list => list?.Count ?? 0);
            var totalGamePaths = lastData.FileReplacements.Values.Sum(list => list?.Sum(replacement => replacement.GamePaths.Length) ?? 0);
            sb.AppendLine($"File replacements: {fileReplacementCount} entries across {totalGamePaths} game paths.");
            sb.AppendLine($"Customize+: {lastData.CustomizePlusData.Count}, Glamourer entries: {lastData.GlamourerData.Count}");
            sb.AppendLine($"Manipulation length: {lastData.ManipulationData.Length}, Heels set: {FormatBool(!string.IsNullOrEmpty(lastData.HeelsData))}");
        }

        sb.AppendLine();
        sb.AppendLine("Application Timeline");
        sb.AppendLine($"Last Data Received: {FormatTimestamp(debugInfo.LastDataReceivedAt)}");
        sb.AppendLine($"Last Apply Attempt: {FormatTimestamp(debugInfo.LastApplyAttemptAt)}");
        sb.AppendLine($"Last Successful Apply: {FormatTimestamp(debugInfo.LastSuccessfulApplyAt)}");
        sb.AppendLine($"Last Download Cancel: {FormatTimestamp(debugInfo.LastDownloadCancelAt)}");
        if (!string.IsNullOrEmpty(debugInfo.LastDownloadCancelReason))
        {
            sb.AppendLine($"Cancel Reason: {debugInfo.LastDownloadCancelReason}");
        }

        sb.AppendLine();
        sb.AppendLine("Visibility Debug");
        var visibility = debugInfo.Visibility;
        sb.AppendLine($"Hooks Active: {FormatBool(visibility.HooksActive)}");
        sb.AppendLine($"Handler Address: {FormatAddress(visibility.HandlerAddress)}");
        sb.AppendLine($"Current Tracked Address: {FormatAddress(visibility.CurrentTrackedAddress)}");
        sb.AppendLine($"Last Known Address: {FormatAddress(visibility.LastKnownAddress)}");
        sb.AppendLine($"Last Known Name: {(string.IsNullOrEmpty(visibility.LastKnownName) ? "(none)" : visibility.LastKnownName)}");
        sb.AppendLine($"Actor Tracked: {FormatBool(visibility.IsTracked)}");
        sb.AppendLine($"Tracked Address (by Hash): {FormatAddress(visibility.TrackedAddressByHash)}");
        sb.AppendLine($"Resolved Hash: {(string.IsNullOrEmpty(visibility.ResolvedHash) ? "(none)" : visibility.ResolvedHash)}");
        sb.AppendLine($"Last Visibility Loss: {FormatTimestamp(visibility.LastVisibilityLossAt)}");
        if (!string.IsNullOrEmpty(visibility.LastVisibilityLossReason))
        {
            sb.AppendLine($"Visibility Loss Reason: {visibility.LastVisibilityLossReason}");
        }

        if (!string.IsNullOrEmpty(debugInfo.LastFailureReason))
        {
            sb.AppendLine();
            sb.AppendLine($"Last failure: {debugInfo.LastFailureReason}");
            if (debugInfo.BlockingConditions.Count > 0)
            {
                sb.AppendLine("Blocking conditions:");
                foreach (var condition in debugInfo.BlockingConditions)
                {
                    sb.AppendLine($"- {condition}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("Application & Download State");
        sb.AppendLine($"Applying Data: {FormatBool(debugInfo.IsApplying)}");
        sb.AppendLine($"Downloading: {FormatBool(debugInfo.IsDownloading)}");
        sb.AppendLine($"Pending Downloads: {debugInfo.PendingDownloadCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Forbidden Downloads: {debugInfo.ForbiddenDownloadCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Critical Mods: {debugInfo.MissingCriticalMods.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Non-Critical Mods: {debugInfo.MissingNonCriticalMods.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Forbidden Mods: {debugInfo.MissingForbiddenMods.ToString(CultureInfo.InvariantCulture)}");

        sb.AppendLine();
        sb.AppendLine("Syncshell Memberships");
        if (snapshot.PairsWithGroups.TryGetValue(pair, out var groups) && groups.Count > 0)
        {
            foreach (var group in groups.OrderBy(g => g.Group.AliasOrGID, StringComparer.OrdinalIgnoreCase))
            {
                var flags = group.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var info) ? info : GroupPairUserInfo.None;
                var flagLabel = flags switch
                {
                    GroupPairUserInfo.None => string.Empty,
                    _ => $" ({string.Join(", ", GetGroupInfoFlags(flags))})"
                };
                sb.AppendLine($"{group.Group.AliasOrGID} [{group.Group.GID}]{flagLabel}");
            }
        }
        else
        {
            sb.AppendLine("Not a member of any syncshells.");
        }

        sb.AppendLine();
        sb.AppendLine("Pair DTO Snapshot");
        if (pair.UserPair is null)
        {
            sb.AppendLine("(unavailable)");
        }
        else
        {
            sb.AppendLine(JsonSerializer.Serialize(pair.UserPair, DebugJsonOptions));
        }

        var relevantEvents = GetRelevantPairEvents(pair, 40);
        sb.AppendLine();
        sb.AppendLine("Recent Events");
        if (relevantEvents.Count == 0)
        {
            sb.AppendLine("No recent events were logged for this pair.");
        }
        else
        {
            foreach (var ev in relevantEvents)
            {
                var timestamp = ev.EventTime.ToString("T", CultureInfo.CurrentCulture);
                sb.AppendLine($"{timestamp} [{ev.EventSource}] {ev.EventSeverity}: {ev.Message}");
            }
        }

        return sb.ToString();
    }

    private static IEnumerable<string> GetGroupInfoFlags(GroupPairUserInfo info)
    {
        if (info.HasFlag(GroupPairUserInfo.IsModerator))
        {
            yield return "Moderator";
        }

        if (info.HasFlag(GroupPairUserInfo.IsPinned))
        {
            yield return "Pinned";
        }
    }

    private List<Event> GetRelevantPairEvents(Pair pair, int maxEvents)
    {
        var events = _ctx.EventAggregator.EventList.Value;
        var alias = pair.UserData.Alias;
        var aliasOrUid = pair.UserData.AliasOrUID;
        var rawUid = pair.UserData.UID;
        var playerName = pair.PlayerName;

        return events.Where(e =>
                EventMatchesIdentifier(e, rawUid)
                || EventMatchesIdentifier(e, aliasOrUid)
                || EventMatchesIdentifier(e, alias)
                || (!string.IsNullOrEmpty(playerName) && string.Equals(e.Character, playerName, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.EventTime)
            .Take(maxEvents)
            .ToList();
    }

    private void DrawPairEventLog(Pair pair)
    {
        ImGui.TextUnformatted("Recent Events");
        var relevantEvents = GetRelevantPairEvents(pair, 40);

        if (relevantEvents.Count == 0)
        {
            ImGui.TextDisabled("No recent events were logged for this pair.");
            return;
        }

        var baseTableHeight = 300f * ImGuiHelpers.GlobalScale;
        var tableHeight = MathF.Max(baseTableHeight, ImGui.GetContentRegionAvail().Y);
        if (ImGui.BeginTable("##pairDebugEvents", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
                new Vector2(0f, tableHeight)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 110f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 60f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Details");
            ImGui.TableHeadersRow();

            foreach (var ev in relevantEvents)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(ev.EventTime.ToString("T", CultureInfo.CurrentCulture));

                ImGui.TableNextColumn();
                var (icon, color) = ev.EventSeverity switch
                {
                    EventSeverity.Informational => (FontAwesomeIcon.InfoCircle, UIColors.Get("LightlessGreen")),
                    EventSeverity.Warning => (FontAwesomeIcon.ExclamationTriangle, UIColors.Get("LightlessYellow")),
                    EventSeverity.Error => (FontAwesomeIcon.ExclamationCircle, UIColors.Get("DimRed")),
                    _ => (FontAwesomeIcon.QuestionCircle, UIColors.Get("LightlessGrey"))
                };
                _ctx.UiShared.IconText(icon, color);
                UiSharedService.AttachToolTip(ev.EventSeverity.ToString());

                ImGui.TableNextColumn();
                ImGui.TextWrapped($"[{ev.EventSource}] {ev.Message}");
            }

            ImGui.EndTable();
        }
    }

    private static bool EventMatchesIdentifier(Event evt, string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        return (!string.IsNullOrEmpty(evt.UserId) && string.Equals(evt.UserId, identifier, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(evt.AliasOrUid) && string.Equals(evt.AliasOrUid, identifier, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(evt.UID) && string.Equals(evt.UID, identifier, StringComparison.OrdinalIgnoreCase));
    }

    private static void DrawJsonBlob(object? value)
    {
        if (value is null)
        {
            ImGui.TextDisabled("(null)");
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(value, DebugJsonOptions);
            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessGrey"));
            foreach (var line in json.Split('\n'))
            {
                ImGui.TextUnformatted(line);
            }
            ImGui.PopStyleColor();
        }
        catch (Exception ex)
        {
            UiSharedService.ColorTextWrapped($"Failed to serialize data: {ex.Message}", UIColors.Get("DimRed"));
        }
    }

    private static void DrawPairPropertyRow(string label, string value, Vector4? colorOverride = null)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        if (colorOverride is { } color)
        {
            ImGui.TextColored(color, value);
        }
        else
        {
            ImGui.TextUnformatted(value);
        }
    }

    private static string FormatTimestamp(DateTime? value)
    {
        return value is null ? "n/a" : value.Value.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);
    }

    private static string FormatBytes(long value) => value < 0 ? "n/a" : UiSharedService.ByteToString(value);

    private static string FormatBytesPerSecond(double value)
    {
        if (value <= 0)
            return "0 B/s";

        return $"{UiSharedService.ByteToString((long)Math.Round(value))}/s";
    }

    private static string FormatCharacterId(uint id) => id == uint.MaxValue ? "n/a" : $"{id} (0x{id:X8})";

    private static string FormatAddress(nint address) => address == nint.Zero ? "0" : $"0x{address:X}";

    private static string FormatBool(bool value) => value ? "Yes" : "No";
}
