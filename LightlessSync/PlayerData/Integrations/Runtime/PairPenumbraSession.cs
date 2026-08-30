using System.Collections.Immutable;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;

namespace LightlessSync.PlayerData.Integrations;

/// <summary>Recorded state of the Penumbra collection used by one pair handler.</summary>
internal sealed record PairPenumbraSessionSnapshot(
    PenumbraTemporaryCollectionHandle Handle,
    PairTarget? Assignment,
    ImmutableDictionary<string, string> ModPaths,
    string Manipulation,
    long DiagnosticBytes,
    Guid? CleanupId)
{
    public Guid CollectionId => Handle.CollectionId;

    public bool IsQuiesced => CleanupId is not null;

    public bool Matches(IReadOnlyDictionary<string, string> paths, string manipulation)
    {
        return string.Equals(Manipulation, manipulation, StringComparison.Ordinal) &&
               ModPaths.Count == paths.Count &&
               paths.All(entry =>
                   ModPaths.TryGetValue(entry.Key, out var value) &&
                   string.Equals(value, entry.Value, StringComparison.Ordinal));
    }

    public bool IsAssignedTo(PairTarget target)
    {
        return Assignment is { } assigned &&
               assigned.Lease == target.Lease &&
               assigned.ObjectIndex == target.ObjectIndex;
    }
}

/// <summary>Stores and updates the Penumbra collection used by one pair handler.</summary>
internal sealed class PairPenumbraSession : IDisposable
{
    private static readonly ImmutableDictionary<string, string> EmptyPaths =
        ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private PairPenumbraSessionSnapshot? _current;
    private bool _disposed;

    public PairPenumbraSessionSnapshot? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool TryAdoptJanitorOwnedCollection(PenumbraTemporaryCollectionHandle handle)
    {
        var adopted = false;
        var admitted = handle.TryRun(() =>
        {
            lock (_gate)
            {
                if (_disposed || _current is not null)
                {
                    return;
                }

                _current = new PairPenumbraSessionSnapshot(handle, null, EmptyPaths, string.Empty, -1, null);
                adopted = true;
            }
        });
        return admitted && adopted;
    }

    public bool TryActivateRuntimeSession(PenumbraRuntimeSession runtimeSession, out Guid? invalidatedCollection)
    {
        Guid? invalidated = null;
        var activated = false;
        var admitted = runtimeSession.TryRun(() =>
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                activated = true;
                if (_current is not { } existing)
                {
                    return;
                }

                if (existing.Handle.BelongsTo(runtimeSession))
                {
                    return;
                }

                _current = null;
                invalidated = existing.CollectionId;
            }
        });
        invalidatedCollection = invalidated;
        return admitted && activated;
    }

    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        IReadOnlyDictionary<string, string> paths, string manipulation, long diagnosticBytes,
        PairTarget? assignment = null)
    {
        return TryAcknowledgeState(expectedCollection, paths.ToImmutableDictionary(StringComparer.Ordinal), manipulation,
            diagnosticBytes, assignment);
    }

    public bool TryAcknowledgeState(PairPenumbraSessionSnapshot expectedCollection,
        ImmutableDictionary<string, string> paths, string manipulation, long diagnosticBytes,
        PairTarget? assignment = null)
    {
        return TryUpdate(expectedCollection,
            current => current with
            {
                Assignment = assignment ?? current.Assignment,
                ModPaths = paths,
                Manipulation = manipulation,
                DiagnosticBytes = diagnosticBytes,
                CleanupId = null
            });
    }

    public bool TryConfirmAssignment(PairPenumbraSessionSnapshot expectedCollection, PairTarget target)
    {
        return TryUpdate(expectedCollection, current => current with { Assignment = target, CleanupId = null });
    }

    public PairPenumbraSessionSnapshot? CommitQuiesced(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected))
            {
                return null;
            }

            return _current = expected with
            {
                ModPaths = EmptyPaths, Manipulation = string.Empty, DiagnosticBytes = -1, CleanupId = cleanupId
            };
        }
    }

    /// <summary> Claims detached state for collection deletion. </summary>
    public PairPenumbraSessionSnapshot? CommitDetachedForRelease(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected))
            {
                return null;
            }

            return _current = expected with { CleanupId = cleanupId };
        }
    }

    public Guid? CommitReleased(PairPenumbraSessionSnapshot expected, Guid cleanupId)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected) || expected.CleanupId != cleanupId)
            {
                return null;
            }

            _current = null;
            return expected.CollectionId;
        }
    }

    public Guid? InvalidateRuntimeSession(PenumbraRuntimeSession runtimeSession)
    {
        lock (_gate)
        {
            if (_current is not { } current || !current.Handle.BelongsTo(runtimeSession))
            {
                return null;
            }

            _current = null;
            return current.CollectionId;
        }
    }

    public Guid? InvalidateCollection(PenumbraTemporaryCollectionHandle handle)
    {
        lock (_gate)
        {
            if (_current is not { } current || !ReferenceEquals(current.Handle, handle))
            {
                return null;
            }

            _current = null;
            return current.CollectionId;
        }
    }

    /// <summary>
    /// Closes the session and returns the ID of any collection that still
    /// needs to be deleted. Later calls return null.
    /// </summary>
    public Guid? CloseAndTakeCollectionForCleanup()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            var collectionId = _current?.CollectionId;
            _current = null;
            return collectionId;
        }
    }

    public void Dispose()
    {
        _ = CloseAndTakeCollectionForCleanup();
    }

    private bool TryUpdate(PairPenumbraSessionSnapshot expected,
        Func<PairPenumbraSessionSnapshot, PairPenumbraSessionSnapshot> update)
    {
        lock (_gate)
        {
            if (_current is not { } current || !ReferenceEquals(current.Handle, expected.Handle))
            {
                return false;
            }

            _current = update(current);
            return true;
        }
    }
}
