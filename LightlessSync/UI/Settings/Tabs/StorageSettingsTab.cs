using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class StorageSettingsTab
{
    private readonly SettingsContext _ctx;
    private readonly IProgress<(int, int, FileCacheEntity)> _validationProgress;
    
    private CancellationTokenSource? _validationCts;
    private Task<List<FileCacheManager.ValidationFailure>>? _validationTask;
    private (int, int, FileCacheEntity) _currentProgress;
    private bool _readClearCache = false;

    private CancellationTokenSource? _btrfsDefragCts;
    private Task? _btrfsDefragTask;
    private string? _btrfsConfigError;

    public StorageSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
        _validationProgress = new Progress<(int, int, FileCacheEntity)>(v => _currentProgress = v);
    }

    public void Draw(ref string lastTab)
    {
        lastTab = "FileCache";

        _ctx.UiShared.UnderlinedBigText("Storage", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        UiSharedService.TextWrapped(
            "Lightless stores downloaded files from paired people permanently. This is to improve loading performance and requiring less downloads. " +
            "The storage governs itself by clearing data beyond the set storage size. Please set the storage size accordingly. It is not necessary to manually clear the storage.");

        _ctx.UiShared.DrawFileScanState();
        
        DrawMonitoringStatus();
        DrawStorageInfo();
        DrawCompactorSettings();
        
        ImGuiHelpers.ScaledDummy(new Vector2(10, 10));
        ImGui.Separator();

        DrawValidationSection();
        ImGui.Separator();
        DrawClearingSection();
    }

    private void DrawMonitoringStatus()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(
            "Monitoring Penumbra Folder: " + (_ctx.CacheMonitor.PenumbraWatcher?.Path ?? "Not monitoring"));
        if (string.IsNullOrEmpty(_ctx.CacheMonitor.PenumbraWatcher?.Path))
        {
            ImGui.SameLine();
            using var id = ImRaii.PushId("penumbraMonitor");
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowsToCircle, "Try to reinitialize Monitor"))
            {
                _ctx.CacheMonitor.StartPenumbraWatcher(_ctx.IpcManager.Penumbra.ModDirectory);
            }
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Monitoring Lightless Storage Folder: " +
                              (_ctx.CacheMonitor.LightlessWatcher?.Path ?? "Not monitoring"));
        if (string.IsNullOrEmpty(_ctx.CacheMonitor.LightlessWatcher?.Path))
        {
            ImGui.SameLine();
            using var id = ImRaii.PushId("lightlessMonitor");
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowsToCircle, "Try to reinitialize Monitor"))
            {
                _ctx.CacheMonitor.StartLightlessWatcher(_ctx.ConfigService.Current.CacheFolder);
            }
        }

        if (_ctx.CacheMonitor.LightlessWatcher == null || _ctx.CacheMonitor.PenumbraWatcher == null)
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Play, "Resume Monitoring"))
            {
                _ctx.CacheMonitor.StartLightlessWatcher(_ctx.ConfigService.Current.CacheFolder);
                _ctx.CacheMonitor.StartPenumbraWatcher(_ctx.IpcManager.Penumbra.ModDirectory);
                _ctx.CacheMonitor.InvokeScan();
            }

            UiSharedService.AttachToolTip("Attempts to resume monitoring for both Penumbra and Lightless Storage. "
                                          + "Resuming the monitoring will also force a full scan to run." +
                                          Environment.NewLine
                                          + "If the button remains present after clicking it, consult /xllog for errors");
        }
        else
        {
            using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
            {
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Stop, "Stop Monitoring"))
                {
                    _ctx.CacheMonitor.StopMonitoring();
                }
            }

            UiSharedService.AttachToolTip("Stops the monitoring for both Penumbra and Lightless Storage. "
                                          + "Do not stop the monitoring, unless you plan to move the Penumbra and Lightless Storage folders, to ensure correct functionality of Lightless." +
                                          Environment.NewLine
                                          + "If you stop the monitoring to move folders around, resume it after you are finished moving the files."
                                          + UiSharedService.TooltipSeparator + "Hold CTRL to enable this button");
        }
    }

    private void DrawStorageInfo()
    {
        _ctx.UiShared.DrawCacheDirectorySetting();
        ImGui.AlignTextToFramePadding();
        if (_ctx.CacheMonitor.FileCacheSize >= 0)
        {
            ImGui.TextUnformatted(
                $"Currently utilized local storage: {UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheSize)}");

            if (_ctx.BtrfsCompressionManager.IsCompressionEnabled)
            {
                ImGui.SameLine();
                UiSharedService.ColorTextWrapped("(uncompressed size, see note below)", UIColors.Get("LightlessYellow"));
            }
        }
        else
        {
            ImGui.TextUnformatted($"Currently utilized local storage: Calculating...");
        }
        ImGui.TextUnformatted(
            $"Remaining space free on drive: {UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheDriveFree)}");
    }

    private void DrawCompactorSettings()
    {
        if (_ctx.CacheMonitor.StorageisNTFS)
        {
            DrawNTFSCompactorSettings();
            ImGui.TextUnformatted("The file compactor detected an NTFS Drive.");
        }
        else if (_ctx.CacheMonitor.StorageIsBtrfs)
        {
            DrawBtrfsCompactorSettings();
            ImGui.TextUnformatted("The file compactor detected a btrfs filesystem.");

            UiSharedService.ColorTextWrapped(
                $"Note: Root is required to read compressed file size on btrfs. Use `sudo compsize {_ctx.BtrfsCompressionManager.LinuxPath}` in a terminal to see true disk usage.",
                UIColors.Get("LightlessYellow"));

            using var tree = ImRaii.TreeNode("Linux details (for nerds)");
            if (tree)
            {
                ImGui.TextUnformatted(
                    "This manages the btrfs \"compression\" property on your storage directory for you." +
                    Environment.NewLine
                    + "If you have mount options or a parent directory with a compression property, our setting may be redundant. We do not check for these." +
                    Environment.NewLine + Environment.NewLine
                    + "Requires: btrfs-progs (for the btrfs CLI)." +
                    Environment.NewLine
                    + "(Optional) compsize package: \"compsize\" on Arch/Fedora, \"btrfs-compsize\" on Debian/Ubuntu."
                );
            }
        }
        else
        {
            ImGui.TextUnformatted("The file compactor is only available on NTFS and btrfs filesystems.");
        }
    }

    private void DrawNTFSCompactorSettings()
    {
        bool useFileCompactor = _ctx.ConfigService.Current.UseCompactor;

        if (!useFileCompactor)
        {
            UiSharedService.ColorTextWrapped(
                "Hint: To free up space when using Lightless consider enabling the File Compactor",
                UIColors.Get("LightlessYellow"));
        }

        if (ImGui.Checkbox("Use file compactor", ref useFileCompactor))
        {
            _ctx.ConfigService.Current.UseCompactor = useFileCompactor;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "The file compactor can massively reduce your saved files. It might incur a minor penalty on loading files on a slow CPU." +
            Environment.NewLine
            + "It is recommended to leave it enabled to save on space.");
        ImGui.SameLine();
        if (!_ctx.FileCompactor.MassCompactRunning)
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileArchive, "Compact all files in storage"))
            {
                _ = Task.Run(() =>
                {
                    _ctx.FileCompactor.CompactStorage(compress: true);
                    _ctx.CacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                });
            }

            UiSharedService.AttachToolTip("This will run compression on all files in your current Lightless Storage." +
                                          Environment.NewLine
                                          + "You do not need to run this manually if you keep the file compactor enabled.");
            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.File, "Decompact all files in storage"))
            {
                _ = Task.Run(() =>
                {
                    _ctx.FileCompactor.CompactStorage(compress: false);
                    _ctx.CacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                });
            }

            UiSharedService.AttachToolTip(
                "This will run decompression on all files in your current Lightless Storage.");
        }
        else
        {
            UiSharedService.ColorText($"File compactor currently running ({_ctx.FileCompactor.Progress})",
                UIColors.Get("LightlessYellow"));
        }
    }

    private void DrawBtrfsCompactorSettings()
    {
        var currentAlgo = _ctx.BtrfsCompressionManager.CurrentAlgorithm;
        bool enableCompression = _ctx.BtrfsCompressionManager.IsCompressionEnabled;

        if (!enableCompression)
        {
            UiSharedService.ColorTextWrapped(
                "Hint: To free up space when using Lightless consider enabling btrfs Compression",
                UIColors.Get("LightlessYellow"));
        }

        if (ImGui.Checkbox("Enable btrfs Compression", ref enableCompression))
        {
            _btrfsConfigError = null;
            _btrfsDefragTask = null;
            _ctx.BtrfsCompressionManager.SetEnabled(enableCompression,
                onError: err => _btrfsConfigError = err);
        }

        _ctx.UiShared.DrawHelpText(
            "Btrfs compression can massively reduce your saved files." +
            Environment.NewLine
            + "It might incur a minor penalty on loading files on a slow CPU." +
            Environment.NewLine
            + "On a fast CPU, it will improve performance in addition to saving space." +
            Environment.NewLine
            + "For most users, we strongly recommend enabling it.");

        if (!string.IsNullOrEmpty(_btrfsConfigError))
        {
            UiSharedService.ColorTextWrapped(_btrfsConfigError, UIColors.Get("DimRed"));
        }

        if (!enableCompression) return;

        var modes = new[]
        {
            BtrfsCompressionAlgorithm.Lzo,
            BtrfsCompressionAlgorithm.Zstd,
        };

        var labels = new[]
        {
            "LZO",
            "zstd (level 3)",
        };

        var tooltips = new[]
        {
            "(Recommended) ~55% storage savings. Practically free on modern CPUs.",
            "~70% storage savings. Requires more CPU.",
        };

        int selectedIndex = currentAlgo.HasValue ? Array.IndexOf(modes, currentAlgo.Value) : -1;
        if (selectedIndex < 0) selectedIndex = 0;

        ImGui.SetNextItemWidth(140 * ImGuiHelpers.GlobalScale);

        bool open = ImGui.BeginCombo("Compression algorithm", labels[selectedIndex]);

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltips[selectedIndex]);

        if (open)
        {
            for (int i = 0; i < modes.Length; i++)
            {
                bool isSelected = (i == selectedIndex);

                if (ImGui.Selectable(labels[i], isSelected))
                {
                    ApplyBtrfsCompressionConfig(modes[i]);
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(tooltips[i]);

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGuiHelpers.ScaledDummy(5);

        var defragRunning = _btrfsDefragTask != null && !_btrfsDefragTask.IsCompleted;
        if (!defragRunning)
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.FileArchive, "Compress & defrag existing files"))
            {
                _btrfsDefragCts?.Cancel();
                _btrfsDefragCts?.Dispose();
                _btrfsDefragCts = new();
                var token = _btrfsDefragCts.Token;
                _btrfsDefragTask = Task.Run(() =>
                {
                    _ctx.BtrfsCompressionManager.CompressExistingFiles(token);
                    _ctx.CacheMonitor.RecalculateFileCacheSize(token);
                }, cancellationToken: token);
            }

            UiSharedService.AttachToolTip(
                "Compress and defragment all existing files in your Lightless Storage." +
                Environment.NewLine
                + "If you do not run this, new files are still compressed automatically." +
                Environment.NewLine
                + "This is only needed to compress files that were saved before enabling compression." +
                Environment.NewLine + Environment.NewLine
                + "WARNING:" +
                Environment.NewLine
                + "If your storage directory is included in snapshots, existing snapshot data will NOT be compressed." +
                Environment.NewLine
                + "This may result in an INCREASE in storage usage, while snapshots still exist." +
                Environment.NewLine
            );
        }
        else
        {
            UiSharedService.ColorText("Compression & defragmentation running...",
                UIColors.Get("LightlessYellow"));
            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
            {
                _btrfsDefragCts?.Cancel();
            }
        }

        if (_btrfsDefragTask is { IsCompletedSuccessfully: true })
        {
            UiSharedService.ColorText("Compression & defragmentation triggered. The kernel will handle the rest. As noted below, use compsize to check disk usage if desired.",
                UIColors.Get("LightlessBlue"));
        }
        else if (_btrfsDefragTask is { IsFaulted: true })
        {
            UiSharedService.ColorTextWrapped("Compression & defragmentation failed. Check /xllog for details.",
                UIColors.Get("DimRed"));
        }
    }

    private void ApplyBtrfsCompressionConfig(BtrfsCompressionAlgorithm algorithm)
    {
        _btrfsConfigError = null;
        _btrfsDefragTask = null;
        _ctx.BtrfsCompressionManager.ApplyCompression(algorithm,
            onError: err => _btrfsConfigError = err);
    }

    private void DrawValidationSection()
    {
        if (_ctx.UiShared.MediumTreeNode("Storage Validation", UIColors.Get("LightlessYellow")))
        {
            UiSharedService.TextWrapped(
                "File Storage validation can make sure that all files in your local Lightless Storage are valid. " +
                "Run the validation before you clear the Storage for no reason. " + Environment.NewLine +
                "This operation, depending on how many files you have in your storage, can take a while and will be CPU and drive intensive.");
            using (ImRaii.Disabled(_validationTask != null && !_validationTask.IsCompleted))
            {
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Check, "Start File Storage Validation"))
                {
                    _validationCts?.Cancel();
                    _validationCts?.Dispose();
                    _validationCts = new();
                    var token = _validationCts.Token;
                    _validationTask = Task.Run(() =>
                        _ctx.FileCacheManager.ValidateLocalIntegrity(_validationProgress, token));
                }
            }

            if (_validationTask != null && !_validationTask.IsCompleted)
            {
                ImGui.SameLine();
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
                {
                    _validationCts?.Cancel();
                }
            }

            if (_validationTask != null)
            {
                using (ImRaii.PushIndent(20f))
                {
                    if (_validationTask.IsCompletedSuccessfully)
                    {
                        UiSharedService.TextWrapped(_validationTask.Result.Count > 0
                            ? $"Storage validation complete: removed {_validationTask.Result.Count} invalid files ({SettingsHelper.FormatValidationResults(_validationTask.Result)})."
                            : "Storage validation complete. No issues found.");
                    }
                    else if (_validationTask.IsCanceled)
                    {
                        UiSharedService.ColorTextWrapped(
                            "Storage validation was cancelled.",
                            UIColors.Get("LightlessYellow"));
                    }
                    else if (_validationTask.IsFaulted)
                    {
                        UiSharedService.ColorTextWrapped(
                            "Storage validation failed with an error.",
                            UIColors.Get("DimRed"));
                    }
                    else
                    {
                        UiSharedService.TextWrapped(
                            $"Storage validation is running: {_currentProgress.Item1}/{_currentProgress.Item2}");
                        if (_currentProgress.Item3 != null)
                        {
                            UiSharedService.TextWrapped($"Current item: {_currentProgress.Item3.ResolvedFilepath}");
                        }
                    }
                }
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessYellow"), 1.5f);
            ImGui.TreePop();
        }
    }

    private void DrawClearingSection()
    {
        if (_ctx.UiShared.MediumTreeNode("Storage Clearing", UIColors.Get("DimRed")))
        {
            ImGui.TextUnformatted("To clear the local storage accept the following disclaimer");
            ImGui.Indent();
            ImGui.Checkbox("##readClearCache", ref _readClearCache);
            ImGui.SameLine();
            UiSharedService.TextWrapped("I understand that: " + Environment.NewLine +
                                        "- By clearing the local storage I put the file servers of my connected service under extra strain by having to redownload all data."
                                        + Environment.NewLine + "- This is not a step to try to fix sync issues."
                                        + Environment.NewLine +
                                        "- This can make the situation of not getting other players data worse in situations of heavy file server load.");
            if (!_readClearCache)
                ImGui.BeginDisabled();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear local storage") &&
                UiSharedService.CtrlPressed() && _readClearCache)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var clearResult = await _ctx.FileCacheManager.ClearLocalCacheStorageAsync().ConfigureAwait(false);
                        _ctx.CacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                        _ctx.Logger.LogInformation(
                            "Cleared local storage entries: removedEntries={removedEntries}, deletedFiles={deletedFiles}, deletedDirectories={deletedDirectories}",
                            clearResult.RemovedEntries,
                            clearResult.DeletedFiles,
                            clearResult.DeletedDirectories);
                    }
                    catch (Exception ex)
                    {
                        _ctx.Logger.LogWarning(ex, "Failed to clear local storage");
                    }
                });
            }

            UiSharedService.AttachToolTip(
                "You normally do not need to do this. THIS IS NOT SOMETHING YOU SHOULD BE DOING TO TRY TO FIX SYNC ISSUES." +
                Environment.NewLine
                + "This will solely remove all downloaded data from all players and will require you to re-download everything again." +
                Environment.NewLine
                + "Lightless storage is self-clearing and will not surpass the limit you have set it to." +
                Environment.NewLine
                + "If you still think you need to do this hold CTRL while pressing the button.");
            if (!_readClearCache)
                ImGui.EndDisabled();
            ImGui.Unindent();

            UiSharedService.ColoredSeparator(UIColors.Get("DimRed"), 1.5f);
            ImGui.TreePop();
        }
    }
}
