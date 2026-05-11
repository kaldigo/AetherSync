using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using LightlessSync.Utils;

namespace LightlessSync.Objects.Resources;

/// <summary> object root path kind </summary>
internal enum ObjectRootPathKind
{
    BgModel,
    FurnitureSharedGroup,
    Vfx,
}

/// <summary> resolved object root path status </summary>
internal enum ObjectResolvedRootPathStatus
{
    Ready,
    ResourceHooksUnavailable,
    InvalidRedirectKind,
    UnsupportedLocalFile,
}

/// <summary> resolved object root resource request </summary>
internal readonly record struct ObjectResolvedRootPath
{
    internal ObjectResolvedRootPath(
        string requestedPath,
        string createPath,
        string resolvedPath,
        string resourceCollectionId,
        ObjectResolvedPathKind resolvedPathKind,
        ObjectResolvedRootPathStatus status)
    {
        RequestedPath = requestedPath;
        CreatePath = createPath;
        ResolvedPath = resolvedPath;
        ResourceCollectionId = resourceCollectionId;
        ResolvedPathKind = resolvedPathKind;
        Status = status;
    }

    public string RequestedPath { get; } = string.Empty;
    public string CreatePath { get; } = string.Empty;
    public string ResolvedPath { get; } = string.Empty;
    public string ResourceCollectionId { get; } = string.Empty;
    public ObjectResolvedPathKind ResolvedPathKind { get; } = ObjectResolvedPathKind.GamePath;
    public ObjectResolvedRootPathStatus Status { get; } = ObjectResolvedRootPathStatus.Ready;

    public bool Redirected
        => !string.Equals(RequestedPath, ResolvedPath, StringComparison.OrdinalIgnoreCase);

    public bool IsReady
        => Status == ObjectResolvedRootPathStatus.Ready;

    public ObjectResolvedPath ToResolvedPath()
        => ResolvedPathKind == ObjectResolvedPathKind.LocalFile
            ? ObjectResolvedPath.FromLocalFile(ResolvedPath)
            : ObjectResolvedPath.FromGamePath(ResolvedPath);
}

/// <summary>
/// Resolves root object resource requests against the object owned resource collection set.
/// </summary>
internal interface IObjectPathResolver
{
    /// <summary>
    /// Resolves one root object resource request.
    /// </summary>
    /// <param name="snapshot">the object snapshot requesting the resource</param>
    /// <param name="kind">the root resource kind being created</param>
    /// <param name="requestedPath">the requested game path from the snapshot model</param>
    /// <returns>the resolved root resource request</returns>
    ObjectResolvedRootPath ResolveRootPath(ObjectSnapshot snapshot, ObjectRootPathKind kind, string requestedPath);
}

internal sealed class ObjectPathResolver : IObjectPathResolver
{
    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly IObjectFileReadService _fileReadService;
    private readonly IObjectResourceLoader _resourceLoader;

    public ObjectPathResolver(
        IObjectResolvedCollectionStore collectionStore,
        IObjectFileReadService fileReadService,
        IObjectResourceLoader resourceLoader)
    {
        _collectionStore = collectionStore;
        _fileReadService = fileReadService;
        _resourceLoader = resourceLoader;
    }

    public ObjectResolvedRootPath ResolveRootPath(ObjectSnapshot snapshot, ObjectRootPathKind kind, string requestedPath)
    {
        string normalizedRequestedPath = ObjectPathRules.NormalizeGamePath(requestedPath);
        string requestedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(snapshot.CollectionId);
        string resourceCollectionId = string.Empty;
        ObjectResolvedPath resolvedPath = ObjectResolvedPath.FromGamePath(normalizedRequestedPath);
        string createPath = normalizedRequestedPath;
        var status = ObjectResolvedRootPathStatus.Ready;
        if (requestedCollectionId.Length > 0
         && _collectionStore.TryGetCollection(requestedCollectionId, out ObjectCollectionResolveData collection)
         && collection.Redirects.Count > 0)
        {
            resourceCollectionId = requestedCollectionId;
            if (!_resourceLoader.CanResolveCollectionResources(kind))
            {
                status = ObjectResolvedRootPathStatus.ResourceHooksUnavailable;
            }
            else if (collection.TryResolvePath(normalizedRequestedPath, out ObjectResolvedPath redirectedPath))
            {
                resolvedPath = redirectedPath;
                if (!CanUseRootPath(kind, redirectedPath))
                {
                    status = ObjectResolvedRootPathStatus.InvalidRedirectKind;
                }
                else if (redirectedPath.Kind == ObjectResolvedPathKind.GamePath)
                {
                    createPath = redirectedPath.Path;
                }
            }
        }

        if (status == ObjectResolvedRootPathStatus.Ready
            && resolvedPath.IsLocalFile
            && !_fileReadService.CanLoadLocalFilePath(resolvedPath.Path))
        {
            status = ObjectResolvedRootPathStatus.UnsupportedLocalFile;
        }

        return new ObjectResolvedRootPath(
            normalizedRequestedPath,
            createPath,
            resolvedPath.Path,
            resourceCollectionId,
            resolvedPath.Kind,
            status);
    }

    private static bool CanUseRootPath(ObjectRootPathKind kind, ObjectResolvedPath resolvedPath)
        => CanUseRootPath(kind, resolvedPath.Kind, resolvedPath.Path);

    private static bool CanUseRootPath(ObjectRootPathKind kind, ObjectResolvedPathKind resolvedPathKind, string path)
        => kind switch
        {
            ObjectRootPathKind.BgModel
                => resolvedPathKind == ObjectResolvedPathKind.GamePath
                    ? ObjectPathRules.IsCatalogModelPath(path)
                    : resolvedPathKind == ObjectResolvedPathKind.LocalFile && AssetPathClassifier.IsModelPath(path),
            ObjectRootPathKind.FurnitureSharedGroup
                => resolvedPathKind == ObjectResolvedPathKind.GamePath
                    ? ObjectPathRules.IsCatalogSharedGroupPath(path)
                    : resolvedPathKind == ObjectResolvedPathKind.LocalFile && ObjectPathRules.IsSharedGroupPath(path),
            ObjectRootPathKind.Vfx
                => (resolvedPathKind is ObjectResolvedPathKind.GamePath or ObjectResolvedPathKind.LocalFile)
                    && ObjectPathRules.IsVfxPath(path),
            _ => false,
        };
}
