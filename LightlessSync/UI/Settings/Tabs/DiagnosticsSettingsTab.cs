using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class DiagnosticsSettingsTab
{
    private readonly SettingsContext _ctx;
    private readonly IProgress<(int, int, FileCacheEntity)> _diagValidationProgress;

    private CancellationTokenSource? _diagValidationCts;
    private Task<List<FileCacheManager.ValidationFailure>>? _diagValidationTask;
    private (int, int, FileCacheEntity) _diagCurrentProgress;
    private bool _diagReadClearCache = false;
    private Task<List<string>?>? _diagDownloadServersTask = null;
    private Task<List<string>?>? _diagSpeedTestTask = null;
    private CancellationTokenSource? _diagSpeedTestCts;
    private Task<string?>? _diagnosticsReportTask = null;
    private string? _diagnosticsReportResult = null;
    private Task<string?>? _doctorTask = null;
    private string? _doctorResult = null;
    private string? _doctorStatus = null;
    private bool _diagDoctorWarning = false;

    public DiagnosticsSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
        _diagValidationProgress = new Progress<(int, int, FileCacheEntity)>(v => _diagCurrentProgress = v);
    }

    public void OnOpen()
    {
        _diagSpeedTestCts = new();
    }

    public void OnClose()
    {
        _diagDownloadServersTask = null;
        _diagSpeedTestTask = null;
        _diagSpeedTestCts?.Cancel();
        _diagSpeedTestCts?.Dispose();
        _diagSpeedTestCts = null;
    }

    public void Draw(ref string lastTab)
    {
        lastTab = "Diagnostics";

        _ctx.UiShared.UnderlinedBigText("Diagnostics", UIColors.Get("LightlessPurple"));
        ImGuiHelpers.ScaledDummy(5);
        UiSharedService.TextWrapped("This tab provides diagnostic information and tools to help troubleshoot issues.");
        ImGuiHelpers.ScaledDummy(10);

        if (_ctx.UiShared.MediumTreeNode("Basic Information", UIColors.Get("LightlessBlue")))
        {
            DrawDiagnosticsBasicInfo();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessBlue"), 1.5f);
            ImGui.TreePop();
        }

        ImGui.Separator();

        if (_ctx.UiShared.MediumTreeNode("Diagnostics Tools", UIColors.Get("LightlessPurple")))
        {
            DrawDiagnosticsReport();
            ImGuiHelpers.ScaledDummy(10);
            DrawDoctorDiag();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }

        ImGui.Separator();

        if (_ctx.UiShared.MediumTreeNode("Storage Operations", UIColors.Get("LightlessYellow")))
        {
            DrawDiagnosticsStorageValidation();
            ImGuiHelpers.ScaledDummy(10);
            DrawDiagnosticsStorageClearing();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessYellow"), 1.5f);
            ImGui.TreePop();
        }

        ImGui.Separator();

        if (_ctx.UiShared.MediumTreeNode("Network Operations", UIColors.Get("LightlessGreen")))
        {
            DrawDiagnosticsSpeedTest();
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessGreen"), 1.5f);
            ImGui.TreePop();
        }

        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);
    }

    private void DrawDiagnosticsBasicInfo()
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version!;
        var isTesting = version.Revision > 0;
        var versionString = isTesting
            ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
            : $"{version.Major}.{version.Minor}.{version.Build}";
        var versionLabel = isTesting ? "Testing" : "Stable";

        if (ImGui.BeginTable("##DiagnosticsBasicInfoTable", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Property", ImGuiTableColumnFlags.WidthFixed, 220f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            DrawTableRow("Plugin Version", $"{versionString} ({versionLabel})");
            DrawTableRow("Server Connection", _ctx.ApiController.IsConnected ? "Connected" : "Disconnected");
            if (_ctx.ApiController.IsConnected)
            {
                DrawTableRow("Server", _ctx.ServerConfigurationManager.CurrentServer?.ServerName ?? "Unknown");
                DrawTableRow("UID", _ctx.ApiController.UID ?? "Unknown");
            }

            DrawTableRow("Penumbra Mod Directory", _ctx.IpcManager.Penumbra.ModDirectory ?? "Not available");
            DrawTableRow("Lightless Storage", _ctx.ConfigService.Current.CacheFolder);
            DrawTableRow("Storage Size", _ctx.CacheMonitor.FileCacheSize >= 0
                ? UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheSize)
                : "Calculating...");
            DrawTableRow("Total Files", _ctx.CacheMonitor.TotalFilesStorage.ToString());
            DrawTableRow("Penumbra Monitor", _ctx.CacheMonitor.PenumbraWatcher?.Path ?? "Not monitoring");
            DrawTableRow("Lightless Monitor", _ctx.CacheMonitor.LightlessWatcher?.Path ?? "Not monitoring");
            DrawTableRow("File Compactor", _ctx.ConfigService.Current.UseCompactor ? "Enabled" : "Disabled");
            DrawTableRow("NTFS Storage", _ctx.CacheMonitor.StorageisNTFS ? "Yes" : "No");

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Texture Optimization");
            ImGui.TableNextColumn();
            DrawEnabledDisabledText(_ctx.PlayerPerformanceConfigService.Current.EnableUncompressedTextureCompression ||
                                    _ctx.PlayerPerformanceConfigService.Current.EnableIndexTextureDownscale ||
                                    _ctx.PlayerPerformanceConfigService.Current.EnableNonIndexTextureMipTrim);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Model Optimization");
            ImGui.TableNextColumn();
            DrawEnabledDisabledText(_ctx.PlayerPerformanceConfigService.Current.EnableModelDecimation);

            DrawTableRow("Animation Validation", _ctx.ConfigService.Current.AnimationValidationMode.ToString());

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Initial Validation Skipped");
            ImGui.TableNextColumn();
            if (_ctx.ConfigService.Current.SkippedInitialValidation)
            {
                ImGui.TextColored(UIColors.Get("DimRed"), "Yes (Support may be limited)");
            }
            else
            {
                ImGui.TextColored(UIColors.Get("LightlessGreen"), "No");
            }

            ImGui.EndTable();
        }
    }

    private static void DrawTableRow(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }

    private static void DrawEnabledDisabledText(bool enabled)
    {
        if (enabled)
        {
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Enabled");
        }
        else
        {
            ImGui.TextColored(UIColors.Get("DimRed"), "Disabled");
        }
    }

    private void DrawDiagnosticsStorageValidation()
    {
        ImGui.TextColored(UIColors.Get("LightlessYellow"), "Storage Validation");
        ImGui.Separator();
        UiSharedService.TextWrapped(
            "Validates all files in your local Lightless Storage to ensure they are valid. " +
            "Run this before clearing storage. This operation can be CPU and drive intensive.");
        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(_diagValidationTask != null && !_diagValidationTask.IsCompleted))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Check, "Start Storage Validation"))
            {
                _diagValidationCts?.Cancel();
                _diagValidationCts?.Dispose();
                _diagValidationCts = new();
                var token = _diagValidationCts.Token;
                _diagValidationTask = Task.Run(async () =>
                {
                    var result = await _ctx.FileCacheManager.ValidateLocalIntegrity(_diagValidationProgress, token);
                    if (!token.IsCancellationRequested)
                    {
                        _ctx.ConfigService.Current.SkippedInitialValidation = false;
                        _ctx.ConfigService.Save();
                    }
                    return result;
                }, token);
            }
        }

        if (_diagValidationTask != null && !_diagValidationTask.IsCompleted)
        {
            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Times, "Cancel##diagvalidation"))
            {
                _diagValidationCts?.Cancel();
            }
        }

        if (_diagValidationTask != null)
        {
            using (ImRaii.PushIndent(20f))
            {
                if (_diagValidationTask.IsCompletedSuccessfully)
                {
                    UiSharedService.TextWrapped(_diagValidationTask.Result.Count > 0
                        ? $"Validation complete: removed {_diagValidationTask.Result.Count} invalid files ({SettingsHelper.FormatValidationResults(_diagValidationTask.Result)})."
                        : "Validation complete. No issues found.");
                }
                else if (_diagValidationTask.IsCanceled)
                {
                    UiSharedService.ColorTextWrapped("Validation canceled.", ImGuiColors.DalamudYellow);
                }
                else if (_diagValidationTask.IsFaulted)
                {
                    UiSharedService.ColorTextWrapped($"Validation failed: {_diagValidationTask.Exception?.InnerException?.Message}",
                        ImGuiColors.DalamudRed);
                }
                else
                {
                    UiSharedService.ColorTextWrapped(
                        $"Validating storage: {_diagCurrentProgress.Item1}/{_diagCurrentProgress.Item2} files...",
                        UIColors.Get("LightlessYellow"));
                    if (_diagCurrentProgress.Item3 != null)
                    {
                        UiSharedService.TextWrapped($"Current: {_diagCurrentProgress.Item3.ResolvedFilepath}");
                    }
                }
            }
        }
    }

    private void DrawDiagnosticsStorageClearing()
    {
        ImGui.TextColored(UIColors.Get("DimRed"), "Storage Clearing");
        ImGui.Separator();
        ImGui.TextUnformatted("To clear the local storage, accept the following disclaimer:");
        ImGui.Indent();
        ImGui.Checkbox("##diagReadClearCache", ref _diagReadClearCache);
        ImGui.SameLine();
        UiSharedService.TextWrapped("I understand that: " + Environment.NewLine +
                                    "- By clearing storage I put extra strain on file servers by having to redownload all data."
                                    + Environment.NewLine + "- This is NOT a step to fix sync issues."
                                    + Environment.NewLine +
                                    "- This can make the situation worse during heavy server load.");

        using (ImRaii.Disabled(!_diagReadClearCache))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear Local Storage") &&
                UiSharedService.CtrlPressed() && _diagReadClearCache)
            {
                _ = Task.Run(() =>
                {
                    foreach (var file in Directory.GetFiles(_ctx.ConfigService.Current.CacheFolder))
                    {
                        try { File.Delete(file); }
                        catch (IOException) {}
                    }

                    foreach (var directory in Directory.GetDirectories(_ctx.ConfigService.Current.CacheFolder))
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) {}
                        catch (UnauthorizedAccessException) {}
                    }
                });
            }
        }

        UiSharedService.AttachToolTip(
            "WARNING: This will remove all downloaded data and require re-downloading everything." +
            Environment.NewLine + "Hold CTRL while clicking to confirm.");
        ImGui.Unindent();
    }

    private void DrawDiagnosticsSpeedTest()
    {
        ImGui.TextColored(UIColors.Get("LightlessGreen"), "Speed Test to Servers");
        ImGui.Separator();

        if (!_ctx.ApiController.IsConnected)
        {
            UiSharedService.ColorTextWrapped("You must be connected to run speed tests.", UIColors.Get("LightlessYellow"));
            return;
        }

        if ((_diagDownloadServersTask == null || ((_diagDownloadServersTask?.IsCompleted ?? false) &&
                                                  (!_diagDownloadServersTask?.IsCompletedSuccessfully ?? false))) &&
            _ctx.UiShared.IconTextButton(FontAwesomeIcon.GroupArrowsRotate, "Update Download Server List##diag"))
        {
            _diagDownloadServersTask = GetDownloadServerList();
        }

        if (_diagDownloadServersTask != null && _diagDownloadServersTask.IsCompleted && !_diagDownloadServersTask.IsCompletedSuccessfully)
        {
            UiSharedService.ColorTextWrapped("Failed to get download servers. Check /xllog for details.", ImGuiColors.DalamudRed);
        }

        if (_diagDownloadServersTask != null && _diagDownloadServersTask.IsCompleted && _diagDownloadServersTask.IsCompletedSuccessfully)
        {
            if (_diagSpeedTestTask == null || _diagSpeedTestTask.IsCompleted)
            {
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowRight, "Start Speed Test##diag"))
                {
                    _diagSpeedTestTask = RunSpeedTest(_diagDownloadServersTask.Result!,
                        _diagSpeedTestCts?.Token ?? CancellationToken.None);
                }
            }
            else if (!_diagSpeedTestTask.IsCompleted)
            {
                UiSharedService.ColorTextWrapped("Running speed test to file servers...", UIColors.Get("LightlessYellow"));
                UiSharedService.ColorTextWrapped("Please be patient, this can take a while depending on load.", UIColors.Get("LightlessYellow"));
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Ban, "Cancel Speed Test##diag"))
                {
                    _diagSpeedTestCts?.Cancel();
                    _diagSpeedTestCts?.Dispose();
                    _diagSpeedTestCts = new();
                }
            }

            if (_diagSpeedTestTask != null && _diagSpeedTestTask.IsCompleted)
            {
                if (_diagSpeedTestTask.Result != null && _diagSpeedTestTask.Result.Count != 0)
                {
                    foreach (var result in _diagSpeedTestTask.Result)
                    {
                        UiSharedService.TextWrapped(result);
                    }
                }
                else
                {
                    UiSharedService.ColorTextWrapped("Speed test completed with no results.", UIColors.Get("LightlessYellow"));
                }
            }
        }
    }

    private void DrawDiagnosticsReport()
    {
        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Diagnostics Report");
        ImGui.Separator();
        UiSharedService.TextWrapped(
            "Generates a comprehensive diagnostics report including plugin settings, configuration, " +
            "performance metrics, and trace logs from today. The report is saved as a zip file.");
        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(_diagnosticsReportTask != null && !_diagnosticsReportTask.IsCompleted))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileArchive, "Generate Diagnostics Report"))
            {
                _diagnosticsReportResult = null;
                _diagnosticsReportTask = GenerateDiagnosticsReportAsync();
            }
        }

        if (_diagnosticsReportTask != null && !_diagnosticsReportTask.IsCompleted)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.ColorText("Generating report...", UIColors.Get("LightlessYellow"));
        }

        if (_diagnosticsReportTask != null && _diagnosticsReportTask.IsCompleted)
        {
            _diagnosticsReportResult ??= _diagnosticsReportTask.Result;
            if (_diagnosticsReportResult != null)
            {
                if (_diagnosticsReportResult.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    UiSharedService.ColorTextWrapped(_diagnosticsReportResult, UIColors.Get("DimRed"));
                }
                else
                {
                    UiSharedService.ColorTextWrapped(_diagnosticsReportResult, UIColors.Get("LightlessGreen"));
                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FolderOpen, "Open Location"))
                    {
                        try
                        {
                            var dir = Path.GetDirectoryName(_diagnosticsReportResult.Replace("Report saved to: ", ""));
                            if (!string.IsNullOrEmpty(dir))
                                Process.Start("explorer.exe", dir);
                        }
                        catch {}
                    }
                }
            }
        }
    }

    private void DrawDoctorDiag()
    {
        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Doctor Diag");
        ImGui.Separator();
        UiSharedService.TextWrapped(
            "Runs storage validation and speed test automatically, then generates a full diagnostics report " +
            "with the results included.");
        ImGuiHelpers.ScaledDummy(5);

        UiSharedService.ColorTextWrapped(
            "WARNING: This will run storage validation which is CPU/disk intensive, and network speed tests.",
            UIColors.Get("DimRed"));
        ImGui.Checkbox("##diagReadDoctorWarning", ref _diagDoctorWarning);
        ImGui.SameLine();
        ImGui.TextUnformatted("I understand and want to proceed");
        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(!_diagDoctorWarning || (_doctorTask != null && !_doctorTask.IsCompleted)))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.UserMd, "Run Doctor Diag"))
            {
                _doctorResult = null;
                _doctorStatus = null;
                _doctorTask = RunDoctorAsync();
            }
        }

        if (_doctorTask != null && !_doctorTask.IsCompleted)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.ColorText(_doctorStatus ?? "Starting doctor...", UIColors.Get("LightlessYellow"));
        }

        if (_doctorTask != null && _doctorTask.IsCompleted)
        {
            _doctorResult ??= _doctorTask.Result;
            if (_doctorResult != null)
            {
                if (_doctorResult.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    UiSharedService.ColorTextWrapped(_doctorResult, UIColors.Get("DimRed"));
                }
                else
                {
                    UiSharedService.ColorTextWrapped(_doctorResult, UIColors.Get("LightlessGreen"));
                    if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FolderOpen, "Open Location##doctor"))
                    {
                        try
                        {
                            var dir = Path.GetDirectoryName(_doctorResult.Replace("Doctor completed. Report saved to: ", ""));
                            if (!string.IsNullOrEmpty(dir))
                                Process.Start("explorer.exe", dir);
                        }
                        catch {}
                    }
                }
            }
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

    private async Task<string?> GenerateDiagnosticsReportAsync(string? doctorResultsPath = null)
    {
        try
        {
            var configDir = Path.GetDirectoryName(_ctx.ConfigService.ConfigurationPath) ?? Environment.CurrentDirectory;
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            var reportFileName = $"lightless_diagnostics_{timestamp}.json";
            var reportPath = Path.Combine(configDir, reportFileName);
            var zipFileName = $"lightless_diagnostics_{timestamp}.zip";
            var zipPath = Path.Combine(configDir, zipFileName);

            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version!;
            var isTesting = version.Revision > 0;
            var versionString = isTesting
                ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                : $"{version.Major}.{version.Minor}.{version.Build}";

            var wasPerformanceLoggingEnabled = _ctx.ConfigService.Current.LogPerformance;
            if (!wasPerformanceLoggingEnabled)
            {
                _ctx.ConfigService.Current.LogPerformance = true;
                _ctx.ConfigService.Save();
                await Task.Delay(1000).ConfigureAwait(false);
            }

            var performanceMetrics = _ctx.PerformanceCollector.GetPerformanceStatsText(60);

            if (!wasPerformanceLoggingEnabled)
            {
                _ctx.ConfigService.Current.LogPerformance = false;
                _ctx.ConfigService.Save();
            }

            var report = new Dictionary<string, object?>
            {
                ["generatedAt"] = DateTime.Now.ToString("O", CultureInfo.InvariantCulture),
                ["uid"] = _ctx.ApiController.IsConnected ? _ctx.ApiController.UID : "Not connected",
                ["pluginVersion"] = versionString,
                ["pluginVersionType"] = isTesting ? "Testing" : "Stable",
                ["activeDalamudPlugins"] = GetActiveDalamudPlugins(),
                ["lightlessFileStorageLocation"] = _ctx.ConfigService.Current.CacheFolder,
                ["lightlessFileStorageSize"] = UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheSize),
                ["lightlessFileStorageSizeBytes"] = _ctx.CacheMonitor.FileCacheSize,
                ["totalFilesInCache"] = _ctx.CacheMonitor.TotalFilesStorage,
                ["textureOptimizationSettings"] = new Dictionary<string, object>
                {
                    ["enableUncompressedTextureCompression"] = _ctx.PlayerPerformanceConfigService.Current.EnableUncompressedTextureCompression,
                    ["enableIndexTextureDownscale"] = _ctx.PlayerPerformanceConfigService.Current.EnableIndexTextureDownscale,
                    ["enableNonIndexTextureMipTrim"] = _ctx.PlayerPerformanceConfigService.Current.EnableNonIndexTextureMipTrim,
                    ["textureDownscaleMaxDimension"] = _ctx.PlayerPerformanceConfigService.Current.TextureDownscaleMaxDimension,
                    ["onlyDownscaleUncompressedTextures"] = _ctx.PlayerPerformanceConfigService.Current.OnlyDownscaleUncompressedTextures,
                    ["skipUncompressedTextureCompressionMipMaps"] = _ctx.PlayerPerformanceConfigService.Current.SkipUncompressedTextureCompressionMipMaps,
                    ["keepOriginalTextureFiles"] = _ctx.PlayerPerformanceConfigService.Current.KeepOriginalTextureFiles,
                    ["skipTextureDownscaleForPreferredPairs"] = _ctx.PlayerPerformanceConfigService.Current.SkipTextureDownscaleForPreferredPairs
                },
                ["modelOptimizationSettings"] = new Dictionary<string, object>
                {
                    ["enableModelDecimation"] = _ctx.PlayerPerformanceConfigService.Current.EnableModelDecimation,
                    ["modelDecimationTriangleThreshold"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationTriangleThreshold,
                    ["modelDecimationTargetRatio"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationTargetRatio,
                    ["modelDecimationNormalizeTangents"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationNormalizeTangents,
                    ["modelDecimationAvoidBodyIntersection"] = _ctx.PlayerPerformanceConfigService.Current.ModelDecimationAvoidBodyIntersection,
                    ["keepOriginalModelFiles"] = _ctx.PlayerPerformanceConfigService.Current.KeepOriginalModelFiles,
                    ["skipModelDecimationForPreferredPairs"] = _ctx.PlayerPerformanceConfigService.Current.SkipModelDecimationForPreferredPairs
                },
                ["storageSettings"] = new Dictionary<string, object>
                {
                    ["maxLocalCacheInGiB"] = _ctx.ConfigService.Current.MaxLocalCacheInGiB,
                    ["useCompactor"] = _ctx.ConfigService.Current.UseCompactor,
                    ["storageIsNTFS"] = _ctx.CacheMonitor.StorageisNTFS,
                    ["storageIsBtrfs"] = _ctx.CacheMonitor.StorageIsBtrfs,
                    ["skippedInitialValidation"] = _ctx.ConfigService.Current.SkippedInitialValidation,
                    ["lastValidatedVersion"] = _ctx.ConfigService.Current.LastValidatedVersion
                },
                ["animationSettings"] = new Dictionary<string, object>
                {
                    ["animationValidationMode"] = _ctx.ConfigService.Current.AnimationValidationMode.ToString(),
                    ["animationAllowOneBasedShift"] = _ctx.ConfigService.Current.AnimationAllowOneBasedShift,
                    ["animationAllowNeighborIndexTolerance"] = _ctx.ConfigService.Current.AnimationAllowNeighborIndexTolerance
                },
                ["pairListSettings"] = new Dictionary<string, object>
                {
                    ["showVisiblePairsGreenEye"] = _ctx.ConfigService.Current.ShowVisiblePairsGreenEye,
                    ["showVisibleUsersSeparately"] = _ctx.ConfigService.Current.ShowVisibleUsersSeparately,
                    ["showOfflineUsersSeparately"] = _ctx.ConfigService.Current.ShowOfflineUsersSeparately,
                    ["preferNotesOverNamesForVisible"] = _ctx.ConfigService.Current.PreferNotesOverNamesForVisible,
                    ["showSyncshellUsersInVisible"] = _ctx.ConfigService.Current.ShowSyncshellUsersInVisible,
                    ["groupUpSyncshells"] = _ctx.ConfigService.Current.GroupUpSyncshells
                },
                ["lightfinderSettings"] = new Dictionary<string, object>
                {
                    ["lightfinderAutoEnableOnConnect"] = _ctx.ConfigService.Current.LightfinderAutoEnableOnConnect,
                    ["lightfinderLabelRenderer"] = _ctx.ConfigService.Current.LightfinderLabelRenderer.ToString(),
                    ["lightfinderLabelShowOwn"] = _ctx.ConfigService.Current.LightfinderLabelShowOwn,
                    ["lightfinderLabelShowPaired"] = _ctx.ConfigService.Current.LightfinderLabelShowPaired,
                    ["lightfinderLabelShowHidden"] = _ctx.ConfigService.Current.LightfinderLabelShowHidden,
                    ["syncshellFinderEnabled"] = _ctx.ConfigService.Current.SyncshellFinderEnabled
                },
                ["performanceMetrics"] = performanceMetrics
            };

            if (!string.IsNullOrEmpty(doctorResultsPath) && File.Exists(doctorResultsPath))
            {
                report["doctorResults"] = await File.ReadAllTextAsync(doctorResultsPath).ConfigureAwait(false);
            }

            var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
            var reportJson = JsonSerializer.Serialize(report, jsonOptions);
            await File.WriteAllTextAsync(reportPath, reportJson).ConfigureAwait(false);

            var traceDir = Path.Combine(configDir, "tracelog");
            var today = DateTime.Now.Date;

            await using (var zipStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
            {
                using var archive = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Create);

                var reportEntry = archive.CreateEntry(reportFileName);
                await using (var entryStream = reportEntry.Open())
                {
                    var reportBytes = Encoding.UTF8.GetBytes(reportJson);
                    await entryStream.WriteAsync(reportBytes).ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(doctorResultsPath) && File.Exists(doctorResultsPath))
                {
                    var doctorEntry = archive.CreateEntry(Path.GetFileName(doctorResultsPath));
                    await using (var entryStream = doctorEntry.Open())
                    {
                        var doctorBytes = await File.ReadAllBytesAsync(doctorResultsPath).ConfigureAwait(false);
                        await entryStream.WriteAsync(doctorBytes).ConfigureAwait(false);
                    }
                }

                if (Directory.Exists(traceDir))
                {
                    foreach (var logFile in Directory.GetFiles(traceDir, "*.log"))
                    {
                        var fileInfo = new FileInfo(logFile);
                        if (fileInfo.LastWriteTime.Date == today)
                        {
                            try
                            {
                                var entry = archive.CreateEntry($"tracelog/{fileInfo.Name}");
                                await using var entryStream = entry.Open();
                                await using var fileStream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                await fileStream.CopyToAsync(entryStream).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _ctx.Logger.LogWarning(ex, "Could not include log file {File} in diagnostics", logFile);
                            }
                        }
                    }
                }
            }

            try { File.Delete(reportPath); } catch {}

            return $"Report saved to: {zipPath}";
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogError(ex, "Failed to generate diagnostics report");
            return $"Error generating report: {ex.Message}";
        }
    }

    private List<string> GetActiveDalamudPlugins()
    {
        try
        {
            return _ctx.PluginInterface.InstalledPlugins
                .Where(p => p.IsLoaded)
                .Select(p => $"{p.Name} ({p.Version})")
                .OrderBy(p => p)
                .ToList();
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogWarning(ex, "Failed to get installed plugins list");
            return ["Unable to retrieve plugin list"];
        }
    }

    private async Task<string?> RunDoctorAsync()
    {
        try
        {
            var configDir = Path.GetDirectoryName(_ctx.ConfigService.ConfigurationPath) ?? Environment.CurrentDirectory;
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            var doctorResultsPath = Path.Combine(configDir, $"lls_doctor_results_{timestamp}.txt");
            var sb = new StringBuilder();

            sb.AppendLine("========================================");
            sb.AppendLine("LIGHTLESS SYNC - DOCTOR DIAG");
            sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine("========================================");
            sb.AppendLine();

            _doctorStatus = "[1/4] Running storage validation...";
            sb.AppendLine("=== STORAGE VALIDATION ===");
            try
            {
                using var validationCts = new CancellationTokenSource();
                var validationProgress = new Progress<(int current, int total, FileCacheEntity entity)>(p =>
                {
                    _doctorStatus = $"[1/4] Validating storage: {p.current}/{p.total} files...";
                });
                var validationResult = await Task.Run(() =>
                    _ctx.FileCacheManager.ValidateLocalIntegrity(validationProgress, validationCts.Token)).ConfigureAwait(false);

                if (validationResult.Count > 0)
                {
                    sb.AppendLine($"Result: Removed {validationResult.Count} invalid files");
                    sb.AppendLine($"Details: {SettingsHelper.FormatValidationResults(validationResult)}");
                }
                else
                {
                    sb.AppendLine("Result: No issues found");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Result: Error - {ex.Message}");
            }
            sb.AppendLine();

            _doctorStatus = "[2/4] Rebuilding file cache index...";
            sb.AppendLine("=== FILE CACHE INDEX REBUILD ===");
            try
            {
                var rebuildProgress = new Progress<(int current, int total, string? currentFile)>(p =>
                {
                    _doctorStatus = $"[2/4] Rebuilding cache index: {p.current}/{p.total} files...";
                });

                var rebuildResult = await _ctx.FileCacheManager.RebuildFromCacheFolderAsync(rebuildProgress).ConfigureAwait(false);

                sb.AppendLine("--- Before Deletion ---");
                sb.AppendLine($"FileCache.csv Size: {UiSharedService.ByteToString(rebuildResult.OldFileSize)} ({rebuildResult.OldFileSize} bytes)");
                sb.AppendLine($"FileCache.csv Entries: {rebuildResult.OldEntryCount}");
                sb.AppendLine();

                if (rebuildResult.Success)
                {
                    sb.AppendLine($"Result: Rebuild successful");
                }
                else
                {
                    sb.AppendLine($"Result: Rebuild failed - {rebuildResult.Error}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Result: Error - {ex.Message}");
            }
            sb.AppendLine();

            _doctorStatus = "[3/4] Running speed test...";
            sb.AppendLine("=== SPEED TEST ===");
            try
            {
                if (_ctx.ApiController.IsConnected)
                {
                    _doctorStatus = "[3/4] Fetching server list...";
                    var servers = await GetDownloadServerList().ConfigureAwait(false);
                    if (servers != null && servers.Count > 0)
                    {
                        _doctorStatus = $"[3/4] Running speed test on {servers.Count} servers...";
                        using var speedTestCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                        var speedResults = await RunSpeedTest(servers, speedTestCts.Token).ConfigureAwait(false);
                        if (speedResults != null && speedResults.Count > 0)
                        {
                            foreach (var result in speedResults)
                            {
                                sb.AppendLine(result);
                            }
                        }
                        else
                        {
                            sb.AppendLine("Result: No speed test results");
                        }
                    }
                    else
                    {
                        sb.AppendLine("Result: No download servers found");
                    }
                }
                else
                {
                    sb.AppendLine("Result: Skipped - not connected to service");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"Result: Error - {ex.Message}");
            }
            sb.AppendLine();

            sb.AppendLine("========================================");
            sb.AppendLine("END OF DOCTOR RESULTS");
            sb.AppendLine("========================================");

            _doctorStatus = "[4/4] Generating diagnostics report...";
            await File.WriteAllTextAsync(doctorResultsPath, sb.ToString()).ConfigureAwait(false);

            _doctorStatus = "[4/4] Packaging report with logs...";
            var reportResult = await GenerateDiagnosticsReportAsync(doctorResultsPath).ConfigureAwait(false);

            try { File.Delete(doctorResultsPath); } catch {}

            _doctorStatus = null;
            return reportResult?.Replace("Report saved to:", "Doctor completed. Report saved to:");
        }
        catch (Exception ex)
        {
            _ctx.Logger.LogError(ex, "Failed to run all-in-one doctor");
            return $"Error running doctor: {ex.Message}";
        }
    }
}
