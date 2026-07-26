using LightlessSync.API.Data;
using System.Numerics;

namespace LightlessSync.Services.CharaData.Models;

/// <summary> owns membership, cancellation, and outbound state for one /gpose lobby </summary>
internal sealed class GposeLobbySession : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Lock _stateLock = new();
    private readonly CancellationToken _token;
    private readonly Dictionary<string, GposeLobbyUserData> _users = new(StringComparer.Ordinal);
    private IReadOnlyList<GposeLobbyUserData> _userSnapshot = [];
    private int _closed;

    internal GposeLobbySession(string lobbyId)
    {
        LobbyId = lobbyId;
        _token = _cancellation.Token;
    }

    internal string LobbyId { get; }
    internal CancellationToken Token => _token;
    internal bool IsActive => Volatile.Read(ref _closed) == 0;
    internal int UserCount
    {
        get
        {
            lock (_stateLock)
            {
                return _userSnapshot.Count;
            }
        }
    }
    internal GposeLobbyOutboundState Outbound { get; } = new();
    internal SemaphoreSlim CharacterDataPushSemaphore { get; } = new(1, 1);

    internal IReadOnlyList<GposeLobbyUserData> GetUsers()
    {
        lock (_stateLock)
        {
            return _userSnapshot;
        }
    }

    internal bool TryGetUser(string uid, out GposeLobbyUserData userData)
    {
        lock (_stateLock)
        {
            if (IsActive && _users.TryGetValue(uid, out userData!))
                return true;

            userData = null!;
            return false;
        }
    }

    internal bool TryAddOrReplaceUser(UserData userData, out GposeLobbyUserData? replaced)
    {
        lock (_stateLock)
        {
            if (!IsActive)
            {
                replaced = null;
                return false;
            }

            var added = new GposeLobbyUserData(userData);
            _users.TryGetValue(userData.UID, out replaced);
            _users[userData.UID] = added;
            RefreshUserSnapshot();
            return true;
        }
    }

    internal bool TryRemoveUser(string uid, out GposeLobbyUserData userData)
    {
        lock (_stateLock)
        {
            if (!_users.Remove(uid, out userData!))
                return false;

            RefreshUserSnapshot();
            return true;
        }
    }

    internal bool Owns(GposeLobbyUserData userData)
    {
        lock (_stateLock)
        {
            return OwnsUser(userData);
        }
    }

    internal bool TryGetApplyRequest(GposeLobbyUserData userData, out GposeApplyRequest request)
    {
        lock (_stateLock)
        {
            if (!OwnsUser(userData))
            {
                request = default;
                return false;
            }

            return userData.TryGetApplyRequest(out request);
        }
    }

    internal bool TryGetSpawnRequest(GposeLobbyUserData userData, out GposeSpawnRequest request)
    {
        lock (_stateLock)
        {
            if (!OwnsUser(userData))
            {
                request = default;
                return false;
            }

            return userData.TryGetSpawnRequest(out request);
        }
    }

    internal bool TryCommitAppliedAppearance(GposeLobbyUserData userData,
        GposeAppearanceLease appearance, in GposeApplyRequest request,
        out GposeAppearanceLease? replaced)
    {
        lock (_stateLock)
        {
            if (!OwnsUser(userData))
            {
                replaced = null;
                return false;
            }

            return userData.TryCommitAppliedAppearance(appearance, request, out replaced);
        }
    }

    internal bool TryCommitSpawnedAppearance(GposeLobbyUserData userData,
        GposeAppearanceLease appearance, in GposeSpawnRequest request,
        out GposeAppearanceLease? replaced)
    {
        lock (_stateLock)
        {
            if (!OwnsUser(userData))
            {
                replaced = null;
                return false;
            }

            return userData.TryCommitSpawnedAppearance(appearance, request, out replaced);
        }
    }

    internal bool TryAssignActor(GposeLobbyUserData userData, ActorIdentity? actor,
        out GposeAppearanceLease? released)
    {
        lock (_stateLock)
        {
            if (!OwnsUser(userData))
            {
                released = null;
                return false;
            }

            released = userData.AssignActor(actor);
            return true;
        }
    }

    internal bool TryCommitMarker(GposeLobbyUserData userData, Guid? markerId, Vector3 position,
        long expectedRevision)
    {
        lock (_stateLock)
        {
            return OwnsUser(userData)
                && userData.TryCommitMarker(markerId, position, expectedRevision);
        }
    }

    internal IReadOnlyList<GposeLobbyUserData> Close()
    {
        IReadOnlyList<GposeLobbyUserData> users;
        lock (_stateLock)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return [];

            users = _userSnapshot;
            _users.Clear();
            _userSnapshot = [];
        }

        _cancellation.Cancel();
        return users;
    }

    public void Dispose()
    {
        Close();
        _cancellation.Dispose();
    }

    private bool OwnsUser(GposeLobbyUserData userData)
        => IsActive
            && _users.TryGetValue(userData.UserData.UID, out var current)
            && ReferenceEquals(current, userData);

    private void RefreshUserSnapshot()
        => _userSnapshot = _users.Values.ToArray();
}
