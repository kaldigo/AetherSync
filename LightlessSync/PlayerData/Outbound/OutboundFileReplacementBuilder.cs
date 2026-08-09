using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Data;
using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Outbound;

internal readonly record struct OutboundResourceTarget(ObjectKind Kind, ushort ObjectIndex);

internal sealed class OutboundFileReplacementBuilder
{
    private const int MaxTransientResolvedEntries = 1000;
    private static readonly HashSet<string> AllowedFileExtensions = new(CacheMonitor.AllowedFileExtensions, StringComparer.OrdinalIgnoreCase);

    private readonly FileCacheManager _fileCacheManager;
    private readonly IpcManager _ipcManager;
    private readonly ILogger<OutboundFileReplacementBuilder> _logger;
    private readonly TransientResourceManager _transientResourceManager;

    internal OutboundFileReplacementBuilder(
        ILogger<OutboundFileReplacementBuilder> logger,
        IpcManager ipcManager,
        TransientResourceManager transientResourceManager,
        FileCacheManager fileCacheManager)
    {
        _logger                   = logger;
        _ipcManager               = ipcManager;
        _transientResourceManager = transientResourceManager;
        _fileCacheManager         = fileCacheManager;
    }

    internal async Task<Dictionary<ObjectKind, HashSet<FileReplacement>?>> BuildAsync(
        IReadOnlyList<OutboundResourceTarget> targets,
        CancellationToken cancellationToken)
    {
        Task recordingReady = _transientResourceManager.WaitForRecording(cancellationToken);
        ushort[] objectIndices = targets.Select(static target => target.ObjectIndex).ToArray();
        Dictionary<string, HashSet<string>>?[] resolvedPaths = await _ipcManager.Penumbra
            .GetGameObjectResourcePathsAsync(objectIndices)
            .ConfigureAwait(false);
        if (resolvedPaths.Length != targets.Count)
            throw new InvalidOperationException("Penumbra returned an incomplete resource path batch");

        await recordingReady.ConfigureAwait(false);
        Dictionary<ObjectKind, HashSet<FileReplacement>?> results = targets.ToDictionary(
            static target => target.Kind,
            static _ => (HashSet<FileReplacement>?)null);
        Dictionary<ObjectKind, ReplacementCapture> captures = new(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            Dictionary<string, HashSet<string>>? paths = resolvedPaths[i];
            if (paths is null)
            {
                _logger.LogWarning("Penumbra could not capture resources for {objectKind}", targets[i].Kind);
                continue;
            }

            HashSet<FileReplacement> replacements = BuildStaticReplacements(paths);
            captures.Add(targets[i].Kind, new ReplacementCapture(replacements, PrepareTransientPaths(targets[i].Kind, replacements)));
        }

        if (captures.Count == 0)
            return results;

        string[] transientSources = captures.Values
            .SelectMany(static capture => capture.TransientPaths)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Dictionary<string, string> resolvedTransientPaths = await ResolveTransientPathsAsync(transientSources).ConfigureAwait(false);

        foreach (KeyValuePair<ObjectKind, ReplacementCapture> entry in captures)
        {
            AddTransientReplacements(entry.Value, resolvedTransientPaths);
            _transientResourceManager.CleanUpSemiTransientResources(entry.Key, [.. entry.Value.Replacements]);
            entry.Value.Replacements = NormalizeReplacements(entry.Value.Replacements);
        }

        ApplyHashes(captures.Values, cancellationToken);
        foreach (KeyValuePair<ObjectKind, ReplacementCapture> capture in captures)
            results[capture.Key] = capture.Value.Replacements;

        return results;
    }

    private HashSet<string> PrepareTransientPaths(ObjectKind objectKind, HashSet<FileReplacement> staticReplacements)
    {
        if (objectKind == ObjectKind.Pet)
        {
            foreach (string gamePath in staticReplacements.SelectMany(static replacement => replacement.GamePaths))
                _transientResourceManager.AddTransientResource(objectKind, gamePath);

            staticReplacements.Clear();
        }

        List<string> pathsToClear = objectKind == ObjectKind.Pet
            ? []
            : [.. staticReplacements.SelectMany(static replacement => replacement.GamePaths)];
        _transientResourceManager.ClearTransientPaths(objectKind, pathsToClear);
        _transientResourceManager.PersistTransientResources(objectKind);

        HashSet<string> transientPaths = new(StringComparer.Ordinal);
        foreach (string path in _transientResourceManager.GetSemiTransientResources(objectKind))
        {
            if (!string.IsNullOrEmpty(path))
                transientPaths.Add(path);
        }

        return transientPaths;
    }

