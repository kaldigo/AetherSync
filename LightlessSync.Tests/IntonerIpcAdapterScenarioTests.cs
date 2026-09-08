using LightlessSync.Services.Intoner;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Immutable;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Tests;

public sealed class IntonerIpcAdapterScenarioTests
{
    [Theory]
    [InlineData(IntonerApi.TemporarySourceBuildStatus.Success, true)]
    [InlineData(IntonerApi.TemporarySourceBuildStatus.CompletedWithWarnings, true)]
    [InlineData(IntonerApi.TemporarySourceBuildStatus.InvalidRequest, false)]
    [InlineData(IntonerApi.TemporarySourceBuildStatus.ResolutionFailed, false)]
    public async Task Build_call_success_preserves_whether_a_complete_source_was_produced(
        IntonerApi.TemporarySourceBuildStatus status, bool isComplete)
    {
        var build = EmptyBuild() with
        {
            Status = status,
            Source = isComplete ? EmptySource() : null,
            Message = isComplete ? string.Empty : "Penumbra resolve failed",
        };
        var backend = new FakeBackend(Ready(Guid.NewGuid()))
        {
            BuildSource = (_, _) => Task.FromResult(build),
        };
        using var adapter = Create(backend);

        var result = await adapter.BuildTemporarySourceAsync(
            new IntonerApi.TemporarySourceBuildRequest("test", Guid.NewGuid(), "test", 1, []));

        Assert.True(result.IsSuccess); // IPC succeeded; the build itself may not have.
        Assert.NotNull(result.Value);
        Assert.Equal(status, result.Value.Status);
        Assert.Equal(isComplete, result.Value.IsSuccess);
        Assert.Equal(build.Source, result.Value.Source);
        Assert.Equal(build.Message, result.Value.Message);
    }

    [Fact]
    public void Unavailable_dependency_is_reported_by_the_call_result()
    {
        var hostInstance = Guid.NewGuid();
        var backend = new FakeBackend(Unavailable());
        using var adapter = Create(backend);

        var unavailable = adapter.GetSavedLayouts();

        Assert.Equal(IntonerIpcCallStatus.Unavailable, unavailable.Status);
        Assert.Null(unavailable.Value);
        Assert.Equal(0, backend.GetSavedLayoutsCalls);

        backend.Publish(Ready(hostInstance));
        var available = adapter.GetSavedLayouts();

        Assert.True(available.IsSuccess);
        Assert.Equal(hostInstance, available.Availability.Info?.InstanceId);
        Assert.Equal(1, backend.GetSavedLayoutsCalls);
    }

    [Fact]
    public void Provider_disappearance_during_call_updates_availability_without_throwing()
    {
        var backend = new FakeBackend(Ready(Guid.NewGuid()));
        backend.GetOwnedSources = () =>
        {
            backend.Publish(Unavailable());
            throw new IOException("provider disappeared");
        };
        using var adapter = Create(backend);

        var result = adapter.GetOwnedTemporarySources();

        Assert.Equal(IntonerIpcCallStatus.Unavailable, result.Status);
        Assert.Equal(IntonerApi.IntonerApiConnectionStatus.Unavailable, result.Availability.Status);
        Assert.Equal(IntonerApi.IntonerApiConnectionStatus.Unavailable, adapter.Availability.Status);
    }

    [Fact]
    public void Mutation_call_success_preserves_accepted_runtime_failure_receipt()
    {
        var receipt = new Intoner.Objects.Api.TemporarySourceMutationResult(
            Intoner.Objects.Api.TemporarySourceMutationStatus.RuntimeApplyFailed,
            SourceRevision: 7,
            IsAccepted: true,
            SceneRevision: 42,
            Message: "runtime degraded");
        var backend = new FakeBackend(Ready(Guid.NewGuid()))
        {
            ApplySource = _ => receipt,
        };
        using var adapter = Create(backend);

        var result = adapter.ApplyTemporarySource(EmptySource());

        Assert.Equal(IntonerIpcCallStatus.Success, result.Status);
        Assert.NotNull(result.Value);
        Assert.Equal(Intoner.Objects.Api.TemporarySourceMutationStatus.RuntimeApplyFailed, result.Value.Status);
        Assert.True(result.Value.IsAccepted);
        Assert.False(result.Value.IsSuccess);
        Assert.Equal(7, result.Value.SourceRevision);
        Assert.Equal(42, result.Value.SceneRevision);
    }

