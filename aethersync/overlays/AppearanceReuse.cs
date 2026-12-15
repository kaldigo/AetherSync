using AetherSync.FileCache;
using AetherSync.LightlessConfiguration;
using AetherSync.Utils;
using LightlessSync.API.Data.Enum;
using Microsoft.Extensions.Logging;

namespace AetherSync.PlayerData.Pairs;

internal static class AppearanceReuse
{
    internal static readonly LocalAppearanceCatalog Catalog = new(
        (path,token) => FileCacheHashService.TryComputeStableRawFileHashes(path,out var hashes,out _,token)
            ? (hashes.Sha1,hashes.Blake3) : null,
        (path,hash,token) => FileCacheHashService.TryComputeStableRawFileHash(
            path,Crypto.DetectAlgo(hash),out var result,token)
            && string.Equals(hash,result.Hash,StringComparison.OrdinalIgnoreCase)
            && result.File.IsCurrent(path));
    internal static readonly SemaphoreSlim Worker = new(1,1);
    internal static RefitIndex? Refits { get; private set; }
    private static LightlessConfigService? _config;
    private static Func<CancellationToken,Task<string[]>>? _roots;
    internal static bool Enabled => _config?.Current.NativeAetherform ?? true;
    internal static bool IndexEnabled => Enabled && _config?.Current.ReuseReceivedRefits == true;
    internal static bool LocalEnabled => Enabled && _config?.Current.ReuseAetherformFiles == true;
    internal static long LocalHits, RefitHits, Requested, Completed, LocalBytes, Misses, Corrections, Indexed;

    internal static async Task InitializeAsync(PluginHostDependencies host, LightlessConfigService config,
        CancellationToken token)
    {
        _config = config;
        var ipc = host.PluginInterface.GetIpcSubscriber<string[]>("Aetherform.GetSyncResourceRoots.V1");
        _roots = ct => host.Framework.Run(() => ipc.HasFunction ? ipc.InvokeFunc() : Array.Empty<string>(),ct);
        Refits = new RefitIndex(Path.Combine(host.PluginInterface.ConfigDirectory.FullName,"refit-index-v1.json"));
        if (IndexEnabled) await Task.Run(Refits.Load,token).ConfigureAwait(false);
    }

