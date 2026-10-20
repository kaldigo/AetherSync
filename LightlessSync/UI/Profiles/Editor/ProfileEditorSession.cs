using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;

namespace LightlessSync.UI;

internal sealed class ProfileEditorSession : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private bool _disposed;

    public ProfileEditorSession(UserData user, CancellationToken connectionLifetime = default)
        : this(user, null, user.UID, connectionLifetime)
    {
    }

    public ProfileEditorSession(GroupFullInfoDto group, CancellationToken connectionLifetime = default)
        : this(null, group, group.Group.GID, connectionLifetime)
    {
    }

    private ProfileEditorSession(UserData? user, GroupFullInfoDto? group, string key, CancellationToken connectionLifetime)
    {
        User = user;
        GroupInfo = group;
        Key = key;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(connectionLifetime);
        Token = _lifetime.Token;
        ProfileEditorPreviewStore.Enable(key);
    }

    public UserData? User { get; }
    public GroupFullInfoDto? GroupInfo { get; }
    public GroupData? Group => GroupInfo?.Group;
    public string Key { get; }
    public CancellationToken Token { get; }
    public ProfileSettingsDraft Settings { get; } = new();
    public bool IsSaving { get; set; }

    public async Task SubmitAsync(SemaphoreSlim updateLock, Func<CancellationToken, Task> submit)
    {
        await updateLock.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            Token.ThrowIfCancellationRequested();
            await submit(Token).ConfigureAwait(false);
        }
        finally
        {
            updateLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        ProfileEditorPreviewStore.Disable(Key);
        _lifetime.Dispose();
    }
}