    [Fact]
    public void Incompatible_host_is_not_called()
    {
        var ready = Ready(Guid.NewGuid());
        var incompatible = new IntonerApi.IntonerApiAvailability(
            IntonerApi.IntonerApiConnectionStatus.Incompatible,
            ready.Info! with { Version = new IntonerApi.ObjectApiVersion(2, 0) });
        var backend = new FakeBackend(incompatible);
        using var adapter = Create(backend);

        var result = adapter.RemoveTemporarySource(new Intoner.Objects.Api.TemporarySourceRemoveRequest(
            "source",
            Guid.NewGuid(),
            1));

        Assert.Equal(IntonerIpcCallStatus.Unavailable, result.Status);
        Assert.Equal(0, backend.RemoveSourceCalls);
    }

    [Fact]
    public async Task Host_restart_during_async_build_discards_the_result()
    {
        var backend = new FakeBackend(Ready(Guid.NewGuid()));
        var buildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBuild = new TaskCompletionSource<IntonerApi.TemporarySourceBuildResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BuildSource = async (_, token) =>
        {
            buildStarted.SetResult();
            return await finishBuild.Task.WaitAsync(token);
        };
        using var adapter = Create(backend);

        var call = adapter.BuildTemporarySourceAsync(
            new IntonerApi.TemporarySourceBuildRequest(
                "test",
                Guid.NewGuid(),
                "test",
                1,
                ImmutableArray<IntonerApi.WorldObject>.Empty),
            CancellationToken.None);
        await buildStarted.Task;
        backend.Publish(Ready(Guid.NewGuid()));
        finishBuild.SetResult(EmptyBuild());

        var result = await call;

        Assert.Equal(IntonerIpcCallStatus.Unavailable, result.Status);
        Assert.Null(result.Value);
    }

    [Fact]
    public void Locally_invalid_apply_input_is_not_reported_as_dependency_failure()
    {
        var backend = new FakeBackend(Ready(Guid.NewGuid()))
        {
            ApplySource = static _ => throw new ArgumentException("invalid source"),
        };
        using var adapter = Create(backend);

        var result = adapter.ApplyTemporarySource(EmptySource());

        Assert.Equal(IntonerIpcCallStatus.InvalidRequest, result.Status);
        Assert.Equal(IntonerApi.IntonerApiConnectionStatus.Ready, result.Availability.Status);
        Assert.Equal("invalid source", result.Message);
    }

    [Fact]
    public void Revision_events_preserve_host_identity_and_revision()
    {
        var hostInstance = Guid.NewGuid();
        var backend = new FakeBackend(Ready(hostInstance));
        using var adapter = Create(backend);
        Intoner.Objects.Api.SavedObjectLayoutsChanged? savedLayouts = null;
        Intoner.Objects.Api.ObjectSceneChanged? scene = null;
        adapter.SavedLayoutsChanged += change => savedLayouts = change;
        adapter.SceneChanged += change => scene = change;

        backend.PublishSavedLayoutsChanged(new Intoner.Objects.Api.SavedObjectLayoutsChanged(hostInstance, 12));
        backend.PublishSceneChanged(new Intoner.Objects.Api.ObjectSceneChanged(hostInstance, 34));

        Assert.Equal(new Intoner.Objects.Api.SavedObjectLayoutsChanged(hostInstance, 12), savedLayouts);
        Assert.Equal(new Intoner.Objects.Api.ObjectSceneChanged(hostInstance, 34), scene);
    }

    private static IntonerIpcAdapter Create(FakeBackend backend)
        => new(NullLogger<IntonerIpcAdapter>.Instance, backend);

    private static IntonerApi.IntonerApiAvailability Unavailable()
        => new(IntonerApi.IntonerApiConnectionStatus.Unavailable);

    private static IntonerApi.IntonerApiAvailability Ready(Guid hostInstance)
        => new(
            IntonerApi.IntonerApiConnectionStatus.Ready,
            new IntonerApi.ObjectApiInfo(
                new IntonerApi.ObjectApiVersion(1, 0),
                "test",
                hostInstance,
                IntonerApi.ObjectApiHostState.Ready,
                IntonerApi.ObjectApiCapabilities.TemporarySources));

    private static Intoner.Objects.Api.SavedObjectLayoutsSnapshot EmptySavedLayouts(Guid hostInstance)
        => new(hostInstance, 1, ImmutableArray<Intoner.Objects.Api.SavedObjectLayoutInfo>.Empty);

    private static Intoner.Objects.Api.TemporarySourceApplyRequest EmptySource()
        => new(
            "source",
            Guid.NewGuid(),
            "Source",
            1,
            ImmutableArray<Intoner.Objects.Api.WorldObject>.Empty,
            ImmutableArray<Intoner.Objects.Api.TemporaryObjectCollection>.Empty);