    internal static async Task<string[]> RootsAsync(CancellationToken token)
    {
        if (_roots == null || !LocalEnabled) return [];
        try
        {
            var roots = await _roots(token).ConfigureAwait(false);
            return roots.Where(Path.IsPathFullyQualified).Where(p => !p.StartsWith(@"\\",StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        }
        catch (Exception) when (!token.IsCancellationRequested) { return []; }
    }

    internal static IEnumerable<string> LeaseKeys(string hash) =>
        IndexEnabled && Refits is { } index ? index.LeaseKeys(hash) : [hash];
}

internal sealed partial class PairAssetResolver
{
    // The existing resolver, recovery and forbidden-hash decisions always run first.
    // Never turn a file swap or policy rejection into a local replacement.
    private async Task ReuseAppearanceAsync(PairAssetResolutionSession session,CancellationToken token)
    {
        if (!AppearanceReuse.Enabled || AppearanceReuse.Refits is not { } index) return;
        var local = AppearanceReuse.LocalEnabled;
        var refits = AppearanceReuse.IndexEnabled;
        if (!local && !refits) return;
        var pending = session.Groups.Values.Where(g => g.Items.Any(i =>
            i.ObjectKind == ObjectKind.Player && LocalAppearanceCatalog.Supports(i.GamePath)
            && (i.Status == PairAssetResolutionStatus.Missing && !session.ReuseChecked.Contains(i.Hash)
                || refits && i.Status == PairAssetResolutionStatus.Resolved && RefitIndex.IsClothing(i.GamePath)
                    && !session.RefitsChecked.Contains(i.Hash)))).ToArray();
        if (pending.Length == 0) return;

        try
        {
            var extensions = pending.SelectMany(g => g.Items)
                .Where(i => i.ObjectKind == ObjectKind.Player && i.Status == PairAssetResolutionStatus.Missing
                    && LocalAppearanceCatalog.Supports(i.GamePath) && !session.ReuseChecked.Contains(i.Hash))
                .Select(i => i.GamePathExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var roots = local && extensions.Count != 0 ? await AppearanceReuse.RootsAsync(token).ConfigureAwait(false)
                : Array.Empty<string>();
            if (!await AppearanceReuse.Worker.WaitAsync(150,token).ConfigureAwait(false)) return;
            try
            {
                await Task.Run(async () =>
                {
                    if (refits) index.Load();
                    if (roots.Length != 0) AppearanceReuse.Catalog.Refresh(roots,extensions,token);
                    foreach (var group in pending)
                    {
                        token.ThrowIfCancellationRequested();
                        var hash = group.Download.Hash;
                        if (!FileCacheKey.TryNormalizeHash(hash,out _) || _downloadManager.IsForbiddenHash(hash))
                            continue;
                        bool first = session.ReuseChecked.Add(hash);
                        bool counted = false;
                        foreach (var item in group.Items)
                        {
                            if (item.ObjectKind != ObjectKind.Player || !LocalAppearanceCatalog.Supports(item.GamePath))
                                continue;
                            bool clothing = refits && RefitIndex.IsClothing(item.GamePath);
                            if (item.Status == PairAssetResolutionStatus.Resolved && clothing &&
                                !session.RefitsChecked.Contains(hash))
                            {
                                ObserveRefit(session,item,index,token);
                                continue;
                            }
                            if (!first || item.Status != PairAssetResolutionStatus.Missing) continue;
                            string? source = null;
                            if (clothing)
                            {
                                var hint = index.Find(RefitIndex.Slot(item.GamePath),hash);
                                if (hint != null && !_downloadManager.IsForbiddenHash(hint.Storage))
                                {
                                    var candidate = await _fileDbManager.FindVerifiedDownloadSourceAsync(
                                        hash,hint.Storage,".mdl",token).ConfigureAwait(false);
                                    if (candidate is { } verified && verified.File.IsCurrent(verified.Path))
                                        source = verified.Path;
                                    else index.Forget(hint);
                                }
                            }
                            bool managed = source != null;
                            if (source == null && roots.Length != 0 && AppearanceReuse.LocalEnabled)
                                source = AppearanceReuse.Catalog.Resolve(hash,item.GamePathExtension,token);
                            if (source == null || _downloadManager.IsForbiddenHash(hash) ||
                                ResolvePreferredPath(session,group,item,source) is not { } path)
                            {
                                Interlocked.Increment(ref AppearanceReuse.Misses);
                                TraceReuse(session,item,"fallback",0);
                                continue;
                            }
                            var bytes = new FileInfo(source).Length;
                            TrackMaterialIfNeeded(item,path);
                            session.SetWorkItemState(item,PairAssetResolutionStatus.Resolved,path);
                            if (managed) Interlocked.Increment(ref AppearanceReuse.RefitHits);
                            else Interlocked.Increment(ref AppearanceReuse.LocalHits);
                            if (!counted) Interlocked.Add(ref AppearanceReuse.LocalBytes,bytes);
                            counted = true;
                            TraceReuse(session,item,managed ? "managed-refit" : "local-af",bytes);
                        }
                        if (group.Items.All(i => !i.NeedsResolution)) session.RefitsChecked.Add(hash);
                    }
                },token).ConfigureAwait(false);
            }
            finally
            {
                try { if (refits && index.Dirty) await Task.Run(index.Flush).ConfigureAwait(false); }
                finally { AppearanceReuse.Worker.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _logger.LogDebug(error,"Optional appearance lookup failed. Continuing ordinary asset resolution.");
        }
    }

    private void ObserveRefit(PairAssetResolutionSession session, PairAssetResolutionWorkItem item,
        RefitIndex index,CancellationToken token)
    {
        // Only learn original managed models, never derived decimations or a
        // sender's local mod path. Both hashes must come from the same file generation.
        var hash = item.Hash.ToUpperInvariant();
        var entry = _fileDbManager.FindOriginalWithExtension(hash,".mdl",cacheOnly:true);
        if (entry == null) return;
        var slot = RefitIndex.Slot(item.GamePath);
        var known = index.Find(slot,hash);
        if (known?.Storage == hash)
        {
            if (!session.Transferred.Contains(hash))
            {
                Interlocked.Increment(ref AppearanceReuse.RefitHits);
                TraceReuse(session,item,"indexed-refit",0);
            }
            return;
        }
        if (!FileCacheHashService.TryComputeStableRawFileHashes(entry.ResolvedFilepath,out var both,out var file,token))
            return;
        var row = new RefitIndex.Row(slot,both.Sha1.ToUpperInvariant(),both.Blake3.ToUpperInvariant(),hash);
        if (hash != row.Sha1 && hash != row.Blake3) return;
        index.Add(row);
        Interlocked.Increment(ref AppearanceReuse.Indexed);
        TraceReuse(session,item,"learned-refit",file.Length);
    }

    private static void TraceReuse(PairAssetResolutionSession session, PairAssetResolutionWorkItem item,
        string source,long bytes)
    {
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("reuse",()=>new {operation=session.ApplicationBase,
                game=AppearanceTrace.Game(item.GamePath),hash=item.Hash,source,bytes});
    }
}
