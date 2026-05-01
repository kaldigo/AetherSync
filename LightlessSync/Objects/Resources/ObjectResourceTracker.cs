using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;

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
    private Guid _ownerId;
    private ObjectResourceScope _scope;

    public bool IsRegistered
        => _handle != nint.Zero;

    public void Update(IObjectResourceTracker tracker, nint handle, ObjectResourceScope scope)
    {
        _ownerId = _ownerId == Guid.Empty ? Guid.NewGuid() : _ownerId;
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

        tracker.RegisterOrUpdateRootHandle(handle, _ownerId, scope);
        _handle = handle;
        _scope = scope;
    }

    public void Clear(IObjectResourceTracker tracker)
    {
        if (_handle == nint.Zero)
        {
            return;
        }

        tracker.RemoveRootHandle(_handle, _ownerId);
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
    /// <param name="ownerId">the local scene object registration owner</param>
    /// <param name="handleScope">the tracked collection scope for that handle</param>
    void RegisterOrUpdateRootHandle(nint resourceHandleAddress, Guid ownerId, ObjectResourceScope handleScope);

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
    /// <param name="ownerId">the local scene object registration owner</param>
    /// <returns>true when an entry was removed</returns>
    bool RemoveRootHandle(nint resourceHandleAddress, Guid ownerId);

    /// <summary>
    /// Removes one tracked resource handle scope.
    /// </summary>
    /// <param name="resourceHandleAddress">the native tracked resource handle address</param>
    /// <returns>true when a tracked entry was removed</returns>
    bool RemoveTrackedHandle(nint resourceHandleAddress);
}

internal sealed class ObjectResourceTracker : IObjectResourceTracker
{
    private sealed class TrackedHandleScopes
    {
        public readonly Dictionary<Guid, ObjectResourceScope> RootScopes = [];
        public readonly HashSet<ObjectResourceScope> RedirectedScopes = [];
    }

    private readonly ILogger<ObjectResourceTracker> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<nint, TrackedHandleScopes> _handleScopes = [];

    public ObjectResourceTracker(ILogger<ObjectResourceTracker> logger)
    {
        _logger = logger;
    }

    public void RegisterOrUpdateRootHandle(nint resourceHandleAddress, Guid ownerId, ObjectResourceScope handleScope)
    {
        ValidateHandleRegistration(resourceHandleAddress, handleScope);
        if (ownerId == Guid.Empty)
        {
            throw new ArgumentException("root handle owner id must not be empty", nameof(ownerId));
        }

        lock (_lock)
        {
            TrackedHandleScopes trackedScopes = GetOrAddTrackedScopes(resourceHandleAddress);
            trackedScopes.RootScopes[ownerId] = handleScope;
            LogConflictingScopes(resourceHandleAddress, trackedScopes);
        }
    }

    public void RegisterOrUpdateHandleScope(nint resourceHandleAddress, ObjectResourceScope handleScope)
    {
        ValidateHandleRegistration(resourceHandleAddress, handleScope);

        lock (_lock)
        {
            TrackedHandleScopes trackedScopes = GetOrAddTrackedScopes(resourceHandleAddress);
            trackedScopes.RedirectedScopes.Add(handleScope);
            LogConflictingScopes(resourceHandleAddress, trackedScopes);
        }
    }

    public bool TryGetHandleScope(nint resourceHandleAddress, out ObjectResourceScope handleScope)
    {
        handleScope = default;
        lock (_lock)
        {
            if (!_handleScopes.TryGetValue(resourceHandleAddress, out TrackedHandleScopes? trackedScopes))
            {
                return false;
            }

            return TryResolveSingleScope(resourceHandleAddress, trackedScopes, out handleScope);
        }
    }