    private sealed class FakeBackend : IIntonerApiBackend
    {
        private IntonerApi.IntonerApiAvailability _availability;

        internal FakeBackend(IntonerApi.IntonerApiAvailability availability)
        {
            _availability = availability;
            GetSavedLayouts = () => EmptySavedLayouts(
                _availability.Info?.InstanceId ?? Guid.Empty);
        }

        public IntonerApi.IntonerApiAvailability Availability => _availability;

        public event Action<IntonerApi.IntonerApiAvailability>? AvailabilityChanged;

        public event Action<Intoner.Objects.Api.SavedObjectLayoutsChanged>? SavedLayoutsChanged;

        public event Action<Intoner.Objects.Api.ObjectSceneChanged>? SceneChanged;

        internal Func<Intoner.Objects.Api.SavedObjectLayoutsSnapshot> GetSavedLayouts { get; set; }
        internal Func<IReadOnlyList<Intoner.Objects.Api.TemporarySourceInfo>> GetOwnedSources { get; set; }
            = static () => ImmutableArray<Intoner.Objects.Api.TemporarySourceInfo>.Empty;
        internal Func<Intoner.Objects.Api.TemporarySourceApplyRequest, Intoner.Objects.Api.TemporarySourceMutationResult> ApplySource { get; set; }
            = static _ => new(
                Intoner.Objects.Api.TemporarySourceMutationStatus.Success,
                1,
                true,
                1,
                string.Empty);
        internal Func<IntonerApi.TemporarySourceBuildRequest, CancellationToken, Task<IntonerApi.TemporarySourceBuildResult>> BuildSource { get; set; }
            = static (_, _) => Task.FromResult(EmptyBuild());

        internal int GetSavedLayoutsCalls { get; private set; }
        internal int RemoveSourceCalls { get; private set; }

        public IntonerApi.IntonerApiAvailability RefreshAvailability() => _availability;

        Intoner.Objects.Api.SavedObjectLayoutsSnapshot IIntonerApiBackend.GetSavedLayouts()
        {
            GetSavedLayoutsCalls++;
            return GetSavedLayouts();
        }

        public Intoner.Objects.Api.SavedObjectLayout? GetSavedLayout(Guid layoutId) => null;

        public Task<Intoner.Objects.Api.TemporarySourceBuildResult> BuildTemporarySourceAsync(
            Intoner.Objects.Api.TemporarySourceBuildRequest request,
            CancellationToken cancellationToken)
            => BuildSource(request, cancellationToken);

        public IReadOnlyList<Intoner.Objects.Api.TemporarySourceInfo> GetOwnedTemporarySources() => GetOwnedSources();

        public Intoner.Objects.Api.TemporarySourceMutationResult ApplyTemporarySource(Intoner.Objects.Api.TemporarySourceApplyRequest source)
            => ApplySource(source);

        public Intoner.Objects.Api.TemporarySourceMutationResult RemoveTemporarySource(Intoner.Objects.Api.TemporarySourceRemoveRequest request)
        {
            RemoveSourceCalls++;
            return new Intoner.Objects.Api.TemporarySourceMutationResult(
                Intoner.Objects.Api.TemporarySourceMutationStatus.Success,
                request.Revision,
                true,
                1,
                string.Empty);
        }

        public Intoner.Objects.Api.ObjectSceneSnapshot GetSceneRuntime()
            => new(
                1,
                1,
                null,
                [],
                [],
                [],
                new Intoner.Objects.Api.ObjectLocationData(0, string.Empty, 0, string.Empty, 0, 0, 0, 0)
                );

        public void Publish(IntonerApi.IntonerApiAvailability availability)
        {
            _availability = availability;
            AvailabilityChanged?.Invoke(availability);
        }

        public void PublishSavedLayoutsChanged(Intoner.Objects.Api.SavedObjectLayoutsChanged change)
            => SavedLayoutsChanged?.Invoke(change);

        public void PublishSceneChanged(Intoner.Objects.Api.ObjectSceneChanged change)
            => SceneChanged?.Invoke(change);

        public void Dispose()
        {
            AvailabilityChanged = null;
            SavedLayoutsChanged = null;
            SceneChanged = null;
        }
    }

    private static IntonerApi.TemporarySourceBuildResult EmptyBuild()
        => new(
            IntonerApi.TemporarySourceBuildStatus.Success,
            string.Empty,
            null,
            ImmutableArray<string>.Empty,
            ImmutableArray<IntonerApi.TemporarySourceBuildDiagnostic>.Empty);
}