    private async Task<Dictionary<string, string>> ResolveTransientPathsAsync(string[] sourcePaths)
    {
        if (sourcePaths.Length == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        (string[] forward, _) = await _ipcManager.Penumbra.ResolvePathsAsync(sourcePaths, []).ConfigureAwait(false);
        if (forward.Length != sourcePaths.Length)
            throw new InvalidOperationException("Penumbra returned an incomplete transient path batch");

        Dictionary<string, string> resolved = new(sourcePaths.Length, StringComparer.Ordinal);
        for (int i = 0; i < sourcePaths.Length; i++)
            resolved[sourcePaths[i]] = forward[i];

        return resolved;
    }

    private void AddTransientReplacements(ReplacementCapture capture, IReadOnlyDictionary<string, string> resolvedPaths)
    {
        Dictionary<string, List<string>> grouped = new(StringComparer.Ordinal);
        foreach (string sourcePath in capture.TransientPaths)
        {
            if (!resolvedPaths.TryGetValue(sourcePath, out string? resolvedPath))
                continue;

            if (!grouped.TryGetValue(resolvedPath, out List<string>? gamePaths))
                grouped[resolvedPath] = gamePaths = [];
            gamePaths.Add(sourcePath);
        }

        foreach (KeyValuePair<string, List<string>> entry in grouped)
            capture.Replacements.Add(new FileReplacement([.. entry.Value], entry.Key));

        if (MaxTransientResolvedEntries > 0 && grouped.Count > MaxTransientResolvedEntries)
        {
            _logger.LogWarning(
                "Transient entries ({resolved}) are above the threshold {max}; consider disabling some VFX mods to reduce transient load",
                grouped.Count,
                MaxTransientResolvedEntries);
        }
    }

    private void ApplyHashes(IEnumerable<ReplacementCapture> captures, CancellationToken cancellationToken)
    {
        Dictionary<string, List<FileReplacement>> replacementsByPath = new(StringComparer.Ordinal);
        foreach (FileReplacement replacement in captures.SelectMany(static capture => capture.Replacements))
        {
            if (replacement.IsFileSwap)
                continue;

            if (!replacementsByPath.TryGetValue(replacement.ResolvedPath, out List<FileReplacement>? matches))
                replacementsByPath[replacement.ResolvedPath] = matches = [];
            matches.Add(replacement);
        }

        Dictionary<string, string> hashes = _fileCacheManager.GetFileHashesByPaths([.. replacementsByPath.Keys]);
        foreach (KeyValuePair<string, List<FileReplacement>> entry in replacementsByPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string hash = hashes.TryGetValue(entry.Key, out string? value) ? value : string.Empty;
            foreach (FileReplacement replacement in entry.Value)
                replacement.Hash = hash;
        }

        foreach (ReplacementCapture capture in captures)
            capture.Replacements.RemoveWhere(static replacement => !replacement.IsFileSwap && string.IsNullOrEmpty(replacement.Hash));
    }

    internal static HashSet<FileReplacement> BuildStaticReplacements(Dictionary<string, HashSet<string>> resolvedPaths)
    {
        HashSet<FileReplacement> replacements = new(FileReplacementComparer.Instance);
        foreach (KeyValuePair<string, HashSet<string>> entry in resolvedPaths)
        {
            FileReplacement replacement = new([.. entry.Value], entry.Key);
            if (!replacement.HasFileReplacement
                || replacement.GamePaths.Any(static path => !AllowedFileExtensions.Contains(Path.GetExtension(path))))
            {
                continue;
            }

            replacements.Add(replacement);
        }

        return replacements;
    }

    internal static HashSet<FileReplacement> NormalizeReplacements(IEnumerable<FileReplacement> replacements)
        => new(
            replacements
                .Where(static replacement => replacement.HasFileReplacement)
                .OrderBy(static replacement => replacement.ResolvedPath, StringComparer.Ordinal),
            FileReplacementComparer.Instance);

    private sealed class ReplacementCapture(
        HashSet<FileReplacement> replacements,
        HashSet<string> transientPaths)
    {
        public HashSet<FileReplacement> Replacements { get; set; } = replacements;
        public HashSet<string> TransientPaths { get; } = transientPaths;
    }
}
