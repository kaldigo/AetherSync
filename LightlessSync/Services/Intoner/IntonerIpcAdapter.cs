using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using Microsoft.Extensions.Logging;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed class IntonerIpcAdapter : IIntonerIpcAdapter, IIpcService
    {
        private static readonly IpcServiceDescriptor ServiceDescriptor = new("Intoner", "Intoner", new Version(1, 0));

        private readonly ILogger<IntonerIpcAdapter> _logger;
        private readonly IIntonerApiBackend _backend;
        private int _disposed;

        public IntonerIpcAdapter(ILogger<IntonerIpcAdapter> logger, IDalamudPluginInterface pluginInterface) : this(logger,
            new IntonerApiBackend(pluginInterface))
        {
        }

        internal IntonerIpcAdapter(ILogger<IntonerIpcAdapter> logger, IIntonerApiBackend backend)
        {
            _logger = logger;
            _backend = backend;
        }

        public IpcServiceDescriptor Descriptor => ServiceDescriptor;

        public IpcConnectionState State =>
            Availability.Status switch
            {
                IntonerApi.IntonerApiConnectionStatus.Ready => IpcConnectionState.Available,
                IntonerApi.IntonerApiConnectionStatus.Incompatible => IpcConnectionState.VersionMismatch,
                IntonerApi.IntonerApiConnectionStatus.Faulted => IpcConnectionState.Error,
                _ => IpcConnectionState.NotReady,
            };

        public bool APIAvailable => Availability.IsAvailable;
        public IntonerApi.IntonerApiAvailability Availability => _backend.Availability;

        public event Action<IntonerApi.IntonerApiAvailability> AvailabilityChanged
        {
            add => _backend.AvailabilityChanged += value;
            remove => _backend.AvailabilityChanged -= value;
        }

        public event Action<IntonerApi.SavedObjectLayoutsChanged> SavedLayoutsChanged
        {
            add => _backend.SavedLayoutsChanged += value;
            remove => _backend.SavedLayoutsChanged -= value;
        }

        public event Action<IntonerApi.ObjectSceneChanged> SceneChanged
        {
            add => _backend.SceneChanged += value;
            remove => _backend.SceneChanged -= value;
        }

        public IntonerApi.IntonerApiAvailability RefreshAvailability()
        {
            return _backend.RefreshAvailability();
        }

        public void CheckAPI()
        {
            RefreshAvailability();
        }

        public void CheckPluginState()
        {
            RefreshAvailability();
        }

        public IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot> GetSavedLayouts()
        {
            return Invoke(static backend => backend.GetSavedLayouts(), "query saved layouts");
        }

        public IntonerIpcCallResult<IntonerApi.SavedObjectLayout?> GetSavedLayout(Guid layoutId)
        {
            return Invoke(backend => backend.GetSavedLayout(layoutId), "query saved layout");
        }

        public Task<IntonerIpcCallResult<IntonerApi.TemporarySourceBuildResult>> BuildTemporarySourceAsync(
            IntonerApi.TemporarySourceBuildRequest request, CancellationToken cancellationToken = default)
        {
            return InvokeAsync((backend, token) => backend.BuildTemporarySourceAsync(request, token),
                "build temporary source", cancellationToken);
        }

        public IntonerIpcCallResult<IReadOnlyList<IntonerApi.TemporarySourceInfo>> GetOwnedTemporarySources()
        {
            return Invoke(static backend => backend.GetOwnedTemporarySources(), "query owned temporary sources");
        }

        public IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> ApplyTemporarySource(
            IntonerApi.TemporarySourceApplyRequest source)
        {
            return Invoke(backend => backend.ApplyTemporarySource(source), "apply temporary source");
        }

        public IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> RemoveTemporarySource(
            IntonerApi.TemporarySourceRemoveRequest request)
        {
            return Invoke(backend => backend.RemoveTemporarySource(request), "remove temporary source");
        }

        public IntonerIpcCallResult<IntonerApi.ObjectSceneSnapshot> GetSceneRuntime()
        {
            return Invoke(static backend => backend.GetSceneRuntime(), "query scene runtime");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _backend.Dispose();
        }

        private IntonerIpcCallResult<T> Invoke<T>(Func<IIntonerApiBackend, T> call, string operation)
        {
            var availability = _backend.Availability;
            if (!availability.IsAvailable)
            {
                return Unavailable<T>(availability);
            }

            try
            {
                return IntonerIpcCallResult<T>.Succeeded(call(_backend), availability);
            }
            catch (IntonerApi.IntonerApiCapabilityException ex)
            {
                return Unavailable<T>(_backend.Availability, ex.Message);
            }
            catch (ArgumentException ex)
            {
                return IntonerIpcCallResult<T>.Failed(IntonerIpcCallStatus.InvalidRequest, _backend.Availability,
                    ex.Message);
            }
            catch (Exception ex)
            {
                return HandleCallFailure<T>(operation, ex);
            }
        }

        private async Task<IntonerIpcCallResult<T>> InvokeAsync<T>(Func<IIntonerApiBackend, CancellationToken, Task<T>> call,
            string operation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = _backend.Availability;
            if (!before.IsAvailable)
            {
                return Unavailable<T>(before);
            }

            try
            {
                var value = await call(_backend, cancellationToken).ConfigureAwait(false);
                var after = _backend.Availability;
                if (!IsSameReadyHost(before, after))
                {
                    return Unavailable<T>(after, "Intoner restarted while the IPC call was in progress");
                }

                return IntonerIpcCallResult<T>.Succeeded(value, after);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (IntonerApi.IntonerApiCapabilityException ex)
            {
                return Unavailable<T>(_backend.Availability, ex.Message);
            }
            catch (ArgumentException ex)
            {
                return IntonerIpcCallResult<T>.Failed(IntonerIpcCallStatus.InvalidRequest, _backend.Availability,
                    ex.Message);
            }
            catch (Exception ex)
            {
                return HandleCallFailure<T>(operation, ex);
            }
        }

        private IntonerIpcCallResult<T> HandleCallFailure<T>(string operation, Exception exception)
        {
            var current = _backend.Availability;
            if (!current.IsAvailable)
            {
                return Unavailable<T>(current, exception.Message);
            }

            _logger.LogWarning(exception, "Intoner IPC failed to {Operation}", operation);
            return IntonerIpcCallResult<T>.Failed(IntonerIpcCallStatus.Faulted, current, exception.Message);
        }

        private static IntonerIpcCallResult<T> Unavailable<T>(IntonerApi.IntonerApiAvailability availability,
            string? message = null)
        {
            return IntonerIpcCallResult<T>.Failed(IntonerIpcCallStatus.Unavailable, availability,
                string.IsNullOrWhiteSpace(message) ? availability.Message : message);
        }

        private static bool IsSameReadyHost(IntonerApi.IntonerApiAvailability before,
            IntonerApi.IntonerApiAvailability after)
        {
            return before.IsAvailable && after.IsAvailable && before.Info!.InstanceId == after.Info!.InstanceId;
        }
    }

    internal interface IIntonerApiBackend : IDisposable
    {
        IntonerApi.IntonerApiAvailability Availability { get; }
        event Action<IntonerApi.IntonerApiAvailability> AvailabilityChanged;
        event Action<IntonerApi.SavedObjectLayoutsChanged> SavedLayoutsChanged;
        event Action<IntonerApi.ObjectSceneChanged> SceneChanged;
        IntonerApi.IntonerApiAvailability RefreshAvailability();
        IntonerApi.SavedObjectLayoutsSnapshot GetSavedLayouts();
        IntonerApi.SavedObjectLayout? GetSavedLayout(Guid layoutId);

        Task<IntonerApi.TemporarySourceBuildResult> BuildTemporarySourceAsync(IntonerApi.TemporarySourceBuildRequest request,
            CancellationToken cancellationToken);

        IReadOnlyList<IntonerApi.TemporarySourceInfo> GetOwnedTemporarySources();
        IntonerApi.TemporarySourceMutationResult ApplyTemporarySource(IntonerApi.TemporarySourceApplyRequest source);
        IntonerApi.TemporarySourceMutationResult RemoveTemporarySource(IntonerApi.TemporarySourceRemoveRequest request);
        IntonerApi.ObjectSceneSnapshot GetSceneRuntime();
    }
}
