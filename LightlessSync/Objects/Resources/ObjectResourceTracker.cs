using LightlessSync.Objects.Utils;
using System.Collections.Concurrent;

namespace LightlessSync.Objects.Resources;

/// <summary> one tracked object resource handle scope </summary>
internal readonly record struct ObjectResourceScope
{
    internal ObjectResourceScope(string resourceCollectionId, string resolvedPath)
    {
        ResourceCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(resourceCollectionId);
        ResolvedPath = ObjectResourcePathUtility.NormalizeTrackedPath(resolvedPath);
    }

    public string ResourceCollectionId { get; } = string.Empty;
    public string ResolvedPath { get; } = string.Empty;
}

/// <summary> tracked native object root resource handle registration </summary>
internal struct ObjectResourceHandleRegistration
{
    private nint _handle;
    private ObjectResourceScope _scope;

    public bool IsRegistered
        => _handle != nint.Zero;

    public void Update(IObjectResourceTracker tracker, nint handle, ObjectResourceScope scope)
    {
        if (handle == nint.Zero || scope.ResourceCollectionId.Length == 0 || scope.ResolvedPath.Length == 0)
        {
            Clear(tracker);
            return;
        }

        if (_handle == handle && _scope == scope)
        {
            return;
        }

        if (_handle != handle)
        {
            Clear(tracker);
        }

        tracker.RegisterOrUpdateRootHandle(handle, scope);
        _handle = handle;
        _scope = scope;
    }

    public void Clear(IObjectResourceTracker tracker)
    {
        if (_handle == nint.Zero)
        {
            return;
        }

        tracker.RemoveRootHandle(_handle);
        _handle = nint.Zero;
        _scope = default;
    }
}

/// <summary>
/// Stores object owned root and redirected resource handles so dependent loads can recover collection context later.
/// </summary>
internal interface IObjectResourceTracker
{
    /// <summary>
    /// Registers or replaces one root resource handle scope.
    /// </summary>
    /// <param name="resourceHandleAddress">the native root resource handle address</param>
    /// <param name="handleScope">the tracked collection scope for that handle</param>
    void RegisterOrUpdateRootHandle(nint resourceHandleAddress, ObjectResourceScope handleScope);

    /// <summary>
    /// Registers or replaces one redirected resource handle scope.
    /// </summary>
    /// <param name="resourceHandleAddress">the native redirected resource handle address</param>
    /// <param name="handleScope">the tracked collection scope for that handle</param>
    void RegisterOrUpdateHandleScope(nint resourceHandleAddress, ObjectResourceScope handleScope);

    /// <summary>
    /// Tries to resolve one tracked resource handle scope.
    /// </summary>
    /// <param name="resourceHandleAddress">the native tracked resource handle address</param>
    /// <param name="handleScope">the tracked scope metadata when found</param>
    /// <returns>true when the handle scope is currently registered</returns>
    bool TryGetHandleScope(nint resourceHandleAddress, out ObjectResourceScope handleScope);

    /// <summary>
    /// Removes one registered root resource handle scope.
    /// </summary>
    /// <param name="resourceHandleAddress">the native root resource handle address</param>
    /// <returns>true when an entry was removed</returns>
    bool RemoveRootHandle(nint resourceHandleAddress);

    /// <summary>
    /// Removes one tracked resource handle scope.
    /// </summary>
    /// <param name="resourceHandleAddress">the native tracked resource handle address</param>
    /// <returns>true when a tracked entry was removed</returns>
    bool RemoveTrackedHandle(nint resourceHandleAddress);
}

internal sealed class ObjectResourceTracker : IObjectResourceTracker
{
    private readonly ConcurrentDictionary<nint, ObjectResourceScope> _handleScopes = new();

    public void RegisterOrUpdateRootHandle(nint resourceHandleAddress, ObjectResourceScope handleScope)
        => RegisterOrUpdateHandleScope(resourceHandleAddress, handleScope);

    public void RegisterOrUpdateHandleScope(nint resourceHandleAddress, ObjectResourceScope handleScope)
    {
        if (resourceHandleAddress == nint.Zero)
        {
            throw new ArgumentException("resource handle address must not be zero", nameof(resourceHandleAddress));
        }

        if (handleScope.ResourceCollectionId.Length == 0 || handleScope.ResolvedPath.Length == 0)
        {
            throw new ArgumentException("tracked handle scope must include collection id and resolved path", nameof(handleScope));
        }

        _handleScopes[resourceHandleAddress] = handleScope;
    }

    public bool TryGetHandleScope(nint resourceHandleAddress, out ObjectResourceScope handleScope)
        => _handleScopes.TryGetValue(resourceHandleAddress, out handleScope);

    public bool RemoveRootHandle(nint resourceHandleAddress)
        => RemoveTrackedHandle(resourceHandleAddress);

    public bool RemoveTrackedHandle(nint resourceHandleAddress)
    {
        if (resourceHandleAddress == nint.Zero)
        {
            return false;
        }

        return _handleScopes.TryRemove(resourceHandleAddress, out _);
    }
}