    public bool RemoveRootHandle(nint resourceHandleAddress, Guid ownerId)
    {
        if (resourceHandleAddress == nint.Zero || ownerId == Guid.Empty)
        {
            return false;
        }

        lock (_lock)
        {
            if (!_handleScopes.TryGetValue(resourceHandleAddress, out TrackedHandleScopes? trackedScopes))
            {
                return false;
            }

            bool removed = trackedScopes.RootScopes.Remove(ownerId);
            bool empty = trackedScopes.RootScopes.Count == 0 && trackedScopes.RedirectedScopes.Count == 0;
            if (empty)
            {
                _handleScopes.Remove(resourceHandleAddress);
            }

            return removed;
        }
    }

    public bool RemoveTrackedHandle(nint resourceHandleAddress)
    {
        if (resourceHandleAddress == nint.Zero)
        {
            return false;
        }

        lock (_lock)
        {
            return _handleScopes.Remove(resourceHandleAddress);
        }
    }

    private TrackedHandleScopes GetOrAddTrackedScopes(nint resourceHandleAddress)
    {
        if (_handleScopes.TryGetValue(resourceHandleAddress, out TrackedHandleScopes? trackedScopes))
        {
            return trackedScopes;
        }

        trackedScopes = new TrackedHandleScopes();
        _handleScopes.Add(resourceHandleAddress, trackedScopes);
        return trackedScopes;
    }

    private static void ValidateHandleRegistration(nint resourceHandleAddress, ObjectResourceScope handleScope)
    {
        if (resourceHandleAddress == nint.Zero)
        {
            throw new ArgumentException("resource handle address must not be zero", nameof(resourceHandleAddress));
        }

        if (handleScope.ResourceCollectionId.Length == 0 || handleScope.ResolvedPath.Length == 0)
        {
            throw new ArgumentException("tracked handle scope must include collection id and resolved path", nameof(handleScope));
        }
    }

    private bool TryResolveSingleScope(
        nint resourceHandleAddress,
        TrackedHandleScopes trackedScopes,
        out ObjectResourceScope handleScope)
    {
        handleScope = default;
        bool hasScope = false;
        foreach (ObjectResourceScope scope in trackedScopes.RootScopes.Values)
        {
            if (!TryAcceptScope(resourceHandleAddress, scope, ref handleScope, ref hasScope))
            {
                return false;
            }
        }

        foreach (ObjectResourceScope scope in trackedScopes.RedirectedScopes)
        {
            if (!TryAcceptScope(resourceHandleAddress, scope, ref handleScope, ref hasScope))
            {
                return false;
            }
        }

        return hasScope;
    }

    private bool TryAcceptScope(
        nint resourceHandleAddress,
        ObjectResourceScope scope,
        ref ObjectResourceScope currentScope,
        ref bool hasScope)
    {
        if (!hasScope)
        {
            currentScope = scope;
            hasScope = true;
            return true;
        }

        if (currentScope == scope)
        {
            return true;
        }

        _logger.LogDebug(
            "skipping object resource scope for shared handle 0x{HandleAddress:X} because it has conflicting collection scopes",
            (ulong)resourceHandleAddress);
        currentScope = default;
        return false;
    }

    private void LogConflictingScopes(nint resourceHandleAddress, TrackedHandleScopes trackedScopes)
    {
        if (!HasConflictingScopes(trackedScopes))
        {
            return;
        }

        _logger.LogDebug(
            "tracked object resource handle 0x{HandleAddress:X} has multiple collection scopes and dependent loads will not guess a collection",
            (ulong)resourceHandleAddress);
    }

    private static bool HasConflictingScopes(TrackedHandleScopes trackedScopes)
    {
        bool hasScope = false;
        ObjectResourceScope currentScope = default;
        foreach (ObjectResourceScope scope in trackedScopes.RootScopes.Values)
        {
            if (!TryMatchScope(scope, ref currentScope, ref hasScope))
            {
                return true;
            }
        }

        foreach (ObjectResourceScope scope in trackedScopes.RedirectedScopes)
        {
            if (!TryMatchScope(scope, ref currentScope, ref hasScope))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchScope(ObjectResourceScope scope, ref ObjectResourceScope currentScope, ref bool hasScope)
    {
        if (!hasScope)
        {
            currentScope = scope;
            hasScope = true;
            return true;
        }

        return currentScope == scope;
    }
}
