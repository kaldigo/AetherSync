using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    internal enum IntonerIpcCallStatus
    {
        Success,
        Unavailable,
        InvalidRequest,
        Faulted,
    }

    internal sealed record IntonerIpcCallResult<T>(
        IntonerIpcCallStatus Status,
        IntonerApi.IntonerApiAvailability Availability,
        T? Value,
        string Message = "")
    {
        internal bool IsSuccess => Status == IntonerIpcCallStatus.Success;

        internal static IntonerIpcCallResult<T> Succeeded(T value, IntonerApi.IntonerApiAvailability availability)
        {
            return new IntonerIpcCallResult<T>(IntonerIpcCallStatus.Success, availability, value);
        }

        internal static IntonerIpcCallResult<T> Failed(IntonerIpcCallStatus status,
            IntonerApi.IntonerApiAvailability availability, string message)
        {
            return new IntonerIpcCallResult<T>(status, availability, default, message);
        }
    }

    internal interface IIntonerIpcAdapter
    {
        IntonerApi.IntonerApiAvailability Availability { get; }

        event Action<IntonerApi.IntonerApiAvailability> AvailabilityChanged;

        event Action<IntonerApi.SavedObjectLayoutsChanged> SavedLayoutsChanged;

        event Action<IntonerApi.ObjectSceneChanged> SceneChanged;

        IntonerApi.IntonerApiAvailability RefreshAvailability();

        IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot> GetSavedLayouts();

        IntonerIpcCallResult<IntonerApi.SavedObjectLayout?> GetSavedLayout(Guid layoutId);

        Task<IntonerIpcCallResult<IntonerApi.TemporarySourceBuildResult>> BuildTemporarySourceAsync(
            IntonerApi.TemporarySourceBuildRequest request, CancellationToken cancellationToken = default);

        IntonerIpcCallResult<IReadOnlyList<IntonerApi.TemporarySourceInfo>> GetOwnedTemporarySources();

        IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> ApplyTemporarySource(
            IntonerApi.TemporarySourceApplyRequest source);

        IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> RemoveTemporarySource(
            IntonerApi.TemporarySourceRemoveRequest request);

        IntonerIpcCallResult<IntonerApi.ObjectSceneSnapshot> GetSceneRuntime();
    }
}