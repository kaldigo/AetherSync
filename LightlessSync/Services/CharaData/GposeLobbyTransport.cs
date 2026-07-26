using LightlessSync.Services.CharaData.Models;
using LightlessSync.WebAPI;

namespace LightlessSync.Services.CharaData;

/// <summary> serializes /gpose lobby membership changes and data pushes </summary>
internal sealed class GposeLobbyTransport
{
    private readonly ApiController _api;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public GposeLobbyTransport(ApiController api)
    {
        _api = api;
    }

    internal string UID => _api.UID;

    internal async Task RunExclusiveAsync(Func<ApiController, Task> operation)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            await operation(_api).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    internal async Task<bool> SendAsync(GposeLobbySession session,
        Func<ApiController, Task<bool>> send)
    {
        try
        {
            await _semaphore.WaitAsync(session.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!session.IsActive)
        {
            return false;
        }

        try
        {
            return session.IsActive && await send(_api).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
