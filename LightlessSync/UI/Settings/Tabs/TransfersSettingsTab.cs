using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class TransfersSettingsTab
{
    private readonly SettingsContext _ctx;

    private Task<List<string>?>? _downloadServersTask = null;
    private Task<List<string>?>? _speedTestTask = null;
    private CancellationTokenSource? _speedTestCts;

    private TransferSettingsSubTab _selectedTransferTab = TransferSettingsSubTab.Transfers;
    private readonly UiSharedService.TabOption<TransferSettingsSubTab>[] _transferTabOptions = new UiSharedService.TabOption<TransferSettingsSubTab>[2];

    private enum TransferSettingsSubTab
    {
        Transfers,
        BlockedTransfers,
    }

    public TransfersSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    public void OnOpen()
    {
        _speedTestCts = new();
    }

    public void OnClose()
    {
        _downloadServersTask = null;
        _speedTestTask = null;
        _speedTestCts?.Cancel();
        _speedTestCts?.Dispose();
        _speedTestCts = null;
    }

    public void Draw(ref string lastTab)
    {
        lastTab = "Transfers";
        _ctx.UiShared.UnderlinedBigText("Transfer Settings", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        DrawTransferSettings();
        DrawTransferUiSettings();
        DrawSpeedTestSection();

        ImGui.Separator();
        _ctx.UiShared.UnderlinedBigText("Current Transfers", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        DrawTransferSubTabs();
    }

    private void DrawTransferSettings()
    {
        var cfg = _ctx.ConfigService.Current;
        int maxParallelDownloads = cfg.ParallelDownloads;
        int maxParallelUploads = cfg.ParallelUploads;
        int maxPairApplications = cfg.MaxConcurrentPairApplications;
        bool limitPairApplications = cfg.EnablePairProcessingLimiter;
        bool useAlternativeUpload = cfg.UseAlternativeFileUpload;
        int downloadSpeedLimit = cfg.DownloadSpeedLimitInBytes;
        int uploadSpeedLimit = cfg.UploadSpeedLimitInBytes;
        bool enableDirectDownloads = cfg.EnableDirectDownloads;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Global Upload Speed Limit");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("###upload_speedlimit", ref uploadSpeedLimit))
        {
            _ctx.ConfigService.Current.UploadSpeedLimitInBytes = uploadSpeedLimit;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###upload_speed", [DownloadSpeeds.Bps, DownloadSpeeds.KBps, DownloadSpeeds.MBps],
            (s) => s switch
            {
                DownloadSpeeds.Bps => "Byte/s",
                DownloadSpeeds.KBps => "KB/s",
                DownloadSpeeds.MBps => "MB/s",
                _ => throw new NotSupportedException()
            }, (s) =>
            {
                _ctx.ConfigService.Current.UploadSpeedType = s;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
            }, _ctx.ConfigService.Current.UploadSpeedType);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("0 = No limit/infinite");

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Global Download Speed Limit");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("###donwload_speedlimit", ref downloadSpeedLimit))
        {
            _ctx.ConfigService.Current.DownloadSpeedLimitInBytes = downloadSpeedLimit;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###download_speed", [DownloadSpeeds.Bps, DownloadSpeeds.KBps, DownloadSpeeds.MBps],
            (s) => s switch
            {
                DownloadSpeeds.Bps => "Byte/s",
                DownloadSpeeds.KBps => "KB/s",
                DownloadSpeeds.MBps => "MB/s",
                _ => throw new NotSupportedException()
            }, (s) =>
            {
                _ctx.ConfigService.Current.DownloadSpeedType = s;
                _ctx.ConfigService.Save();
                _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
            }, _ctx.ConfigService.Current.DownloadSpeedType);
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("0 = No limit/infinite");

        if (ImGui.Checkbox("Enable Lightspeed Downloads", ref enableDirectDownloads))
        {
            _ctx.ConfigService.Current.EnableDirectDownloads = enableDirectDownloads;
            _ctx.ConfigService.Save();
        }
        _ctx.UiShared.DrawHelpText("Uses signed CDN links when available. Disable to force the legacy queued download flow.");

        if (ImGui.SliderInt("Maximum Parallel Downloads", ref maxParallelDownloads, 1, 10))
        {
            _ctx.ConfigService.Current.ParallelDownloads = maxParallelDownloads;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new DownloadLimitChangedMessage());
        }

        _ctx.UiShared.DrawHelpText("Controls how many download slots can be active at once.");

        if (ImGui.SliderInt("Maximum Parallel Uploads", ref maxParallelUploads, 1, 8))
        {
            _ctx.ConfigService.Current.ParallelUploads = maxParallelUploads;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText("Controls how many uploads can run at once.");

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (ImGui.Checkbox("Enable Pair Download Limiter", ref limitPairApplications))
        {
            _ctx.ConfigService.Current.EnablePairProcessingLimiter = limitPairApplications;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new PairProcessingLimitChangedMessage());
        }

        _ctx.UiShared.DrawHelpText(
            "When enabled we stagger pair downloads to avoid large network and game lag caused by attempting to download everyone at once.");

        var limiterDisabledScope = !limitPairApplications;
        if (limiterDisabledScope)
        {
            ImGui.BeginDisabled();
        }

        if (ImGui.SliderInt("Maximum Concurrent Pair Downloads", ref maxPairApplications, 1, 6))
        {
            _ctx.ConfigService.Current.MaxConcurrentPairApplications = maxPairApplications;
            _ctx.ConfigService.Save();
            _ctx.Mediator.Publish(new PairProcessingLimitChangedMessage());
        }

        _ctx.UiShared.DrawHelpText("How many pair downloads/applications can run simultaneously when the limit is on.");

        if (limiterDisabledScope)
        {
            ImGui.EndDisabled();
        }

        var limiterSnapshot = _ctx.PairProcessingLimiter.GetSnapshot();
        if (limiterSnapshot.IsEnabled)
        {
            var queueColor = limiterSnapshot.Waiting > 0 ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudGrey;
            var queueText = $"Pair queue {limiterSnapshot.InFlight}/{limiterSnapshot.Limit}";
            queueText += limiterSnapshot.Waiting > 0
                ? $" ({limiterSnapshot.Waiting} waiting, {limiterSnapshot.Remaining} free)"
                : $" ({limiterSnapshot.Remaining} free)";
            ImGui.TextColored(queueColor, queueText);
        }
        else
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, "Pair apply limiter is disabled.");
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

        if (ImGui.Checkbox("Use Alternative Upload Method", ref useAlternativeUpload))
        {
            _ctx.ConfigService.Current.UseAlternativeFileUpload = useAlternativeUpload;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "This will attempt to upload files in one go instead of a stream. Typically not necessary to enable. Use if you have upload issues.");
    }

    private void DrawTransferUiSettings()
    {
        ImGui.Separator();
        _ctx.UiShared.UnderlinedBigText("Transfer UI", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        _ctx.UiShared.DrawHelpText(
            "Download progress notification settings have been moved to the 'Enhanced Notifications' tab for better organization.");
        ImGuiHelpers.ScaledDummy(5);

        bool showTransferWindow = _ctx.ConfigService.Current.ShowTransferWindow;
        if (ImGui.Checkbox("Show separate transfer window", ref showTransferWindow))
        {
            _ctx.ConfigService.Current.ShowTransferWindow = showTransferWindow;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            $"The download window will show the current progress of outstanding downloads.{Environment.NewLine}{Environment.NewLine}" +
            $"What do W/Q/P/D/C stand for?{Environment.NewLine}W = Waiting for Slot (see Maximum Parallel Downloads){Environment.NewLine}" +
            $"Q = Queued on Server, waiting for queue ready signal{Environment.NewLine}" +
            $"P = Processing download (aka downloading){Environment.NewLine}" +
            $"D = Decompressing download{Environment.NewLine}" +
            $"C = Completed download");
        if (!_ctx.ConfigService.Current.ShowTransferWindow) ImGui.BeginDisabled();
        ImGui.Indent();

        bool editTransferWindowPosition = _ctx.UiShared.EditTrackerPosition;
        if (ImGui.Checkbox("Edit Transfer Window position", ref editTransferWindowPosition))
        {
            _ctx.UiShared.EditTrackerPosition = editTransferWindowPosition;
        }
        bool showPlayerLinesTransferWindow = _ctx.ConfigService.Current.ShowPlayerLinesTransferWindow;

        if (ImGui.Checkbox("Toggle the player lines in the Transfer Window", ref showPlayerLinesTransferWindow))
        {
            _ctx.ConfigService.Current.ShowPlayerLinesTransferWindow = showPlayerLinesTransferWindow;
            _ctx.ConfigService.Save();
        }

        if (!showPlayerLinesTransferWindow)
        {
            _ctx.ConfigService.Current.ShowPlayerSpeedBarsTransferWindow = false;
            ImGui.BeginDisabled();
        }

        bool showPlayerSpeedBarsTransferWindow = _ctx.ConfigService.Current.ShowPlayerSpeedBarsTransferWindow;
        if (ImGui.Checkbox("Toggle the download bars in player lines in the Transfer Window", ref showPlayerSpeedBarsTransferWindow))
        {
            _ctx.ConfigService.Current.ShowPlayerSpeedBarsTransferWindow = showPlayerSpeedBarsTransferWindow;
            _ctx.ConfigService.Save();
        }

        if (!showPlayerLinesTransferWindow)
        {
            ImGui.EndDisabled();
        }

        ImGui.Unindent();
        if (!_ctx.ConfigService.Current.ShowTransferWindow) ImGui.EndDisabled();

        bool showTransferBars = _ctx.ConfigService.Current.ShowTransferBars;
        if (ImGui.Checkbox("Show transfer bars rendered below players", ref showTransferBars))
        {
            _ctx.ConfigService.Current.ShowTransferBars = showTransferBars;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "This will render a progress bar during the download at the feet of the player you are downloading from.");

        if (!showTransferBars) ImGui.BeginDisabled();
        ImGui.Indent();
        bool transferBarShowText = _ctx.ConfigService.Current.TransferBarsShowText;
        if (ImGui.Checkbox("Show Download Text", ref transferBarShowText))
        {
            _ctx.ConfigService.Current.TransferBarsShowText = transferBarShowText;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText("Shows download text (amount of MiB downloaded) in the transfer bars");
        int transferBarWidth = _ctx.ConfigService.Current.TransferBarsWidth;
        if (ImGui.SliderInt("Transfer Bar Width", ref transferBarWidth, 10, 500))
        {
            _ctx.ConfigService.Current.TransferBarsWidth = transferBarWidth;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "Width of the displayed transfer bars (will never be less wide than the displayed text)");
        int transferBarHeight = _ctx.ConfigService.Current.TransferBarsHeight;
        if (ImGui.SliderInt("Transfer Bar Height", ref transferBarHeight, 2, 50))
        {
            _ctx.ConfigService.Current.TransferBarsHeight = transferBarHeight;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "Height of the displayed transfer bars (will never be less tall than the displayed text)");
        bool showUploading = _ctx.ConfigService.Current.ShowUploading;
        if (ImGui.Checkbox("Show 'Uploading' text below players that are currently uploading", ref showUploading))
        {
            _ctx.ConfigService.Current.ShowUploading = showUploading;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "This will render an 'Uploading' text at the feet of the player that is in progress of uploading data.");

        ImGui.Unindent();
        if (!showUploading) ImGui.BeginDisabled();
        ImGui.Indent();
        bool showUploadingBigText = _ctx.ConfigService.Current.ShowUploadingBigText;
        if (ImGui.Checkbox("Large font for 'Uploading' text", ref showUploadingBigText))
        {
            _ctx.ConfigService.Current.ShowUploadingBigText = showUploadingBigText;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText("This will render an 'Uploading' text in a larger font.");

        ImGui.Unindent();

        if (!showUploading) ImGui.EndDisabled();
        if (!showTransferBars) ImGui.EndDisabled();
    }

    private void DrawSpeedTestSection()
    {
        if (_ctx.ApiController.IsConnected)
        {
            ImGuiHelpers.ScaledDummy(5);
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(10);
            using var tree = ImRaii.TreeNode("Speed Test to Servers");
            if (tree)
            {
                if ((_downloadServersTask == null || ((_downloadServersTask?.IsCompleted ?? false) &&
                                                     (!_downloadServersTask?.IsCompletedSuccessfully ?? false))) && _ctx.UiShared.IconTextButton(FontAwesomeIcon.GroupArrowsRotate, "Update Download Server List"))
                {
                    _downloadServersTask = GetDownloadServerList();
                }

                if (_downloadServersTask != null && _downloadServersTask.IsCompleted &&
                    !_downloadServersTask.IsCompletedSuccessfully)
                {
                    UiSharedService.ColorTextWrapped(
                        "Failed to get download servers from service, see /xllog for more information",
                        ImGuiColors.DalamudRed);
                }

                if (_downloadServersTask != null && _downloadServersTask.IsCompleted &&
                    _downloadServersTask.IsCompletedSuccessfully)
                {
                    if (_speedTestTask == null || _speedTestTask.IsCompleted)
                    {
                        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowRight, "Start Speedtest"))
                        {
                            _speedTestTask = RunSpeedTest(_downloadServersTask.Result!,
                                _speedTestCts?.Token ?? CancellationToken.None);
                        }
                    }
                    else if (!_speedTestTask.IsCompleted)
                    {
                        UiSharedService.ColorTextWrapped("Running Speedtest to File Servers...",
                            UIColors.Get("LightlessYellow"));
                        UiSharedService.ColorTextWrapped(
                            "Please be patient, depending on usage and load this can take a while.",
                            UIColors.Get("LightlessYellow"));
                        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Ban, "Cancel speedtest"))
                        {
                            _speedTestCts?.Cancel();
                            _speedTestCts?.Dispose();
                            _speedTestCts = new();
                        }
                    }

                    if (_speedTestTask != null && _speedTestTask.IsCompleted)
                    {
                        if (_speedTestTask.Result != null && _speedTestTask.Result.Count != 0)
                        {
                            foreach (var result in _speedTestTask.Result)
                            {
                                UiSharedService.TextWrapped(result);
                            }
                        }
                        else
                        {
                            UiSharedService.ColorTextWrapped("Speedtest completed with no results",
                                UIColors.Get("LightlessYellow"));
                        }
                    }
                }
            }

            ImGuiHelpers.ScaledDummy(10);
        }
    }

    private void DrawTransferSubTabs()
    {
        _transferTabOptions[0] = new UiSharedService.TabOption<TransferSettingsSubTab>(
            "Transfers",
            TransferSettingsSubTab.Transfers,
            _ctx.ApiController.ServerState is ServerState.Connected);
        _transferTabOptions[1] = new UiSharedService.TabOption<TransferSettingsSubTab>(
            "Blocked Transfers",
            TransferSettingsSubTab.BlockedTransfers);

        UiSharedService.Tab("TransferSettingsTabs", _transferTabOptions, ref _selectedTransferTab);
        ImGuiHelpers.ScaledDummy(5);

        switch (_selectedTransferTab)
        {
            case TransferSettingsSubTab.Transfers when _ctx.ApiController.ServerState is ServerState.Connected:
                DrawUploadsTable();
                ImGui.Separator();
                DrawDownloadsTable();
                break;
            case TransferSettingsSubTab.BlockedTransfers:
                DrawBlockedTransfers();
                break;
        }
    }

    private void DrawUploadsTable()
    {
        PruneInvalidDownloads();
        var uploadsSnapshot = _ctx.FileTransferManager.GetCurrentUploadsSnapshot();
        var activeUploads = uploadsSnapshot.Count(c => !c.IsTransferred);
        var uploadSlotLimit = Math.Clamp(_ctx.ConfigService.Current.ParallelUploads, 1, 8);
        ImGui.TextUnformatted($"Uploads (slots {activeUploads}/{uploadSlotLimit})");
        if (ImGui.BeginTable("UploadsTable", 3))
        {
            ImGui.TableSetupColumn("File");
            ImGui.TableSetupColumn("Uploaded");
            ImGui.TableSetupColumn("Size");
            ImGui.TableHeadersRow();
            foreach (var transfer in uploadsSnapshot)
            {
                var color = UiSharedService.UploadColor((transfer.Transferred, transfer.Total));
                using var col = ImRaii.PushColor(ImGuiCol.Text, color);
                ImGui.TableNextColumn();
                if (transfer is UploadFileTransfer uploadTransfer)
                {
                    ImGui.TextUnformatted(uploadTransfer.LocalFile);
                }
                else
                {
                    ImGui.TextUnformatted(transfer.Hash);
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(UiSharedService.ByteToString(transfer.Transferred));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(UiSharedService.ByteToString(transfer.Total));
            }

            ImGui.EndTable();
        }
    }

    private void DrawDownloadsTable()
    {
        ImGui.TextUnformatted("Downloads");
        if (ImGui.BeginTable("DownloadsTable", 4))
        {
            ImGui.TableSetupColumn("User");
            ImGui.TableSetupColumn("Server");
            ImGui.TableSetupColumn("Files");
            ImGui.TableSetupColumn("Download");
            ImGui.TableHeadersRow();

            foreach (var transfer in _ctx.CurrentDownloads.ToArray())
            {
                var userName = transfer.Key.Name;
                foreach (var entry in transfer.Value)
                {
                    var color = UiSharedService.UploadColor((entry.Value.TransferredBytes,
                        entry.Value.TotalBytes));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(userName);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(entry.Key);
                    var col = ImRaii.PushColor(ImGuiCol.Text, color);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(entry.Value.TransferredFiles + "/" + entry.Value.TotalFiles);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(
                        UiSharedService.ByteToString(entry.Value.TransferredBytes) + "/" +
                        UiSharedService.ByteToString(entry.Value.TotalBytes));
                    ImGui.TableNextColumn();
                    col.Dispose();
                    ImGui.TableNextRow();
                }
            }

            ImGui.EndTable();
        }
    }

    private void DrawBlockedTransfers()
    {
        UiSharedService.ColorTextWrapped(
            "Files that you attempted to upload or download that were forbidden to be transferred by their creators will appear here. " +
            "If you see file paths from your drive here, then those files were not allowed to be uploaded. If you see hashes, those files were not allowed to be downloaded. " +
            "Ask your paired friend to send you the mod in question through other means, acquire the mod yourself or pester the mod creator to allow it to be sent over Lightless.",
            ImGuiColors.DalamudGrey);

        if (ImGui.BeginTable("TransfersTable", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn($"Hash/Filename");
            ImGui.TableSetupColumn($"Forbidden by");

            ImGui.TableHeadersRow();

            foreach (var item in _ctx.FileTransferOrchestrator.ForbiddenTransfers)
            {
                ImGui.TableNextColumn();
                if (item is UploadFileTransfer transfer)
                {
                    ImGui.TextUnformatted(transfer.LocalFile);
                }
                else
                {
                    ImGui.TextUnformatted(item.Hash);
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.ForbiddenBy);
            }

            ImGui.EndTable();
        }
    }

    private void PruneInvalidDownloads()
    {
        if (_ctx.CurrentDownloads.IsEmpty)
        {
            return;
        }

        foreach (var handler in _ctx.CurrentDownloads.Keys.ToList())
        {
            if (handler.Address != IntPtr.Zero && handler.GetGameObject() != null)
            {
                continue;
            }

            _ctx.CurrentDownloads.TryRemove(handler, out _);
        }
    }

    private async Task<List<string>?> RunSpeedTest(List<string> servers, CancellationToken token)
    {
        List<string> speedTestResults = [];
        foreach (var server in servers)
        {
            HttpResponseMessage? result = null;
            Stopwatch? st = null;
            try
            {
                result = await _ctx.FileTransferOrchestrator.SendRequestAsync(HttpMethod.Get,
                        new Uri(new Uri(server), "speedtest/run"), token, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);
                result.EnsureSuccessStatusCode();
                using CancellationTokenSource speedtestTimeCts = new();
                speedtestTimeCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(speedtestTimeCts.Token, token);
                long readBytes = 0;
                st = Stopwatch.StartNew();
                try
                {
                    var stream = await result.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
                    byte[] buffer = new byte[8192];
                    while (!speedtestTimeCts.Token.IsCancellationRequested)
                    {
                        var currentBytes = await stream.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
                        if (currentBytes == 0)
                            break;
                        readBytes += currentBytes;
                    }
                }
                catch (OperationCanceledException)
                {
                    _ctx.Logger.LogWarning("Speedtest to {server} cancelled", server);
                }

                st.Stop();
                _ctx.Logger.LogInformation("Downloaded {bytes} from {server} in {time}",
                    UiSharedService.ByteToString(readBytes), server, st.Elapsed);
                var bps = (long)((readBytes) / st.Elapsed.TotalSeconds);
                speedTestResults.Add($"{server}: ~{UiSharedService.ByteToString(bps)}/s");
            }
            catch (HttpRequestException ex)
            {
                if (result != null)
                {
                    var res = await result!.Content.ReadAsStringAsync().ConfigureAwait(false);
                    speedTestResults.Add($"{server}: {ex.Message} - {res}");
                }
            }
            catch (OperationCanceledException)
            {
                _ctx.Logger.LogWarning("Speedtest on {server} cancelled", server);
                speedTestResults.Add($"{server}: Cancelled by user");
            }
            catch (Exception ex)
            {
                _ctx.Logger.LogWarning(ex, "Some exception");
            }
            finally
            {
                st?.Stop();
            }
        }

        return speedTestResults;
    }

    private async Task<List<string>?> GetDownloadServerList()
    {
        try
        {
            var result = await _ctx.FileTransferOrchestrator.SendRequestAsync(HttpMethod.Get,
                    new Uri(_ctx.FileTransferOrchestrator.FilesCdnUri!, "files/downloadServers"), CancellationToken.None)
                .ConfigureAwait(false);
            result.EnsureSuccessStatusCode();
            return await JsonSerializer
                .DeserializeAsync<List<string>>(await result.Content.ReadAsStreamAsync().ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            _ctx.Logger.LogWarning("Failed to get download server list");
            throw;
        }
    }
}
