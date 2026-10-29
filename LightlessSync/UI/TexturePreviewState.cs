using Dalamud.Interface.Textures.TextureWraps;
using LightlessSync.Utils;

namespace LightlessSync.UI
{
    internal sealed class TexturePreviewState : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task<(IDalamudTextureWrap? Texture, string? Error)> _loadTask;
        private bool _disposed;

        public Task Disposal { get; private set; } = Task.CompletedTask;

        public TexturePreviewState(RuntimeScopeWorkTracker tracker,
            Func<CancellationToken, Task<IDalamudTextureWrap?>> load, Action<Exception> onError)
        {
            if (!tracker.TryRun(async token =>
                {
                    try
                    {
                        IDalamudTextureWrap? texture = await load(token).ConfigureAwait(false);
                        if (token.IsCancellationRequested)
                        {
                            texture?.Dispose();
                            token.ThrowIfCancellationRequested();
                        }

                        return (texture, texture == null ? "Preview unavailable." : (string?)null);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return ((IDalamudTextureWrap?)null, "Preview canceled.");
                    }
                    catch (Exception ex)
                    {
                        onError(ex);
                        return ((IDalamudTextureWrap?)null, "Failed to load preview.");
                    }
                }, _cancellation.Token, out _loadTask))
            {
                _loadTask = Task.FromResult<(IDalamudTextureWrap?, string?)>((null, "Preview unavailable during shutdown."));
            }
        }

        public (IDalamudTextureWrap? Texture, bool IsLoading, string? Error) GetPreview()
        {
            if (_disposed)
            {
                return (null, false, "Preview canceled.");
            }

            if (!_loadTask.IsCompleted)
            {
                return (null, true, null);
            }

            var result = _loadTask.GetAwaiter().GetResult();
            return (result.Texture, false, result.Error);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancellation.Cancel();
            Disposal = DisposeResultAsync();
        }

        private async Task DisposeResultAsync()
        {
            try
            {
                var result = await _loadTask.ConfigureAwait(false);
                result.Texture?.Dispose();
            }
            finally
            {
                _cancellation.Dispose();
            }
        }
    }
}
