using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI;
using LightlessSync.Utils;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
namespace LightlessSync.Services;

public sealed class CharacterAnalyzer : MediatorSubscriberBase, IDisposable
{
    private static readonly IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> EmptyFileReplacements
        = new Dictionary<ObjectKind, List<FileReplacementData>>();

    private readonly FileCacheManager _fileCacheManager;
    private readonly ILocalCharacterDataSnapshotProvider _localCharacterDataSnapshotProvider;
    private readonly XivDataAnalyzer _xivDataAnalyzer;
    private readonly Dictionary<ObjectKind, List<FileReplacementData>> _currentFileReplacements = [];
    private readonly Dictionary<ObjectKind, List<LocalFileReplacementData>> _currentLocalFileReplacements = [];
    private readonly SemaphoreSlim _baseAnalysisGate = new(1, 1);
    private CancellationTokenSource? _analysisCts;
    private CancellationTokenSource _baseAnalysisCts = new();
    private CharacterAnalysisSummary _latestSummary = CharacterAnalysisSummary.Empty;

    public CharacterAnalyzer(
        ILogger<CharacterAnalyzer> logger,
        LightlessMediator mediator,
        FileCacheManager fileCacheManager,
        XivDataAnalyzer modelAnalyzer,
        ILocalCharacterDataSnapshotProvider localCharacterDataSnapshotProvider)
        : base(logger, mediator)
    {
        Mediator.Subscribe<LocalCharacterDataSnapshotUpdatedMessage>(this, HandleLocalCharacterDataSnapshotUpdated);
        Mediator.Subscribe<ModelDecimationCompletedMessage>(this, (msg) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RefreshEntryByHashAsync(msg.Hash, msg.SourcePath, CancellationToken.None, force: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Failed to refresh model analysis for {Hash}", msg.Hash);
                }
            });
        });
        _fileCacheManager = fileCacheManager;
        _localCharacterDataSnapshotProvider = localCharacterDataSnapshotProvider;
        _xivDataAnalyzer = modelAnalyzer;
    }

    public int CurrentFile { get; internal set; }
    public bool IsAnalysisRunning => _analysisCts != null;
    public int TotalFiles { get; internal set; }
    internal Dictionary<ObjectKind, Dictionary<string, FileDataEntry>> LastAnalysis { get; } = [];
    public CharacterAnalysisSummary LatestSummary => _latestSummary;
    public void CancelAnalyze()
    {
        _analysisCts?.CancelDispose();
        _analysisCts = null;
    }
    public async Task ComputeAnalysis(bool print = true, bool recalculate = false)
    {
        Logger.LogDebug("=== Calculating Character Analysis ===");
        _analysisCts = _analysisCts?.CancelRecreate() ?? new();
        var cancelToken = _analysisCts.Token;
        var allFiles = LastAnalysis.SelectMany(v => v.Value.Select(d => d.Value)).ToList();

        var remaining = allFiles.Where(c => !c.IsComputed || recalculate).ToList();

        if (remaining.Count == 0)
            return;

        TotalFiles = remaining.Count;
        CurrentFile = 0;

        Logger.LogDebug("=== Computing {amount} remaining files ===", remaining.Count);

        Mediator.Publish(new HaltScanMessage(nameof(CharacterAnalyzer)));

        try
        {
            foreach (var file in remaining)
            {
                cancelToken.ThrowIfCancellationRequested();

                var path = file.FilePaths.FirstOrDefault() ?? "<unknown>";
                Logger.LogDebug("Computing file {file}", path);

                await file.ComputeSizes(_fileCacheManager, cancelToken).ConfigureAwait(false);

                CurrentFile++;
            }

            await _fileCacheManager.ForceCheckpointAsync(cancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogInformation("File analysis cancelled");
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to analyze files");
        }
        finally
        {
            Mediator.Publish(new ResumeScanMessage(nameof(CharacterAnalyzer)));
        }

        RecalculateSummary();
        Mediator.Publish(new CharacterDataAnalyzedMessage());
        _analysisCts.CancelDispose();
        _analysisCts = null;
        if (print) PrintAnalysis();
    }

    public void Dispose()
    {
        _analysisCts.CancelDispose();
        _baseAnalysisCts.CancelDispose();
    }

    public async Task UpdateFileEntriesAsync(IEnumerable<string> filePaths, CancellationToken token, bool force = false)
    {
        var normalized = new HashSet<string>(
            filePaths.Where(path => !string.IsNullOrWhiteSpace(path)),
            StringComparer.OrdinalIgnoreCase);
        if (normalized.Count == 0)
        {
            return;
        }

        var normalizedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in normalized)
        {
            normalizedPaths.Add(NormalizePathForCompare(path));
        }

        var updated = false;
        foreach (var objectEntries in LastAnalysis.Values)
        {
            foreach (var entry in objectEntries.Values)
            {
                if (!entry.FilePaths.Exists(path => normalizedPaths.Contains(NormalizePathForCompare(path))))
                {
                    continue;
                }

                var resolvedPath = entry.FilePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
                if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
                {
                    var cacheEntry = _fileCacheManager.GetFileCacheByHash(entry.Hash);
                    if (cacheEntry is not null && !string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath) && File.Exists(cacheEntry.ResolvedFilepath))
                    {
                        resolvedPath = cacheEntry.ResolvedFilepath;
                        entry.FilePaths.Clear();
                        entry.FilePaths.Add(resolvedPath);
                    }
                }

                token.ThrowIfCancellationRequested();
                await entry.ComputeSizes(_fileCacheManager, token, force).ConfigureAwait(false);

                if (string.Equals(entry.FileType, "mdl", StringComparison.OrdinalIgnoreCase))
                {
                    var triangleSourcePath = resolvedPath ?? entry.FilePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
                    if (!string.IsNullOrWhiteSpace(triangleSourcePath))
                    {
                        entry.UpdateTriangles(_xivDataAnalyzer.RefreshTrianglesForPath(entry.Hash, triangleSourcePath));
                    }
                }

                updated = true;
            }
        }

        if (updated)
        {
            RecalculateSummary();
            Mediator.Publish(new CharacterDataAnalyzedMessage());
        }
    }

    private void HandleLocalCharacterDataSnapshotUpdated(LocalCharacterDataSnapshotUpdatedMessage message)
    {
        if (!message.FileReplacementsInvalidated)
        {
            return;
        }

        _baseAnalysisCts = _baseAnalysisCts.CancelRecreate();
        var token = _baseAnalysisCts.Token;
        _ = Task.Run(() => ProcessLocalCharacterDataSnapshotUpdateAsync(message, token));
    }

    private async Task ProcessLocalCharacterDataSnapshotUpdateAsync(
        LocalCharacterDataSnapshotUpdatedMessage message,
        CancellationToken token)
    {
        var enteredGate = false;
        try
        {
            await _baseAnalysisGate.WaitAsync(token).ConfigureAwait(false);
            enteredGate = true;

            var snapshot = _localCharacterDataSnapshotProvider.CurrentSnapshot;
            var fileReplacements = snapshot?.FileReplacements ?? EmptyFileReplacements;
            var localFileReplacements = _localCharacterDataSnapshotProvider.CurrentLocalFileReplacements;

            if (message.IsReseed || message.ChangedObjectKinds.Count == 0)
            {
                await ApplyFullFileStateAsync(fileReplacements, localFileReplacements, token).ConfigureAwait(false);
                return;
            }

            await ApplyChangedObjectFileStateAsync(fileReplacements, localFileReplacements, message.ChangedObjectKinds, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogTrace("Character analysis refresh superseded by a newer snapshot");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh character analysis from the local snapshot");
        }
        finally
        {
            if (enteredGate)
            {
                _baseAnalysisGate.Release();
            }
        }
    }

    private static string NormalizePathForCompare(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch
        {
            // ignore invalid paths
        }

        return path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
    }

    private static string BuildLocalPathEntryKey(string hash, string filePath)
        => $"{hash}|{NormalizePathForCompare(filePath)}";

    private static void RemoveAnalysisEntriesByHash(Dictionary<string, FileDataEntry> analysis, string hash)
    {
        var keysToRemove = analysis
            .Where(entry => string.Equals(entry.Value.Hash, hash, StringComparison.OrdinalIgnoreCase))
            .Select(static entry => entry.Key)
            .ToList();

        foreach (var key in keysToRemove)
        {
            analysis.Remove(key);
        }
    }

    private async Task RefreshEntryByHashAsync(string hash, string? sourcePath, CancellationToken token, bool force)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        var updated = false;
        foreach (var objectEntries in LastAnalysis.Values)
        {
            foreach (var entry in objectEntries.Values)
            {
                if (!string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var resolvedPath = entry.FilePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
                if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
                {
                    resolvedPath = sourcePath;
                    entry.FilePaths.Clear();
                    entry.FilePaths.Add(sourcePath);
                }

                if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
                {
                    var cacheEntry = _fileCacheManager.GetFileCacheByHash(entry.Hash);
                    if (cacheEntry is not null && !string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath) && File.Exists(cacheEntry.ResolvedFilepath))
                    {
                        resolvedPath = cacheEntry.ResolvedFilepath;
                        entry.FilePaths.Clear();
                        entry.FilePaths.Add(resolvedPath);
                    }
                }

                token.ThrowIfCancellationRequested();
                await entry.ComputeSizes(_fileCacheManager, token, force).ConfigureAwait(false);

                if (string.Equals(entry.FileType, "mdl", StringComparison.OrdinalIgnoreCase))
                {
                    var triangleSourcePath = resolvedPath ?? entry.FilePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
                    if (!string.IsNullOrWhiteSpace(triangleSourcePath))
                    {
                        entry.UpdateTriangles(_xivDataAnalyzer.RefreshTrianglesForPath(entry.Hash, triangleSourcePath));
                    }
                }

                updated = true;
            }
        }

        if (updated)
        {
            RecalculateSummary();
            Mediator.Publish(new CharacterDataAnalyzedMessage());
        }

        if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
        {
            await UpdateFileEntriesAsync(new[] { sourcePath }, token, force).ConfigureAwait(false);
        }
    }

    private async Task ApplyFullFileStateAsync(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> localFileReplacements,
        CancellationToken token)
    {
        if (HaveEqualFileReplacementMaps(_currentFileReplacements, fileReplacements)
            && HaveEqualLocalFileReplacementMaps(_currentLocalFileReplacements, localFileReplacements))
        {
            return;
        }

        var nextFileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>();
        var nextAnalysis = new Dictionary<ObjectKind, Dictionary<string, FileDataEntry>>();

        foreach (var (objectKind, replacements) in fileReplacements)
        {
            token.ThrowIfCancellationRequested();

            var replacementCopy = CloneFileReplacementData(replacements);
            if (replacementCopy.Count == 0)
            {
                continue;
            }

            nextFileReplacements[objectKind] = replacementCopy;
            localFileReplacements.TryGetValue(objectKind, out var localReplacements);
            var analysis = await BuildFileDataEntriesAsync(replacementCopy, localReplacements ?? [], token).ConfigureAwait(false);
            if (analysis.Count > 0)
            {
                nextAnalysis[objectKind] = analysis;
            }
        }

        token.ThrowIfCancellationRequested();

        _currentFileReplacements.Clear();
        foreach (var (objectKind, replacements) in nextFileReplacements)
        {
            _currentFileReplacements[objectKind] = replacements;
        }

        _currentLocalFileReplacements.Clear();
        foreach (var (objectKind, replacements) in localFileReplacements)
        {
            _currentLocalFileReplacements[objectKind] = CloneLocalFileReplacementData(replacements);
        }

        LastAnalysis.Clear();
        foreach (var (objectKind, analysis) in nextAnalysis)
        {
            LastAnalysis[objectKind] = analysis;
        }

        RecalculateSummary();
        Mediator.Publish(new CharacterDataAnalyzedMessage());
    }

    private async Task ApplyChangedObjectFileStateAsync(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> localFileReplacements,
        IReadOnlyCollection<ObjectKind> changedObjectKinds,
        CancellationToken token)
    {
        var updated = false;

        foreach (var objectKind in changedObjectKinds)
        {
            token.ThrowIfCancellationRequested();
            fileReplacements.TryGetValue(objectKind, out var currentReplacements);
            IReadOnlyCollection<FileReplacementData> replacements = currentReplacements
                ?? (IReadOnlyCollection<FileReplacementData>)Array.Empty<FileReplacementData>();
            localFileReplacements.TryGetValue(objectKind, out var localReplacements);
            updated |= await ApplyObjectFileStateDeltaAsync(objectKind, replacements, localReplacements ?? [], token).ConfigureAwait(false);
        }

        if (updated)
        {
            RecalculateSummary();
            Mediator.Publish(new CharacterDataAnalyzedMessage());
        }
    }

    private async Task<bool> ApplyObjectFileStateDeltaAsync(
        ObjectKind objectKind,
        IReadOnlyCollection<FileReplacementData> replacements,
        IReadOnlyCollection<LocalFileReplacementData> localReplacements,
        CancellationToken token)
    {
        var replacementCopy = CloneFileReplacementData(replacements);
        var localReplacementCopy = CloneLocalFileReplacementData(localReplacements);
        _currentFileReplacements.TryGetValue(objectKind, out var currentReplacements);
        _currentLocalFileReplacements.TryGetValue(objectKind, out var currentLocalReplacements);
        var localReplacementsChanged = !HaveEqualLocalFileReplacementSets(currentLocalReplacements, localReplacementCopy);
        if (!localReplacementsChanged && HaveEqualFileReplacementSets(currentReplacements, replacementCopy))
        {
            return false;
        }

        var previousGroups = GroupFileReplacementsByHash(currentReplacements);
        var currentGroups = GroupFileReplacementsByHash(replacementCopy);
        List<FileReplacementData> changedReplacements = [];
        HashSet<string> changedHashes = new(StringComparer.OrdinalIgnoreCase);

        foreach (var (hash, currentGroup) in currentGroups)
        {
            if (previousGroups.TryGetValue(hash, out var previousGroup)
                && HaveEqualFileReplacementSets(previousGroup, currentGroup))
            {
                continue;
            }

            changedHashes.Add(hash);
            changedReplacements.AddRange(currentGroup);
        }

        if (localReplacementsChanged)
        {
            foreach (var hash in currentGroups.Keys)
            {
                changedHashes.Add(hash);
            }

            changedReplacements = [.. replacementCopy];
        }

        var analysisByEntryKey = LastAnalysis.TryGetValue(objectKind, out var existingAnalysis)
            ? new Dictionary<string, FileDataEntry>(existingAnalysis, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, FileDataEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var removedHash in previousGroups.Keys)
        {
            if (!currentGroups.ContainsKey(removedHash))
            {
                RemoveAnalysisEntriesByHash(analysisByEntryKey, removedHash);
            }
        }

        if (changedReplacements.Count > 0)
        {
            var rebuiltEntries = await BuildFileDataEntriesAsync(changedReplacements, localReplacements, token).ConfigureAwait(false);
            foreach (var hash in changedHashes)
            {
                RemoveAnalysisEntriesByHash(analysisByEntryKey, hash);
            }

            foreach (var (entryKey, rebuiltEntry) in rebuiltEntries)
            {
                analysisByEntryKey[entryKey] = rebuiltEntry;
            }
        }

        token.ThrowIfCancellationRequested();

        if (replacementCopy.Count == 0)
        {
            _currentFileReplacements.Remove(objectKind);
            _currentLocalFileReplacements.Remove(objectKind);
        }
        else
        {
            _currentFileReplacements[objectKind] = replacementCopy;
            _currentLocalFileReplacements[objectKind] = localReplacementCopy;
        }

        if (analysisByEntryKey.Count == 0)
        {
            LastAnalysis.Remove(objectKind);
        }
        else
        {
            LastAnalysis[objectKind] = analysisByEntryKey;
        }

        return true;
    }

    private async Task<Dictionary<string, FileDataEntry>> BuildFileDataEntriesAsync(
        IReadOnlyCollection<FileReplacementData> replacements,
        IReadOnlyCollection<LocalFileReplacementData> localReplacements,
        CancellationToken token)
    {
        Dictionary<string, FileDataEntry> data = new(StringComparer.OrdinalIgnoreCase);
        var activeReplacementsByHash = BuildActiveReplacementsByHash(localReplacements);
        foreach (var fileEntry in replacements)
        {
            token.ThrowIfCancellationRequested();

            var fileCacheEntries = (await _fileCacheManager
                .GetAllFileCachesByHashAsync(fileEntry.Hash, ignoreCacheEntries: true, validate: false, token)
                .ConfigureAwait(false))
                .ToList();

            if (activeReplacementsByHash.TryGetValue(fileEntry.Hash, out var activeReplacements))
            {
                foreach (var activeReplacement in activeReplacements)
                {
                    var filePaths = BuildDistinctFilePaths([activeReplacement.ResolvedPath], Array.Empty<FileCacheEntity>());
                    if (filePaths.Count == 0)
                    {
                        continue;
                    }

                    data[BuildLocalPathEntryKey(fileEntry.Hash, activeReplacement.ResolvedPath)] =
                        await BuildFileDataEntryAsync(
                            fileEntry,
                            BuildLocalGamePaths(activeReplacement, fileEntry),
                            filePaths,
                            fileCacheEntries,
                            token).ConfigureAwait(false);
                }

                continue;
            }

            if (fileCacheEntries.Count == 0)
            {
                continue;
            }

            var distinctFilePaths = BuildDistinctFilePaths(null, fileCacheEntries);
            data[fileEntry.Hash] =
                await BuildFileDataEntryAsync(
                    fileEntry,
                    [.. fileEntry.GamePaths],
                    distinctFilePaths,
                    fileCacheEntries,
                    token).ConfigureAwait(false);
        }

        return data;
    }

    private async Task<FileDataEntry> BuildFileDataEntryAsync(
        FileReplacementData fileEntry,
        List<string> gamePaths,
        List<string> filePaths,
        IReadOnlyList<FileCacheEntity> fileCacheEntries,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var resolved = filePaths.FirstOrDefault()
            ?? fileCacheEntries.FirstOrDefault()?.ResolvedFilepath
            ?? string.Empty;

        var extWithDot = Path.GetExtension(resolved);
        var ext = string.IsNullOrEmpty(extWithDot) ? "unk?" : extWithDot.TrimStart('.');

        long tris;
        if (string.Equals(ext, "mdl", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(resolved)
            && File.Exists(resolved))
        {
            tris = _xivDataAnalyzer.RefreshTrianglesForPath(fileEntry.Hash, resolved);
        }
        else
        {
            tris = await _xivDataAnalyzer.GetTrianglesByHash(fileEntry.Hash).ConfigureAwait(false);
        }

        long orig = 0, comp = 0;
        var first = fileCacheEntries.FirstOrDefault();
        if (first?.Size > 0) orig = first.Size.Value;
        if (first?.CompressedSize > 0) comp = first.CompressedSize.Value;
        if (orig <= 0 && !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
        {
            orig = new FileInfo(resolved).Length;
        }

        if (_fileCacheManager.TryGetSizeInfo(fileEntry.Hash, out var cached))
        {
            if (orig <= 0 && cached.Original > 0) orig = cached.Original;
            if (comp <= 0 && cached.Compressed > 0) comp = cached.Compressed;
        }

        if (comp <= 0 && orig > 0 && !string.Equals(ext, "tex", StringComparison.OrdinalIgnoreCase))
        {
            comp = orig;
        }

        return new FileDataEntry(
            fileEntry.Hash,
            ext,
            gamePaths,
            filePaths,
            orig,
            comp,
            tris,
            fileCacheEntries);
    }

    private static Dictionary<string, List<LocalFileReplacementData>> BuildActiveReplacementsByHash(
        IReadOnlyCollection<LocalFileReplacementData> localReplacements)
    {
        Dictionary<string, List<LocalFileReplacementData>> activeReplacementsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in localReplacements)
        {
            if (string.IsNullOrWhiteSpace(replacement.Hash)
                || string.IsNullOrWhiteSpace(replacement.ResolvedPath)
                || !File.Exists(replacement.ResolvedPath))
            {
                continue;
            }

            if (!activeReplacementsByHash.TryGetValue(replacement.Hash, out var activeReplacements))
            {
                activeReplacements = [];
                activeReplacementsByHash[replacement.Hash] = activeReplacements;
            }

            var pathKey = NormalizePathForCompare(replacement.ResolvedPath);
            var existingIndex = activeReplacements.FindIndex(
                existing => string.Equals(NormalizePathForCompare(existing.ResolvedPath), pathKey, StringComparison.OrdinalIgnoreCase));
            if (existingIndex < 0)
            {
                activeReplacements.Add(replacement with { GamePaths = NormalizeGamePaths(replacement.GamePaths) });
                continue;
            }

            var existing = activeReplacements[existingIndex];
            activeReplacements[existingIndex] = existing with
            {
                GamePaths = NormalizeGamePaths(existing.GamePaths.Concat(replacement.GamePaths)),
            };
        }

        foreach (var replacements in activeReplacementsByHash.Values)
        {
            replacements.Sort(static (left, right) => string.Compare(left.ResolvedPath, right.ResolvedPath, StringComparison.OrdinalIgnoreCase));
        }

        return activeReplacementsByHash;
    }

    private static List<string> BuildLocalGamePaths(LocalFileReplacementData activeReplacement, FileReplacementData fileEntry)
    {
        var gamePaths = NormalizeGamePaths(activeReplacement.GamePaths).ToList();
        return gamePaths.Count > 0 ? gamePaths : [.. fileEntry.GamePaths];
    }

    private static string[] NormalizeGamePaths(IEnumerable<string>? gamePaths)
    {
        if (gamePaths is null)
        {
            return [];
        }

        return
        [
            .. gamePaths
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase),
        ];
    }

    internal static List<string> BuildDistinctFilePaths(
        IReadOnlyList<string>? activePaths,
        IReadOnlyCollection<FileCacheEntity> fileCacheEntries)
    {
        List<string> distinctFilePaths = [];
        HashSet<string> seenPathKeys = new(StringComparer.OrdinalIgnoreCase);
        AddPaths(activePaths, requireExists: true, seenPathKeys, distinctFilePaths);
        AddPaths(fileCacheEntries.Select(static entry => entry.ResolvedFilepath), requireExists: false, seenPathKeys, distinctFilePaths);
        return distinctFilePaths;

        static void AddPaths(
            IEnumerable<string>? paths,
            bool requireExists,
            HashSet<string> seenPathKeys,
            List<string> target)
        {
            if (paths is null)
            {
                return;
            }

            foreach (var path in paths)
            {
                var pathKey = NormalizePathForCompare(path);
                if (string.IsNullOrWhiteSpace(path)
                    || (requireExists && !File.Exists(path))
                    || string.IsNullOrEmpty(pathKey)
                    || !seenPathKeys.Add(pathKey))
                {
                    continue;
                }

                target.Add(path);
            }
        }
    }

    private static List<FileReplacementData> CloneFileReplacementData(IEnumerable<FileReplacementData> replacements)
    {
        return replacements
            .Select(static replacement => new FileReplacementData
            {
                Hash = replacement.Hash,
                FileSwapPath = replacement.FileSwapPath,
                GamePaths = [.. replacement.GamePaths],
            })
            .ToList();
    }

    private static List<LocalFileReplacementData> CloneLocalFileReplacementData(IEnumerable<LocalFileReplacementData> replacements)
        => replacements
            .Select(static replacement => replacement with { GamePaths = [.. replacement.GamePaths] })
            .ToList();

    private static Dictionary<string, List<FileReplacementData>> GroupFileReplacementsByHash(IReadOnlyCollection<FileReplacementData>? replacements)
    {
        Dictionary<string, List<FileReplacementData>> grouped = new(StringComparer.OrdinalIgnoreCase);
        if (replacements is null)
        {
            return grouped;
        }

        foreach (var replacement in replacements)
        {
            if (!grouped.TryGetValue(replacement.Hash, out var groupedReplacements))
            {
                groupedReplacements = [];
                grouped[replacement.Hash] = groupedReplacements;
            }

            groupedReplacements.Add(replacement);
        }

        return grouped;
    }

    private static bool HaveEqualFileReplacementMaps(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> currentReplacements,
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> newReplacements)
    {
        foreach (var objectKind in Enum.GetValues<ObjectKind>())
        {
            currentReplacements.TryGetValue(objectKind, out var currentList);
            newReplacements.TryGetValue(objectKind, out var newList);
            if (!HaveEqualFileReplacementSets(currentList, newList))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HaveEqualLocalFileReplacementMaps(
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> currentReplacements,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> newReplacements)
    {
        foreach (var objectKind in Enum.GetValues<ObjectKind>())
        {
            currentReplacements.TryGetValue(objectKind, out var currentList);
            newReplacements.TryGetValue(objectKind, out var newList);
            if (!HaveEqualLocalFileReplacementSets(currentList, newList))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HaveEqualFileReplacementSets(
        IReadOnlyCollection<FileReplacementData>? existingReplacements,
        IReadOnlyCollection<FileReplacementData>? newReplacements)
    {
        var existing = existingReplacements ?? Array.Empty<FileReplacementData>();
        var current = newReplacements ?? Array.Empty<FileReplacementData>();
        if (ReferenceEquals(existing, current))
        {
            return true;
        }

        if (existing.Count != current.Count)
        {
            return false;
        }

        var comparer = FileReplacementDataComparer.Instance;
        return !existing.Except(current, comparer).Any()
            && !current.Except(existing, comparer).Any();
    }

    private static bool HaveEqualLocalFileReplacementSets(
        IReadOnlyCollection<LocalFileReplacementData>? existingReplacements,
        IReadOnlyCollection<LocalFileReplacementData>? newReplacements)
    {
        var existing = existingReplacements ?? Array.Empty<LocalFileReplacementData>();
        var current = newReplacements ?? Array.Empty<LocalFileReplacementData>();
        if (ReferenceEquals(existing, current))
        {
            return true;
        }

        if (existing.Count != current.Count)
        {
            return false;
        }

        HashSet<LocalFileReplacementKey> existingKeys = [.. existing.Select(BuildLocalFileReplacementKey)];
        foreach (var replacement in current)
        {
            if (!existingKeys.Contains(BuildLocalFileReplacementKey(replacement)))
            {
                return false;
            }
        }

        return true;
    }

    private static LocalFileReplacementKey BuildLocalFileReplacementKey(LocalFileReplacementData replacement)
        => new(
            (replacement.Hash ?? string.Empty).ToLowerInvariant(),
            NormalizePathForCompare(replacement.ResolvedPath).ToLowerInvariant(),
            BuildGamePathKey(replacement.GamePaths));

    private static string BuildGamePathKey(IEnumerable<string> gamePaths)
        => string.Join("\n", NormalizeGamePaths(gamePaths).Select(static path => path.ToLowerInvariant()));

    private readonly record struct LocalFileReplacementKey(string Hash, string ResolvedPath, string GamePaths);

    private void RecalculateSummary()
    {
        var builder = ImmutableDictionary.CreateBuilder<ObjectKind, CharacterAnalysisObjectSummary>();

        foreach (var (objectKind, entries) in LastAnalysis)
        {
            long totalTriangles = 0;
            long texOriginalBytes = 0;
            long texCompressedBytes = 0;

            foreach (var entry in entries.Values)
            {
                totalTriangles += entry.Triangles;
                if (string.Equals(entry.FileType, "tex", StringComparison.OrdinalIgnoreCase))
                {
                    texOriginalBytes += entry.OriginalSize;
                    texCompressedBytes += entry.CompressedSize;
                }
            }

            builder[objectKind] = new CharacterAnalysisObjectSummary(entries.Count, totalTriangles, texOriginalBytes, texCompressedBytes);
        }

        _latestSummary = new CharacterAnalysisSummary(builder.ToImmutable());
    }

    private void PrintAnalysis()
    {
        if (LastAnalysis.Count == 0) return;
        foreach (var kvp in LastAnalysis)
        {
            int fileCounter = 1;
            int totalFiles = kvp.Value.Count;
            Logger.LogInformation("=== Analysis for {obj} ===", kvp.Key);
            foreach (var entry in kvp.Value.OrderBy(b => b.Value.GamePaths.OrderBy(p => p, StringComparer.Ordinal).First(), StringComparer.Ordinal))
            {
                Logger.LogInformation("File {x}/{y}: {hash}", fileCounter++, totalFiles, entry.Key);
                foreach (var path in entry.Value.GamePaths)
                {
                    Logger.LogInformation("  Game Path: {path}", path);
                }
                if (entry.Value.FilePaths.Count > 1) Logger.LogInformation("  Multiple fitting files detected for {key}", entry.Key);
                foreach (var filePath in entry.Value.FilePaths)
                {
                    Logger.LogInformation("  File Path: {path}", filePath);
                }
                Logger.LogInformation("  Size: {size}, Compressed: {compressed}", UiSharedService.ByteToString(entry.Value.OriginalSize),
                    UiSharedService.ByteToString(entry.Value.CompressedSize));
            }
        }
        foreach (var kvp in LastAnalysis)
        {
            Logger.LogInformation("=== Detailed summary by file type for {obj} ===", kvp.Key);
            foreach (var entry in kvp.Value.Select(v => v.Value).GroupBy(v => v.FileType, StringComparer.Ordinal))
            {
                Logger.LogInformation("{ext} files: {count}, size extracted: {size}, size compressed: {sizeComp}", entry.Key, entry.Count(),
                    UiSharedService.ByteToString(entry.Sum(v => v.OriginalSize)), UiSharedService.ByteToString(entry.Sum(v => v.CompressedSize)));
            }
            Logger.LogInformation("=== Total summary for {obj} ===", kvp.Key);
            Logger.LogInformation("Total files: {count}, size extracted: {size}, size compressed: {sizeComp}", kvp.Value.Count,
            UiSharedService.ByteToString(kvp.Value.Sum(v => v.Value.OriginalSize)), UiSharedService.ByteToString(kvp.Value.Sum(v => v.Value.CompressedSize)));
        }
        Logger.LogInformation("=== Total summary for all currently present objects ===");
        Logger.LogInformation("Total files: {count}, size extracted: {size}, size compressed: {sizeComp}",
            LastAnalysis.Values.Sum(v => v.Values.Count),
            UiSharedService.ByteToString(LastAnalysis.Values.Sum(c => c.Values.Sum(v => v.OriginalSize))),
            UiSharedService.ByteToString(LastAnalysis.Values.Sum(c => c.Values.Sum(v => v.CompressedSize))));
        Logger.LogInformation("IMPORTANT NOTES:\n\r- For Lightless up- and downloads only the compressed size is relevant.\n\r- An unusually high total files count beyond 200 and up will also increase your download time to others significantly.");
    }

    internal sealed class FileDataEntry
    {
        public string Hash { get; }
        public string FileType { get; }
        public List<string> GamePaths { get; }
        public List<string> FilePaths { get; }

        public long OriginalSize { get; private set; }
        public long CompressedSize { get; private set; }
        public long Triangles { get; private set; }

        public IReadOnlyList<FileCacheEntity> CacheEntries { get; }

        public bool IsComputed => OriginalSize > 0 && CompressedSize > 0;

        public FileDataEntry(
            string hash,
            string fileType,
            List<string> gamePaths,
            List<string> filePaths,
            long originalSize,
            long compressedSize,
            long triangles,
            IReadOnlyList<FileCacheEntity> cacheEntries)
        {
            Hash = hash;
            FileType = fileType;
            GamePaths = gamePaths;
            FilePaths = filePaths;
            OriginalSize = originalSize;
            CompressedSize = compressedSize;
            Triangles = triangles;
            CacheEntries = cacheEntries;
        }

        public async Task ComputeSizes(FileCacheManager fileCacheManager, CancellationToken token, bool force = false)
        {
            if (!force && IsComputed)
                return;

            if (FilePaths.Count == 0 || string.IsNullOrWhiteSpace(FilePaths[0]))
                return;

            var path = FilePaths[0];

            if (!File.Exists(path))
                return;

            var original = new FileInfo(path).Length;
            long compressedLen;
            var cacheEntry = fileCacheManager.GetFileCacheByHash(Hash);
            var hasLocalCachePath = cacheEntry is not null
                && !string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath)
                && File.Exists(cacheEntry.ResolvedFilepath);
            if (!hasLocalCachePath)
            {
                compressedLen = CompressedSize > 0 ? CompressedSize : original;
            }
            else
            {
                compressedLen = await fileCacheManager.GetCompressedSizeAsync(Hash, token).ConfigureAwait(false);
            }
            if (compressedLen <= 0 && !string.Equals(FileType, "tex", StringComparison.OrdinalIgnoreCase))
            {
                compressedLen = original;
            }

            fileCacheManager.SetSizeInfo(Hash, original, compressedLen);
            FileCacheManager.ApplySizesToEntries(CacheEntries, original, compressedLen);

            OriginalSize = original;
            CompressedSize = compressedLen;

            if (string.Equals(FileType, "tex", StringComparison.OrdinalIgnoreCase))
                RefreshFormat();
        }

        public Lazy<string> Format => _format ??= CreateFormatValue();
        private Lazy<string>? _format;

        public void RefreshFormat() => _format = CreateFormatValue();
        public void UpdateTriangles(long triangles) => Triangles = triangles;

        private Lazy<string> CreateFormatValue()
            => new(() =>
            {
                if (!string.Equals(FileType, "tex", StringComparison.OrdinalIgnoreCase))
                    return string.Empty;

                try
                {
                    using var stream = new FileStream(FilePaths[0], FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var reader = new BinaryReader(stream);
                    reader.BaseStream.Position = 4;
                    var format = (TexFile.TextureFormat)reader.ReadInt32();
                    return format.ToString();
                }
                catch
                {
                    return "Unknown";
                }
            });
    }
}
