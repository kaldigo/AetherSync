using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Factories;

internal class PlayerDataFactory
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileCacheManager;
    private readonly IpcManager _ipcManager;
    private readonly ILogger<PlayerDataFactory> _logger;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly PapAnimationService _papAnimationService;
    private readonly TransientResourceManager _transientResourceManager;
    private readonly DrawObjectTrackingService _drawObjectTracking;
    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly IPairAnimationPolicy _animationPolicy;
    private readonly LightlessConfigService _configService;

    // Transient resolved entries threshold
    private const int _maxTransientResolvedEntries = 1000;

    // Character build caches
    private readonly TaskRegistry<nint> _characterBuildInflight = new();
    private readonly ConcurrentDictionary<nint, CacheEntry> _characterBuildCache = new();

    // Time out thresholds
    private static readonly TimeSpan _characterCacheTtl = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan _softReturnIfBusyAfter = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _hardBuildTimeout = TimeSpan.FromSeconds(30);

    internal PlayerDataFactory(
        ILogger<PlayerDataFactory> logger,
        DalamudUtilService dalamudUtil,
        IpcManager ipcManager,
        TransientResourceManager transientResourceManager,
        DrawObjectTrackingService drawObjectTracking,
        ActorDrawReadinessService actorDrawReadiness,
        FileCacheManager fileReplacementFactory,
        PerformanceCollectorService performanceCollector,
        AnimationRuntimeCacheManager animationRuntimeCacheManager,
        PapAnimationService papAnimationService,
        LightlessMediator lightlessMediator,
        LightlessConfigService configService)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _ipcManager = ipcManager;
        _transientResourceManager = transientResourceManager;
        _drawObjectTracking = drawObjectTracking;
        _actorDrawReadiness = actorDrawReadiness;
        _fileCacheManager = fileReplacementFactory;
        _performanceCollector = performanceCollector;
        _papAnimationService = papAnimationService;
        _configService = configService;
        _animationPolicy = new PairAnimationPolicy(
            logger,
            fileReplacementFactory,
            configService,
            animationRuntimeCacheManager,
            papAnimationService,
            lightlessMediator,
            transientResourceManager);
        _logger.LogTrace("Creating {this}", nameof(PlayerDataFactory));
    }
    private sealed record CacheEntry(CharacterDataFragment Fragment, DateTime CreatedUtc);

    public async Task<CharacterDataFragment?> BuildCharacterData(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        if (!_ipcManager.Initialized)
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");

        if (playerRelatedObject == null) return null;

        bool pointerIsZero = true;
        try
        {
            pointerIsZero = playerRelatedObject.Address == IntPtr.Zero;
            try
            {
                pointerIsZero = await CheckForNullDrawObject(playerRelatedObject.Address).ConfigureAwait(false);
            }
            catch
            {
                pointerIsZero = true;
                _logger.LogDebug("NullRef for {object}", playerRelatedObject);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create data for {object}", playerRelatedObject);
        }

        if (pointerIsZero)
        {
            _logger.LogTrace("Pointer was zero for {objectKind}; couldn't build character", playerRelatedObject.ObjectKind);
            return null;
        }

        try
        {
            return await _performanceCollector.LogPerformance(
                this,
                $"CreateCharacterData>{playerRelatedObject.ObjectKind}",
                async () => await CreateCharacterData(playerRelatedObject, token).ConfigureAwait(false)
            ).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Cancelled creating Character data for {object}", playerRelatedObject);
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to create {object} data", playerRelatedObject);
        }

        return null;
    }

    public async Task<HashSet<FileReplacement>> BuildCurrentFileReplacementsAsync(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        if (!_ipcManager.Penumbra.APIAvailable)
            throw new InvalidOperationException("Penumbra is not connected");

        if (playerRelatedObject == null || playerRelatedObject.Address == IntPtr.Zero)
            return new HashSet<FileReplacement>(FileReplacementComparer.Instance);

        await EnsureObjectPresentAsync(playerRelatedObject, token).ConfigureAwait(false);
        await EnsureObjectReadyForCaptureAsync(
            playerRelatedObject,
            ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(30000),
            token).ConfigureAwait(false);

        var objectKind = playerRelatedObject.ObjectKind;
        var waitRecordingTask = _transientResourceManager.WaitForRecording(token);
        var resolvedPaths = await _ipcManager.Penumbra.GetCharacterData(_logger, playerRelatedObject).ConfigureAwait(false);
        if (resolvedPaths == null)
            throw new InvalidOperationException("Penumbra returned null data, couldn't capture mod state");

        token.ThrowIfCancellationRequested();

        var fileReplacements = BuildStaticReplacements(resolvedPaths);
        var (resolvedTransientPaths, clearedForPet) = await ResolveTransientReplacementsAsync(
                objectKind,
                fileReplacements,
                waitRecordingTask,
                token)
            .ConfigureAwait(false);
        if (clearedForPet != null)
            fileReplacements.Clear();

        foreach (var replacement in resolvedTransientPaths.Select(c => new FileReplacement([.. c.Value], c.Key)))
            fileReplacements.Add(replacement);

        _transientResourceManager.CleanUpSemiTransientResources(objectKind, [.. fileReplacements]);

        fileReplacements = new HashSet<FileReplacement>(
            fileReplacements
                .Where(v => v.HasFileReplacement)
                .OrderBy(v => v.ResolvedPath, StringComparer.Ordinal),
            FileReplacementComparer.Instance);

        token.ThrowIfCancellationRequested();

        var toCompute = fileReplacements.Where(f => !f.IsFileSwap).ToArray();
        var resolvedPathArray = new string[toCompute.Length];
        for (var i = 0; i < toCompute.Length; i++)
        {
            resolvedPathArray[i] = toCompute[i].ResolvedPath;
        }

        var computedPaths = _fileCacheManager.GetFileHashesByPaths(resolvedPathArray);
        foreach (var file in toCompute)
        {
            token.ThrowIfCancellationRequested();
            file.Hash = computedPaths.TryGetValue(file.ResolvedPath, out var hash) ? hash : string.Empty;
        }

        fileReplacements.RemoveWhere(f => !f.IsFileSwap && string.IsNullOrEmpty(f.Hash));
        return fileReplacements;
    }

    private static readonly int _drawObjectOffset =
        (int)Marshal.OffsetOf<GameObject>(nameof(GameObject.DrawObject));

    private async Task<bool> CheckForNullDrawObject(IntPtr playerPointer)
    {
        nint basePtr = playerPointer;
        if (basePtr == nint.Zero)
            return true;

        if (_drawObjectTracking.HooksActive
            && _drawObjectTracking.TryGetDrawObject(basePtr, out var drawObject)
            && drawObject != nint.Zero)
        {
            return false;
        }

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!PtrGuard.LooksLikePtr(basePtr, _dalamudUtil.IsWine))
                return true;

            nint drawObjAddr = basePtr + _drawObjectOffset;

            if (!PtrGuard.IsReadable(drawObjAddr, (nuint)IntPtr.Size))
                return true;

            if (!PtrGuard.TryReadIntPtr(drawObjAddr, _dalamudUtil.IsWine, out var drawObj))
                return true;

            if (drawObj != 0 && !PtrGuard.LooksLikePtr(drawObj, _dalamudUtil.IsWine))
                return true;

            return drawObj == 0;
        }).ConfigureAwait(false);
    }

    private static bool IsCacheFresh(CacheEntry entry)
        => (DateTime.UtcNow - entry.CreatedUtc) <= _characterCacheTtl;

    private Task<CharacterDataFragment> CreateCharacterData(GameObjectHandler playerRelatedObject, CancellationToken ct)
        => CreateCharacterDataCoalesced(playerRelatedObject, ct);

    private async Task<CharacterDataFragment> CreateCharacterDataCoalesced(GameObjectHandler obj, CancellationToken ct)
    {
        var key = obj.Address;
        var allowCachedResult = obj.ObjectKind != ObjectKind.Player;

        if (allowCachedResult
            && _characterBuildCache.TryGetValue(key, out CacheEntry? cached)
            && cached is not null
            && IsCacheFresh(cached)
            && !_characterBuildInflight.TryGetExisting(key, out _))
            return cached.Fragment;

        Task<CharacterDataFragment> buildTask = _characterBuildInflight.GetOrStart(key, () => BuildAndCacheAsync(obj, key));

        if (allowCachedResult
            && _characterBuildCache.TryGetValue(key, out cached) && cached is not null)
        {
            var completed = await Task.WhenAny(buildTask, Task.Delay(_softReturnIfBusyAfter, ct)).ConfigureAwait(false);
            if (completed != buildTask && (DateTime.UtcNow - cached.CreatedUtc) <= TimeSpan.FromSeconds(5))
            {
                return cached.Fragment;
            }
        }

        return await WithCancellation(buildTask, ct).ConfigureAwait(false);
    }

    private async Task<CharacterDataFragment> BuildAndCacheAsync(GameObjectHandler obj, nint key)
    {
        using var cts = new CancellationTokenSource(_hardBuildTimeout);
        CharacterDataFragment fragment = await CreateCharacterDataInternal(obj, cts.Token).ConfigureAwait(false);

        _characterBuildCache[key] = new CacheEntry(fragment, DateTime.UtcNow);
        PruneCharacterCacheIfNeeded();

        return fragment;
    }

    private void PruneCharacterCacheIfNeeded()
    {
        if (_characterBuildCache.Count < 2048) return;

        var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(10);
        foreach (var kv in _characterBuildCache)
        {
            if (kv.Value.CreatedUtc < cutoff)
                _characterBuildCache.TryRemove(kv.Key, out _);
        }
    }

    private static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken ct)
        => await task.WaitAsync(ct).ConfigureAwait(false);

    private async Task<CharacterDataFragment> CreateCharacterDataInternal(GameObjectHandler playerRelatedObject, CancellationToken ct)
    {
        var objectKind = playerRelatedObject.ObjectKind;
        CharacterDataFragment fragment = objectKind == ObjectKind.Player ? new CharacterDataFragmentPlayer() : new();

        var logDebug = _logger.IsEnabled(LogLevel.Debug);
        var verboseDiagnostics = _configService.Current.VerboseDiagnosticLogging;

        _logger.LogDebug("Building character data for {obj}", playerRelatedObject);

        await EnsureObjectPresentAsync(playerRelatedObject, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var waitRecordingTask = _transientResourceManager.WaitForRecording(ct);

        await EnsureObjectReadyForCaptureAsync(
            playerRelatedObject,
            ActorDrawReadinessService.ActorDrawWaitOptions.WithGlobalBlockRetry(30000),
            ct).ConfigureAwait(false);

        // get all remaining paths and resolve them
        ct.ThrowIfCancellationRequested();

        var sw = OperationTimingProfile.StartStopwatch();

        Guid penumbraRequestId = Guid.Empty;
        ValueStopwatch penumbraSw = default;
        if (logDebug)
        {
            penumbraRequestId = Guid.NewGuid();
            penumbraSw = OperationTimingProfile.StartStopwatch();
            _logger.LogDebug("Penumbra GetCharacterData start {id} for {obj}", penumbraRequestId, playerRelatedObject);
        }

        var resolvedPaths = await _ipcManager.Penumbra.GetCharacterData(_logger, playerRelatedObject).ConfigureAwait(false);

        if (logDebug)
        {
            _logger.LogDebug("Penumbra GetCharacterData done {id} in {elapsedMs}ms (count={count})",
                penumbraRequestId,
                penumbraSw.ElapsedMilliseconds,
                resolvedPaths?.Count ?? -1);
        }

        if (resolvedPaths == null)
            throw new InvalidOperationException("Penumbra returned null data; couldn't proceed with character");
        ct.ThrowIfCancellationRequested();

        fragment.FileReplacements = BuildStaticReplacements(resolvedPaths);

        if (verboseDiagnostics)
        {
            _logger.LogDebug("== Static Replacements ==");
            foreach (var replacement in fragment.FileReplacements
                         .Where(i => i.HasFileReplacement)
                         .OrderBy(i => i.GamePaths.First(), StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogDebug("=> {repl}", replacement);
                ct.ThrowIfCancellationRequested();
            }
        }

        var transientTask = ResolveTransientReplacementsAsync(
            objectKind,
            fragment.FileReplacements,
            waitRecordingTask,
            ct);

        ct.ThrowIfCancellationRequested();

        var (resolvedTransientPaths, clearedForPet) = await transientTask.ConfigureAwait(false);
        if (clearedForPet != null)
            fragment.FileReplacements.Clear();

        if (verboseDiagnostics)
        {
            _logger.LogDebug("== Transient Replacements ==");
            foreach (var replacement in resolvedTransientPaths
                         .Select(c => new FileReplacement([.. c.Value], c.Key))
                         .OrderBy(f => f.ResolvedPath, StringComparer.Ordinal))
            {
                _logger.LogDebug("=> {repl}", replacement);
                fragment.FileReplacements.Add(replacement);
            }
        }
        else
        {
            foreach (var replacement in resolvedTransientPaths)
                fragment.FileReplacements.Add(new FileReplacement([.. replacement.Value], replacement.Key));
        }

        _transientResourceManager.CleanUpSemiTransientResources(objectKind, fragment.FileReplacements.ToList());

        fragment.FileReplacements = new HashSet<FileReplacement>(
            fragment.FileReplacements
                .Where(v => v.HasFileReplacement)
                .OrderBy(v => v.ResolvedPath, StringComparer.Ordinal),
            FileReplacementComparer.Instance);

        ct.ThrowIfCancellationRequested();

        Task<string> getHeelsOffset = _ipcManager.Heels.GetOffsetAsync();
        Task<string> getGlamourerData = _ipcManager.Glamourer.GetCharacterCustomizationAsync(playerRelatedObject.Address);
        Task<string?> getCustomizeData = _ipcManager.CustomizePlus.GetScaleAsync(playerRelatedObject.Address);
        Task<string> getHonorificTitle = _ipcManager.Honorific.GetTitle();
        Task<string?>? getMoodlesData = objectKind == ObjectKind.Player
            ? _ipcManager.Moodles.GetStatusAsync(playerRelatedObject.Address)
            : null;

        fragment.GlamourerString = await getGlamourerData.ConfigureAwait(false);
        var customizeScale = await getCustomizeData.ConfigureAwait(false);
        fragment.CustomizePlusScale = customizeScale ?? string.Empty;

        if (objectKind == ObjectKind.Player)
        {
            CharacterDataFragmentPlayer? playerFragment = fragment as CharacterDataFragmentPlayer ?? throw new InvalidOperationException("Failed to cast CharacterDataFragment to Player variant");
            playerFragment.ManipulationString = _ipcManager.Penumbra.GetMetaManipulations();

            playerFragment.HonorificData = await getHonorificTitle.ConfigureAwait(false);

            playerFragment.HeelsData = await getHeelsOffset.ConfigureAwait(false);

            playerFragment.MoodlesData = await getMoodlesData!.ConfigureAwait(false) ?? string.Empty;

            playerFragment.PetNamesData = _ipcManager.PetNames.GetLocalNames();
        }

        var toCompute = fragment.FileReplacements.Where(f => !f.IsFileSwap).ToArray();
        _logger.LogDebug("Getting Hashes for {amount} Files", toCompute.Length);

        var resolvedPathArray = new string[toCompute.Length];
        for (var i = 0; i < toCompute.Length; i++)
        {
            resolvedPathArray[i] = toCompute[i].ResolvedPath;
        }

        Dictionary<string, string> computedPaths = _fileCacheManager.GetFileHashesByPaths(resolvedPathArray);
        foreach (FileReplacement file in toCompute)
        {
            ct.ThrowIfCancellationRequested();
            file.Hash = computedPaths.TryGetValue(file.ResolvedPath, out var hash) ? hash : string.Empty;
        }

        var removed = fragment.FileReplacements.RemoveWhere(f => !f.IsFileSwap && string.IsNullOrEmpty(f.Hash));
        if (removed > 0)
            _logger.LogDebug("Removed {amount} of invalid files", removed);

        ct.ThrowIfCancellationRequested();

        IReadOnlyList<SkeletonDefinition>? activeSkeletons = null;
        var hasPapFiles = false;

        if (objectKind == ObjectKind.Player)
        {
            hasPapFiles = fragment.FileReplacements.Any(f =>
                !f.IsFileSwap && f.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));

            if (hasPapFiles)
            {
                activeSkeletons = await _dalamudUtil
                    .RunOnFrameworkThread(() => _papAnimationService.GetActiveSkeletonDefinitions(playerRelatedObject))
                    .ConfigureAwait(false);
            }

            try
            {
                if (hasPapFiles)
                {
                    await _animationPolicy.VerifyOutgoingPlayerAnimationBonesAsync(activeSkeletons, (CharacterDataFragmentPlayer)fragment, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to verify player animations, continuing without further verification");
            }
        }

        _logger.LogInformation("Building character data for {obj} took {time}ms",
            objectKind, sw.Elapsed.TotalMilliseconds);

        return fragment;
    }

    private async Task EnsureObjectPresentAsync(GameObjectHandler handler, CancellationToken ct)
    {
        var remaining = 10000;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();

            var obj = await _dalamudUtil.CreateGameObjectAsync(handler.Address).ConfigureAwait(false);
            if (await _dalamudUtil.IsObjectPresentAsync(obj).ConfigureAwait(false))
                return;

            _logger.LogTrace("Character is null but it shouldn't be, waiting");
            await Task.Delay(50, ct).ConfigureAwait(false);
            remaining -= 50;
        }
    }

    private static HashSet<FileReplacement> BuildStaticReplacements(Dictionary<string, HashSet<string>> resolvedPaths)
    {
        var set = new HashSet<FileReplacement>(FileReplacementComparer.Instance);

        foreach (var kvp in resolvedPaths)
        {
            var fr = new FileReplacement([.. kvp.Value], kvp.Key);
            if (!fr.HasFileReplacement) continue;

            var allAllowed = fr.GamePaths.All(g =>
                CacheMonitor.AllowedFileExtensions.Any(e => g.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

            if (!allAllowed) continue;

            set.Add(fr);
        }

        return set;
    }

    private async Task<(IReadOnlyDictionary<string, string[]> ResolvedPaths, HashSet<FileReplacement>? ClearedReplacements)>
        ResolveTransientReplacementsAsync(
            ObjectKind objectKind,
            HashSet<FileReplacement> staticReplacements,
            Task waitRecordingTask,
            CancellationToken ct)
    {
        await waitRecordingTask.ConfigureAwait(false);

        HashSet<FileReplacement>? clearedReplacements = null;

        if (objectKind == ObjectKind.Pet)
        {
            foreach (var item in staticReplacements.Where(i => i.HasFileReplacement).SelectMany(p => p.GamePaths))
            {
                if (_transientResourceManager.AddTransientResource(objectKind, item))
                    _logger.LogDebug("Marking static {item} for Pet as transient", item);
            }

            _logger.LogTrace("Clearing {count} Static Replacements for Pet", staticReplacements.Count);
            clearedReplacements = staticReplacements;
        }

        ct.ThrowIfCancellationRequested();

        List<string> pathsToClear = objectKind == ObjectKind.Pet
            ? []
            : [.. staticReplacements.SelectMany(c => c.GamePaths)];

        _transientResourceManager.ClearTransientPaths(objectKind, pathsToClear);

        var transientPaths = ManageSemiTransientData(objectKind);
        if (transientPaths.Count == 0)
            return (new Dictionary<string, string[]>(StringComparer.Ordinal), clearedReplacements);

        var resolved = await GetFileReplacementsFromPaths(transientPaths, new HashSet<string>(StringComparer.Ordinal))
            .ConfigureAwait(false);

        if (_maxTransientResolvedEntries > 0 && resolved.Count > _maxTransientResolvedEntries)
        {
            _logger.LogWarning("Transient entries ({resolved}) are above the threshold {max}; Please consider disable some mods (VFX have heavy load) to reduce transient load",
                resolved.Count,
                _maxTransientResolvedEntries);
        }

        return (resolved, clearedReplacements);
    }
    private async Task<IReadOnlyDictionary<string, string[]>> GetFileReplacementsFromPaths(
        HashSet<string> forwardResolve,
        HashSet<string> reverseResolve)
    {
        var forwardPaths = forwardResolve.ToArray();
        var reversePaths = reverseResolve.ToArray();
        if (forwardPaths.Length == 0 && reversePaths.Length == 0)
        {
            return new Dictionary<string, string[]>(StringComparer.Ordinal).AsReadOnly();
        }

        var (forward, reverse) = await _ipcManager.Penumbra.ResolvePathsAsync(forwardPaths, reversePaths).ConfigureAwait(false);
        return BuildResolvedPathMap(forwardPaths, reversePaths, forward, reverse);
    }

    internal static IReadOnlyDictionary<string, string[]> BuildResolvedPathMap(
        string[] forwardPaths,
        string[] reversePaths,
        string[] forward,
        string[][] reverse)
    {
        Dictionary<string, HashSet<string>> resolvedPaths = new(forwardPaths.Length + reversePaths.Length, StringComparer.Ordinal);
        for (int i = 0; i < forwardPaths.Length; i++)
        {
            AddResolvedPath(forward[i], forwardPaths[i]);
        }

        for (int i = 0; i < reversePaths.Length; i++)
        {
            foreach (string gamePath in reverse[i])
            {
                AddResolvedPath(reversePaths[i], gamePath);
            }
        }

        return resolvedPaths.ToDictionary(static entry => entry.Key, static entry => entry.Value.ToArray(), StringComparer.Ordinal);

        void AddResolvedPath(string filePath, string gamePath)
        {
            if (!resolvedPaths.TryGetValue(filePath, out HashSet<string>? gamePaths))
            {
                resolvedPaths[filePath] = gamePaths = new(StringComparer.Ordinal);
            }

            gamePaths.Add(FileReplacement.NormalizeGamePath(gamePath));
        }
    }

    private async Task EnsureObjectReadyForCaptureAsync(
        GameObjectHandler handler,
        ActorDrawReadinessService.ActorDrawWaitOptions options,
        CancellationToken token)
    {
        var ready = await _actorDrawReadiness
            .WaitUntilNotDrawingAsync(_logger, handler, Guid.NewGuid(), options, token)
            .ConfigureAwait(false);
        if (!ready)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Object did not become ready for capture: {handler}");
        }

        if (await CheckForNullDrawObject(handler.Address).ConfigureAwait(false))
            throw new InvalidOperationException("DrawObject became null during capture (actor despawned)");
    }

    private HashSet<string> ManageSemiTransientData(ObjectKind objectKind)
    {
        _transientResourceManager.PersistTransientResources(objectKind);

        HashSet<string> pathsToResolve = new(StringComparer.Ordinal);

        int scanned = 0, skippedEmpty = 0, skippedVfx = 0;

        foreach (var path in _transientResourceManager.GetSemiTransientResources(objectKind))
        {
            scanned++;

            if (string.IsNullOrEmpty(path))
            {
                skippedEmpty++;
                continue;
            }

            pathsToResolve.Add(path);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "ManageSemiTransientData({kind}): scanned={scanned}, added={added}, skippedEmpty={skippedEmpty}, skippedVfx={skippedVfx}",
                objectKind, scanned, pathsToResolve.Count, skippedEmpty, skippedVfx);
        }

        return pathsToResolve;
    }
}
