using LightlessSync.Objects.Models;
using LightlessSync.Objects.Resources;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Utils;
using System.Collections.Immutable;

namespace LightlessSync.Objects.Collections;

internal sealed record ObjectCollectionResolveResult
{
    public ObjectCollectionResolveState ResolveState { get; init; } = ObjectCollectionResolveState.Inactive;
    public string StatusText { get; init; } = string.Empty;
    public bool KeepLastGoodSnapshot { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<ObjectPathRedirection> Redirects { get; init; } = [];
}

/// <summary> resolves authored object collections into runtime resource snapshots </summary>
internal interface IObjectCollectionResolver
{
    /// <summary> resolves one authored object collection into runtime redirect rules </summary>
    /// <param name="collection">the authored collection to resolve</param>
    /// <param name="usageSnapshots">the current object snapshots using that collection</param>
    /// <param name="cancellationToken">the cancellation token for the operation</param>
    /// <returns>the resolve result for that collection</returns>
    Task<ObjectCollectionResolveResult> ResolveAsync(
        ObjectCollection collection,
        IReadOnlyList<ObjectSnapshot> usageSnapshots,
        CancellationToken cancellationToken);
}

internal sealed class ObjectCollectionResolver : IObjectCollectionResolver
{
    private readonly IObjectModDataSource _modDataSource;
    private readonly IObjectAssetIndex _assetIndex;

    public ObjectCollectionResolver(IObjectModDataSource modDataSource, IObjectAssetIndex assetIndex)
    {
        _modDataSource = modDataSource;
        _assetIndex = assetIndex;
    }

    public async Task<ObjectCollectionResolveResult> ResolveAsync(
        ObjectCollection collection,
        IReadOnlyList<ObjectSnapshot> usageSnapshots,
        CancellationToken cancellationToken)
    {
        if (usageSnapshots.Count == 0)
        {
            return new ObjectCollectionResolveResult
            {
                ResolveState = ObjectCollectionResolveState.Inactive,
                StatusText = "collection has no active object usage",
            };
        }

        Dictionary<string, ObjectResolvedPath> resolvedPaths = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reachablePaths = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> probedPaths = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> pendingPaths = new();
        List<string> warnings = [];

        AddUsageRootPaths(usageSnapshots, reachablePaths, pendingPaths);
        if (reachablePaths.Count == 0)
        {
            return new ObjectCollectionResolveResult
            {
                ResolveState = ObjectCollectionResolveState.Inactive,
                StatusText = "collection has no object resource paths in active usage",
            };
        }

        while (pendingPaths.Count > 0)
        {
            HashSet<string> requestedPaths = DrainPendingPaths(pendingPaths, probedPaths);
            if (requestedPaths.Count == 0)
            {
                continue;
            }

            ObjectModResolveResult resolveResult = await _modDataSource.ResolvePathsAsync(
                collection,
                requestedPaths,
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(resolveResult.Warnings);
            if (resolveResult.ResolveState != ObjectCollectionResolveState.Ready)
            {
                return new ObjectCollectionResolveResult
                {
                    ResolveState = resolveResult.ResolveState,
                    StatusText = resolveResult.StatusText,
                    Warnings = ObjectCollectionDiagnosticUtility.NormalizeWarnings(warnings),
                    KeepLastGoodSnapshot = resolveResult.KeepLastGoodSnapshot,
                };
            }

            foreach (string requestedPath in requestedPaths)
            {
                probedPaths.Add(requestedPath);
            }

            foreach ((string requestedPath, ObjectResolvedPath resolvedPath) in resolveResult.ResolvedPaths)
            {
                if (reachablePaths.Contains(requestedPath))
                {
                    resolvedPaths[requestedPath] = resolvedPath;
                }
            }

            foreach (string requestedPath in requestedPaths)
            {
                ObjectResolvedPath effectivePath = resolvedPaths.TryGetValue(requestedPath, out ObjectResolvedPath resolvedPath)
                    ? resolvedPath
                    : ObjectResolvedPath.FromGamePath(requestedPath);
                foreach (string dependencyPath in _assetIndex.GetCollectionPathDependencies(requestedPath, effectivePath))
                {
                    AddReachablePath(reachablePaths, pendingPaths, dependencyPath);
                }
            }
        }

        if (resolvedPaths.Count == 0)
        {
            return new ObjectCollectionResolveResult
            {
                ResolveState = ObjectCollectionResolveState.Inactive,
                StatusText = "assigned Penumbra mods expose no redirects used by the active objects in this collection",
                Warnings = ObjectCollectionDiagnosticUtility.NormalizeWarnings(warnings),
            };
        }

        ImmutableArray<ObjectPathRedirection>.Builder redirectBuilder = ImmutableArray.CreateBuilder<ObjectPathRedirection>(resolvedPaths.Count);
        foreach ((string requestedPath, ObjectResolvedPath resolvedPath) in resolvedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reachablePaths.Contains(requestedPath))
            {
                continue;
            }

            redirectBuilder.Add(new ObjectPathRedirection(
                requestedPath,
                resolvedPath));
        }

        return new ObjectCollectionResolveResult
        {
            ResolveState = redirectBuilder.Count == 0
                ? ObjectCollectionResolveState.Inactive
                : ObjectCollectionResolveState.Ready,
            StatusText = redirectBuilder.Count == 0
                ? "assigned Penumbra mods expose no redirects used by the active objects in this collection"
                : $"resolved {redirectBuilder.Count} redirected object resource paths used by {usageSnapshots.Count} objects",
            Warnings = ObjectCollectionDiagnosticUtility.NormalizeWarnings(warnings),
            Redirects = redirectBuilder.ToImmutable(),
        };
    }

    private static void AddUsageRootPaths(
        IReadOnlyList<ObjectSnapshot> usageSnapshots,
        HashSet<string> reachablePaths,
        Queue<string> pendingPaths)
    {
        foreach (ObjectSnapshot snapshot in usageSnapshots)
        {
            AddReachablePath(reachablePaths, pendingPaths, ObjectSnapshotUtility.GetRootResourcePath(snapshot));
        }
    }

    private static HashSet<string> DrainPendingPaths(Queue<string> pendingPaths, ISet<string> probedPaths)
    {
        HashSet<string> requestedPaths = new(StringComparer.OrdinalIgnoreCase);
        while (pendingPaths.Count > 0)
        {
            string requestedPath = pendingPaths.Dequeue();
            if (!probedPaths.Contains(requestedPath))
            {
                requestedPaths.Add(requestedPath);
            }
        }

        return requestedPaths;
    }

    private static void AddReachablePath(
        ISet<string> reachablePaths,
        Queue<string> pendingPaths,
        string path)
    {
        string normalizedPath = ObjectPathRules.NormalizeGamePath(path);
        if (normalizedPath.Length == 0 || !reachablePaths.Add(normalizedPath))
        {
            return;
        }

        pendingPaths.Enqueue(normalizedPath);
    }
}
