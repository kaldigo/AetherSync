using Dalamud.Plugin.Services;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Utils;

namespace LightlessSync.Objects.Resources;

/// <summary> supported resolved object path kinds </summary>
internal enum ObjectResolvedPathKind
{
    GamePath,
    LocalFile,
}

/// <summary> one resolved object resource path </summary>
internal readonly record struct ObjectResolvedPath
{
    private ObjectResolvedPath(ObjectResolvedPathKind kind, string path)
    {
        Kind = kind;
        Path = path;
    }

    public ObjectResolvedPathKind Kind { get; } = ObjectResolvedPathKind.GamePath;
    public string Path { get; } = string.Empty;

    public bool IsLocalFile
        => Kind == ObjectResolvedPathKind.LocalFile;

    public static ObjectResolvedPath FromGamePath(string path)
        => new(ObjectResolvedPathKind.GamePath, ObjectResourcePathUtility.NormalizeGamePath(path));

    public static ObjectResolvedPath FromLocalFile(string path)
        => new(ObjectResolvedPathKind.LocalFile, ObjectResourcePathUtility.NormalizeLocalFilePath(path));

    public static bool TryCreate(string path, out ObjectResolvedPath resolvedPath)
    {
        if (ObjectResourcePathUtility.IsLocalFilePath(path))
        {
            var normalizedLocalFilePath = ObjectResourcePathUtility.NormalizeLocalFilePath(path);
            if (normalizedLocalFilePath.Length == 0)
            {
                resolvedPath = default;
                return false;
            }

            resolvedPath = new ObjectResolvedPath(ObjectResolvedPathKind.LocalFile, normalizedLocalFilePath);
            return true;
        }

        var normalizedGamePath = ObjectResourcePathUtility.NormalizeGamePath(path);
        if (normalizedGamePath.Length == 0)
        {
            resolvedPath = default;
            return false;
        }

        resolvedPath = new ObjectResolvedPath(ObjectResolvedPathKind.GamePath, normalizedGamePath);
        return true;
    }
}

/// <summary> one requested object resource redirect rule </summary>
internal readonly record struct ObjectPathRedirection
{
    public ObjectPathRedirection(string requestedPath, ObjectResolvedPath resolvedPath)
    {
        RequestedPath = ObjectResourcePathUtility.NormalizeGamePath(requestedPath);
        ResolvedPath = resolvedPath;
    }

    public string RequestedPath { get; } = string.Empty;
    public ObjectResolvedPath ResolvedPath { get; } = default;
}

/// <summary> object resource path helpers for game paths and local files </summary>
internal static class ObjectResourcePathUtility
{
    public static bool IsLocalFilePath(string path)
        => ObjectLocalFilePathUtility.IsLocalFilePath(path);

    public static string NormalizeGamePath(string path)
        => ObjectPathRules.NormalizeGamePath(path);

    public static string NormalizeLocalFilePath(string path)
        => ObjectLocalFilePathUtility.NormalizeLocalFilePath(path);

    public static string NormalizeTrackedPath(string path)
    {
        string unscopedPath = ObjectScopedResourcePathUtility.Strip(path);
        return IsLocalFilePath(unscopedPath)
            ? NormalizeLocalFilePath(unscopedPath)
            : NormalizeGamePath(unscopedPath);
    }

    public static bool Exists(IDataManager gameData, ObjectResolvedPath resolvedPath)
        => resolvedPath.Kind switch
        {
            ObjectResolvedPathKind.GamePath => gameData.FileExists(resolvedPath.Path),
            ObjectResolvedPathKind.LocalFile => ObjectLocalFilePathUtility.FileExists(resolvedPath.Path),
            _ => false,
        };

    public static bool Exists(IDataManager gameData, ObjectResolvedRootPath resolvedPath)
        => resolvedPath.IsReady && Exists(gameData, resolvedPath.ToResolvedPath());

    public static bool IsSupportedRedirection(string requestedPath, ObjectResolvedPath resolvedPath)
    {
        string normalizedRequestedPath = NormalizeGamePath(requestedPath);
        return normalizedRequestedPath.Length > 0
            && resolvedPath.Path.Length > 0
            && IsSupportedResolvedPath(resolvedPath)
            && HasMatchingResourceKind(normalizedRequestedPath, resolvedPath);
    }

    public static bool HasExtension(string path, string extension)
        => !string.IsNullOrWhiteSpace(path)
            && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private static bool HasMatchingResourceKind(string requestedPath, ObjectResolvedPath resolvedPath)
    {
        ObjectResourcePathKind requestedKind = ObjectPathRules.ClassifyObjectResourcePath(requestedPath);
        return requestedKind != ObjectResourcePathKind.Unknown
            && requestedKind == ObjectPathRules.ClassifyObjectResourcePath(resolvedPath.Path);
    }

    private static bool IsSupportedResolvedPath(ObjectResolvedPath resolvedPath)
        => resolvedPath.Kind != ObjectResolvedPathKind.LocalFile
        || !ObjectPathRules.IsSoundPath(resolvedPath.Path);
}
