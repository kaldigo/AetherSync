using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using LightlessSync.UI.FreyjaUI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class StorageSettingsTab
{
    private readonly SettingsContext _ctx;
    private readonly IProgress<(int, int, FileCacheEntity)> _validationProgress;
    private string? _storageScrollTarget = null;
    private string? _storageOpenTreeTarget = null;
    
    private CancellationTokenSource? _validationCts;
    private Task<List<FileCacheManager.ValidationFailure>>? _validationTask;
    private (int, int, FileCacheEntity) _currentProgress;
    private bool _readClearCache = false;

    private CancellationTokenSource? _btrfsDefragCts;
    private Task? _btrfsDefragTask;
    private string? _btrfsConfigError;

#if DEBUG
    private bool _debugForceBtrfsManualInstructions;
#endif

    private static readonly string[] _sectionOrder =
    [
        "Monitoring",
        "Storage Info",
        "Compaction",
        "Storage Validation",
        "Storage Clearing",
    ];

    private static readonly InfoCalloutStyle _settingsCardInfoCalloutStyle = new()
    {
        TopSpacing = 0f,
        BottomSpacing = 0f,
        PaddingX = 14f,
        PaddingY = 12f,
    };

    private static readonly (BtrfsCompressionAlgorithm Algo, string Label, string Detail)[] _btrfsCompressionOptions =
    [
        (BtrfsCompressionAlgorithm.None, "Off",            "No compression. Uses more disk space."),
        (BtrfsCompressionAlgorithm.Lzo,  "LZO",            "~55% storage savings. Practically free on modern CPUs. (Recommended)"),
        (BtrfsCompressionAlgorithm.Zstd, "zstd (level 3)", "~70% storage savings. Requires more CPU."),
    ];

    public StorageSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
        _validationProgress = new Progress<(int, int, FileCacheEntity)>(v => _currentProgress = v);
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Monitoring" => "file cache watcher monitor penumbra folder storage scan",
            "Storage Info" => "file cache storage size folder disk free limit usage",
            "Compaction" => "compact compaction btrfs ntfs compression disk space",
            "Storage Validation" => "validate validation integrity hash missing corrupt storage cache",
            "Storage Clearing" => "clear delete cleanup prune cache storage",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Monitoring" =>
            [
                SettingsSearchTarget.ForSection("Monitoring", "Penumbra folder monitor", "penumbra watcher folder monitoring"),
                SettingsSearchTarget.ForSection("Monitoring", "Lightless storage folder monitor", "lightless cache watcher storage monitor"),
            ],
            "Storage Info" =>
            [
                SettingsSearchTarget.ForSection("Storage Info", "Cache directory", "cache folder directory path storage"),
                SettingsSearchTarget.ForSection("Storage Info", "Currently utilized local storage", "cache size used local storage"),
                SettingsSearchTarget.ForSection("Storage Info", "Remaining space free on drive", "free disk drive space storage"),
            ],
            "Compaction" =>
            [
                SettingsSearchTarget.ForSection("Compaction", "Use file compactor", "ntfs compression compactor save disk space"),
                SettingsSearchTarget.ForSection("Compaction", "Compact all files in storage", "compress compact all files storage"),
                SettingsSearchTarget.ForSection("Compaction", "Decompact all files in storage", "decompress decompact all files storage"),
            ],
            "Storage Validation" =>
            [
                SettingsSearchTarget.ForSection("Storage Validation", "Start File Storage Validation", "validate storage integrity hash corrupt missing"),
                SettingsSearchTarget.ForSection("Storage Validation", "Cancel storage validation", "cancel validation running storage"),
                SettingsSearchTarget.ForSection("Storage Validation", "Storage validation progress", "validation progress current item invalid files"),
            ],
            "Storage Clearing" =>
            [
                SettingsSearchTarget.ForSection("Storage Clearing", "Clear local storage", "clear delete local storage cache files"),
                SettingsSearchTarget.ForSection("Storage Clearing", "Storage clearing disclaimer", "clear cache"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _storageOpenTreeTarget = label;
        _storageScrollTarget = label;
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        lastTab = "FileCache";

        var section = ResolveSection(unifiedSection);
        var accent = GetSectionColor(section);
        _ctx.DrawSearchHighlightHeader(section, section, accent);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X );
        ImGui.TextUnformatted("Lightless stores downloaded files from paired people permanently. This is to improve loading performance and requiring less downloads. " +
            "The storage governs itself by clearing data beyond the set storage size. Please set the storage size accordingly. It is not necessary to manually clear the storage.");
        ImGui.PopTextWrapPos();
        ImGuiHelpers.ScaledDummy(5);
        _ctx.UiShared.DrawFileScanState();
        ImGuiHelpers.ScaledDummy(10);

        switch (section)
        {
            case "Monitoring":
                DrawMonitoringStatus();
                break;
            case "Storage Info":
                DrawStorageInfo();
                break;
            case "Compaction":
                DrawCompactorSettings();
                break;
            case "Storage Validation":
                DrawValidationSection();
                break;
            case "Storage Clearing":
                DrawClearingSection();
                break;
        }
    }

    private static string ResolveSection(string? unifiedSection)
        => _sectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : _sectionOrder[0];

    private static Vector4 GetSectionColor(string section)
        => section switch
        {
            "Storage Validation" => UIColors.Get("LightlessYellow"),
            "Storage Clearing" => UIColors.Get("DimRed"),
            _ => UIColors.Get("LightlessPurple"),
        };

    private void DrawMonitoringStatus()
    {
        const string title = "Monitoring";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Monitoring Penumbra Folder: " + (_ctx.CacheMonitor.PenumbraWatcher?.Path ?? "Not monitoring"));
        if (string.IsNullOrEmpty(_ctx.CacheMonitor.PenumbraWatcher?.Path))
        {
            ImGui.SameLine();
            using var id = ImRaii.PushId("penumbraMonitor");
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowsToCircle, "Try to reinitialize Monitor"))
            {
                _ctx.CacheMonitor.StartPenumbraWatcher(_ctx.IpcManager.Penumbra.ModDirectory);
            }
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Monitoring Lightless Storage Folder: " + (_ctx.CacheMonitor.LightlessWatcher?.Path ?? "Not monitoring"));
        if (string.IsNullOrEmpty(_ctx.CacheMonitor.LightlessWatcher?.Path))
        {
            ImGui.SameLine();
            using var id = ImRaii.PushId("lightlessMonitor");
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.ArrowsToCircle, "Try to reinitialize Monitor"))
            {
                _ctx.CacheMonitor.StartLightlessWatcher(_ctx.ConfigService.Current.CacheFolder);
            }
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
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

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, 
            "Lightless monitors these folders to automatically track file changes and update the cache.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawStorageInfo()
    {
        const string title = "Storage Info";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        _ctx.UiShared.DrawCacheDirectorySetting(layout.ContentWidth, layout.ContentStartX);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.TextUnformatted($"Remaining space free on drive: {UiSharedService.ByteToString(_ctx.CacheMonitor.FileCacheDriveFree)}");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawCompactorSettings()
    {
        if (_ctx.CacheMonitor.StorageisNTFS)
        {
            DrawNTFSCompactorSettings();
        }
        else if (_ctx.CacheMonitor.StorageIsBtrfs)
        {
            DrawBtrfsCompactorSettings();
        }
        else
        {
            const string title = "Compaction";
            var accent = UIColors.Get("LightlessBlue");
            var layout = BeginSettingsCard(title);
            SetCardContentStart(layout.ContentStartX);
            ImGui.TextUnformatted("The file compactor is only available on NTFS and btrfs filesystems.");
            EndSettingsCard(title, accent, layout);
        }
    }

    private void DrawNTFSCompactorSettings()
    {
        const string title = "NTFS Compaction";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        bool useFileCompactor = _ctx.ConfigService.Current.UseCompactor;

        if (!useFileCompactor)
        {
            SetCardContentStart(layout.ContentStartX);
            UiSharedService.ColorTextWrapped("Hint: To free up space when using Lightless consider enabling the File Compactor", UIColors.Get("LightlessYellow"));
            AddSettingsCardSectionSpacing(layout.ContentStartX);
        }

        DrawNestedToggleRow(layout.ContentStartX, "##useFileCompactor", "Use file compactor", ref useFileCompactor, value => 
        {
            _ctx.ConfigService.Current.UseCompactor = value;
            _ctx.ConfigService.Save();
        });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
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
            UiSharedService.AttachToolTip("This will run decompression on all files in your current Lightless Storage.");
        }
        else
        {
            UiSharedService.ColorText($"File compactor currently running ({_ctx.FileCompactor.Progress})", UIColors.Get("LightlessYellow"));
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, 
            "The file compactor can massively reduce your saved files. It might incur a minor penalty on loading files on a slow CPU.",
            "It is recommended to leave it enabled to save on space.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawBtrfsCompactorSettings()
    {
#if DEBUG
        ImGui.Checkbox("[DEBUG] Force manual-instructions view", ref _debugForceBtrfsManualInstructions);
        if (_debugForceBtrfsManualInstructions)
        {
            DrawBtrfsManualInstructions();
            return;
        }
#endif

        if (!_ctx.BtrfsCompressionManager.IsCliAvailable)
        {
            DrawBtrfsManualInstructions();
            return;
        }

        var currentAlgo = _ctx.BtrfsCompressionManager.CurrentAlgorithm;
        var activeAlgoForAccent = currentAlgo ?? BtrfsCompressionAlgorithm.None;

        const string title = "Btrfs Compaction";
        var accent = GetBtrfsCompressionColor(activeAlgoForAccent);
        var layout = BeginSettingsCard(title);

        UiSharedService.TextWrapped("Compress files in your Lightless Storage using btrfs filesystem compression. Reduces disk usage significantly.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);

        int selectedIndex = currentAlgo.HasValue
            ? Array.FindIndex(_btrfsCompressionOptions, o => o.Algo == currentAlgo.Value)
            : -1;

        var cardOptions = _btrfsCompressionOptions
            .Select(o => new RadioCardOption(o.Label, o.Detail, GetBtrfsCompressionColor(o.Algo)))
            .ToArray();

        var newIndex = RadioCardGroup.Draw("##BtrfsCompression", cardOptions, selectedIndex, layout.ContentWidth);
        if (newIndex >= 0)
        {
            ApplyBtrfsCompressionConfig(_btrfsCompressionOptions[newIndex].Algo);
        }

        if (!string.IsNullOrEmpty(_btrfsConfigError))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            UiSharedService.ColorTextWrapped(_btrfsConfigError, UIColors.Get("DimRed"));
        }

        bool hasActiveAlgo = currentAlgo is not null and not BtrfsCompressionAlgorithm.None;
        if (hasActiveAlgo)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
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
                    "Compress and defragment all existing files in your Lightless Storage." + Environment.NewLine
                    + "If you do not run this, new files are still compressed automatically." + Environment.NewLine
                    + "This is only needed to compress files that were saved before enabling compression." + Environment.NewLine + Environment.NewLine
                    + "WARNING:" + Environment.NewLine
                    + "If your storage directory is included in snapshots, existing snapshot data will NOT be compressed." + Environment.NewLine
                    + "This may result in an INCREASE in storage usage, while snapshots still exist.");
            }
            else
            {
                UiSharedService.ColorText("Compression & defragmentation running...", UIColors.Get("LightlessYellow"));
                ImGui.SameLine();
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Times, "Cancel")) _btrfsDefragCts?.Cancel();
            }

            if (_btrfsDefragTask is { IsCompletedSuccessfully: true })
            {
                AddSettingsCardSectionSpacing(layout.ContentStartX);
                UiSharedService.ColorTextWrapped(
                    "Compression & defragmentation triggered. The kernel will handle the rest. As noted below, use compsize to check disk usage if desired.",
                    UIColors.Get("LightlessBlue"));
            }
            else if (_btrfsDefragTask is { IsFaulted: true })
            {
                AddSettingsCardSectionSpacing(layout.ContentStartX);
                UiSharedService.ColorTextWrapped("Compression & defragmentation failed. Check /xllog for details.", UIColors.Get("DimRed"));
            }
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        var linuxPath = _ctx.BtrfsCompressionManager.LinuxPath ?? "<path>";
        UiSharedService.ColorTextWrapped(
            $"Note: Root is required to read compressed file size on btrfs. Use `sudo compsize {linuxPath}` in a terminal to see true disk usage.",
            UIColors.Get("LightlessYellow"));

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth,
            "Btrfs compression can massively reduce your saved files.",
            "It might incur a minor penalty on loading files on a slow CPU. On a fast CPU, it will improve performance in addition to saving space.",
            "For most users, we strongly recommend enabling it.");

        using var tree = ImRaii.TreeNode("Linux details (for nerds)");
        if (tree)
        {
            ImGui.TextUnformatted(
                "This manages the btrfs \"compression\" property on your storage directory for you." + Environment.NewLine
                + "If you have mount options or a parent directory with a compression property, our setting may be redundant. We do not check for these." + Environment.NewLine + Environment.NewLine
                + "Requires: btrfs-progs (for the btrfs CLI)." + Environment.NewLine
                + "(Optional) compsize package: \"compsize\" on Arch/Fedora, \"btrfs-compsize\" on Debian/Ubuntu.");
        }

        EndSettingsCard(title, accent, layout);
    }

    private void DrawBtrfsManualInstructions()
    {
        const string title = "Manual Btrfs Info";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);
        SetCardContentStart(layout.ContentStartX);

        var status = _ctx.BtrfsCompressionManager.CliStatus;
        var path = _ctx.BtrfsCompressionManager.LinuxPath ?? "<path>";

        switch (status)
        {
            case BtrfsCliStatus.NotFound:
                UiSharedService.ColorTextWrapped(
                    "Lightless detected a btrfs filesystem but can't find the btrfs command. This is common in sandboxed environments (Flatpak, etc.).",
                    UIColors.Get("LightlessYellow"));
                break;
            case BtrfsCliStatus.NotPermitted:
                UiSharedService.ColorTextWrapped(
                    "Lightless detected a btrfs filesystem but doesn't have permission to run btrfs tools.",
                    UIColors.Get("LightlessYellow"));
                break;
            case BtrfsCliStatus.Failed:
                UiSharedService.ColorTextWrapped(
                    "Lightless detected a btrfs filesystem but the btrfs CLI returned an unexpected error.",
                    UIColors.Get("DimRed"));
                if (!string.IsNullOrEmpty(_ctx.BtrfsCompressionManager.FailureDetail))
                {
                    UiSharedService.ColorTextWrapped(
                        $"Error: {_ctx.BtrfsCompressionManager.FailureDetail}",
                        UIColors.Get("DimRed"));
                }
                break;
            default:
                UiSharedService.ColorTextWrapped(
                    "Lightless detected a btrfs filesystem but cannot manage compression automatically.",
                    UIColors.Get("LightlessYellow"));
                break;
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.TextUnformatted("You can manage compression manually in a terminal:");
        ImGuiHelpers.ScaledDummy(3);

        ImGui.Indent();

        ImGui.TextUnformatted("Enable compression (lzo (recommended), ~55% storage savings, practically free on modern CPUs):");
        UiSharedService.ColorTextWrapped($"  btrfs property set {path} compression lzo", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(2);

        ImGui.TextUnformatted("Or use zstd (~70% storage savings, requires more CPU):");
        UiSharedService.ColorTextWrapped($"  btrfs property set {path} compression zstd", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(2);

        ImGui.TextUnformatted("Disable compression:");
        UiSharedService.ColorTextWrapped($"  btrfs property set {path} compression none", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        ImGui.TextUnformatted("Compress existing files in-place:");
        UiSharedService.ColorTextWrapped($"  btrfs filesystem defragment -r -clzo {path}", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(2);

        UiSharedService.ColorTextWrapped(
            "Note: Defrag creates new extents, which breaks btrfs snapshots (reflinks) for affected files. " +
            "If you rely on snapshots for backup, defragmented files will take full space in both the snapshot and the current subvolume.",
            UIColors.Get("LightlessYellow"));
        ImGuiHelpers.ScaledDummy(5);

        ImGui.TextUnformatted("Check actual disk usage (requires compsize):");
        UiSharedService.ColorTextWrapped($"  sudo compsize {path}", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        ImGui.TextUnformatted("Install tools:");
        UiSharedService.ColorTextWrapped(
            "  Arch:          pacman -S btrfs-progs compsize" + Environment.NewLine +
            "  Fedora:        dnf install btrfs-progs compsize" + Environment.NewLine +
            "  Debian/Ubuntu: apt install btrfs-progs btrfs-compsize",
            UIColors.Get("LightlessBlue"));

        ImGui.Unindent();

        EndSettingsCard(title, accent, layout);
    }

    private void DrawValidationSection()
    {
        const string title = "Storage Validation";
        var accent = UIColors.Get("LightlessYellow");
        var style = new SettingsCardStyle
        {
            BackgroundColor = new Vector4(0.12f, 0.11f, 0.06f, 0.97f),
            HeaderBackgroundColor = new Vector4(0.38f, 0.32f, 0.10f, 0.98f),
            BorderColor = new Vector4(0.92f, 0.85f, 0.35f, 1.0f),
            HeaderDividerColor = new Vector4(0.72f, 0.65f, 0.25f, 1.0f),
            BodyThemeBlend = 0f,
            HeaderThemeBlend = 0f,
            BorderAlpha = 0.52f,
            HeaderDividerAlpha = 0.36f,
        };

        var layout = BeginSettingsCard(title, style);

        SetCardContentStart(layout.ContentStartX);
        using (ImRaii.Disabled(_validationTask != null && !_validationTask.IsCompleted))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Check, "Start File Storage Validation"))
            {
                _validationCts?.Cancel();
                _validationCts?.Dispose();
                _validationCts = new();
                var token = _validationCts.Token;
                _validationTask = Task.Run(() => _ctx.FileCacheManager.ValidateLocalIntegrity(_validationProgress, token));
            }
        }

        if (_validationTask != null && !_validationTask.IsCompleted)
        {
            ImGui.SameLine();
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Times, "Cancel")) _validationCts?.Cancel();
        }

        if (_validationTask != null)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            if (_validationTask.IsCompletedSuccessfully)
            {
                UiSharedService.TextWrapped(_validationTask.Result.Count > 0
                    ? $"Storage validation complete: removed {_validationTask.Result.Count} invalid files."
                    : "Storage validation complete. No issues found.");
            }
            else if (_validationTask.IsCanceled)
            {
                UiSharedService.ColorTextWrapped("Storage validation was cancelled.", UIColors.Get("LightlessYellow"));
            }
            else if (_validationTask.IsFaulted)
            {
                UiSharedService.ColorTextWrapped("Storage validation failed.", UIColors.Get("DimRed"));
            }
            else
            {
                UiSharedService.TextWrapped($"Storage validation is running: {_currentProgress.Item1}/{_currentProgress.Item2}");
            }
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, 
            "File Storage validation ensures all files in your local storage are valid and uncorrupted.",
            "This operation can be CPU and drive intensive.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawClearingSection()
    {
        const string title = "Storage Clearing";
        var accent = UIColors.Get("DimRed");
        var style = new SettingsCardStyle
        {
            BackgroundColor = new Vector4(0.13f, 0.07f, 0.08f, 0.97f),
            HeaderBackgroundColor = new Vector4(0.42f, 0.10f, 0.13f, 0.98f),
            BorderColor = new Vector4(0.92f, 0.31f, 0.34f, 1.0f),
            HeaderDividerColor = new Vector4(0.76f, 0.24f, 0.26f, 1.0f),
            BodyThemeBlend = 0f,
            HeaderThemeBlend = 0f,
            BorderAlpha = 0.52f,
            HeaderDividerAlpha = 0.36f,
        };
        var layout = BeginSettingsCard(title, style);

        SetCardContentStart(layout.ContentStartX);
        ImGui.TextUnformatted("Accept the disclaimer to enable storage clearing:");
        
        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(layout.ContentStartX, "##readClearCache", "I understand the risks", ref _readClearCache, value => {});

        if (_readClearCache)
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            UiSharedService.TextWrapped("- This puts extra strain on file servers.\n- This is not a fix for sync issues.\n- This can make situations of heavy load worse.");
            
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear local storage") && UiSharedService.CtrlPressed())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var clearResult = await _ctx.FileCacheManager.ClearLocalCacheStorageAsync().ConfigureAwait(false);
                        _ctx.CacheMonitor.RecalculateFileCacheSize(CancellationToken.None);
                    }
                    catch (Exception ex) { _ctx.Logger.LogWarning(ex, "Failed to clear storage"); }
                });
            }
            UiSharedService.AttachToolTip("Hold CTRL while pressing the button.");
        }

        DrawSettingsCardInfoCallout(layout.ContentStartX, layout.ContentWidth, 
            "Lightless storage is self-clearing. You normally do not need to do this manually.");

        EndSettingsCard(title, accent, layout);
    }

    // ─── Card Layout Helpers ─────────────────────────────────────────

    private readonly record struct SettingsCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    private static SettingsCardLayout BeginSettingsCard(string title, SettingsCardStyle? styleOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = styleOverride ?? new SettingsCardStyle();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        ImGui.SetCursorPosX(contentStartX);
        return new SettingsCardLayout(style, min, width, scale, contentStartX, contentWidth);
    }

    private void EndSettingsCard(string title, Vector4 accent, in SettingsCardLayout layout)
    {
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * layout.Scale));
        var cardMax = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        _ctx.RegisterSearchHighlight(title, accent, layout.Min, cardMax);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, cardMax, layout.Style);
        ImGui.Dummy(new Vector2(0f, 10f * layout.Scale));
    }

    private static void AddSettingsCardSectionSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void SetCardContentStart(float contentStartX)
    {
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw("INFO", sections, UIColors.Get("LightlessPurpleActive"), contentWidth, _settingsCardInfoCalloutStyle);
    }

    private static void DrawNestedToggleRow(float contentStartX, string id, string label, ref bool value, Action<bool> onChanged)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(contentStartX);
        if (UiSharedService.ToggleSwitch(id, ref value))
        {
            onChanged(value);
        }

        ImGui.SameLine(0f, 10f * scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
    }

    private void ApplyBtrfsCompressionConfig(BtrfsCompressionAlgorithm algorithm)
    {
        _btrfsConfigError = null;
        _btrfsDefragTask = null;
        _ctx.BtrfsCompressionManager.ApplyCompression(algorithm,
            onError: err => _btrfsConfigError = err);
    }

    private static Vector4 GetBtrfsCompressionColor(BtrfsCompressionAlgorithm algo)
        => algo switch
        {
            BtrfsCompressionAlgorithm.None => UIColors.Get("DimRed"),
            BtrfsCompressionAlgorithm.Lzo  => UIColors.Get("LightlessGreen"),
            BtrfsCompressionAlgorithm.Zstd => UIColors.Get("LightlessGreen"),
            _ => UIColors.Get("LightlessPurpleDefault"),
        };
}
