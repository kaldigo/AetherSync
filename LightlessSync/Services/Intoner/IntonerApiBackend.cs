using Dalamud.Plugin;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal sealed class IntonerApiBackend : IIntonerApiBackend
    {
        private readonly IntonerApi.IntonerApi _api;
        private bool _disposed;

        internal IntonerApiBackend(IDalamudPluginInterface pluginInterface)
        {
            _api = new IntonerApi.IntonerApi(pluginInterface);
        }

        public IntonerApi.IntonerApiAvailability Availability => _api.Availability;

        public event Action<IntonerApi.IntonerApiAvailability> AvailabilityChanged
        {
            add => _api.AvailabilityChanged += value;
            remove => _api.AvailabilityChanged -= value;
        }

        public event Action<IntonerApi.SavedObjectLayoutsChanged> SavedLayoutsChanged
        {
            add => _api.SavedLayoutsChanged += value;
            remove => _api.SavedLayoutsChanged -= value;
        }

        public event Action<IntonerApi.ObjectSceneChanged> SceneChanged
        {
            add => _api.SceneChanged += value;
            remove => _api.SceneChanged -= value;
        }

        public IntonerApi.IntonerApiAvailability RefreshAvailability()
        {
            return _api.RefreshAvailability();
        }

        public IntonerApi.SavedObjectLayoutsSnapshot GetSavedLayouts()
        {
            return _api.Layouts.GetAll();
        }

        public IntonerApi.SavedObjectLayout? GetSavedLayout(Guid layoutId)
        {
            return _api.Layouts.Get(layoutId);
        }

        public async Task<IntonerApi.TemporarySourceBuildResult> BuildTemporarySourceAsync(
            IntonerApi.TemporarySourceBuildRequest request, CancellationToken cancellationToken)
        {
            return await _api.Sharing.BuildTemporarySourceAsync(request, cancellationToken).ConfigureAwait(false);
        }

        public IReadOnlyList<IntonerApi.TemporarySourceInfo> GetOwnedTemporarySources()
        {
            return _api.TemporarySources.GetAll();
        }

        public IntonerApi.TemporarySourceMutationResult ApplyTemporarySource(IntonerApi.TemporarySourceApplyRequest source)
        {
            return _api.TemporarySources.Apply(source);
        }

        public IntonerApi.TemporarySourceMutationResult RemoveTemporarySource(
            IntonerApi.TemporarySourceRemoveRequest request)
        {
            return _api.TemporarySources.Remove(request);
        }

        public IntonerApi.ObjectSceneSnapshot GetSceneRuntime()
        {
            return _api.Scene.GetSnapshot();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _api.Dispose();
        }
    }
}