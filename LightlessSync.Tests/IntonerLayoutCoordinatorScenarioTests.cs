using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.Intoner.Snapshot;
using LightlessSync.FileCache;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using IntonerApi = Intoner.Objects.Api;
using System.Threading.Channels;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutCoordinatorScenarioTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private static readonly string SourceNamespace = new('1', 64);
    private static readonly IntonerLayoutActivationKeyDto ActivationKey = new(
        IntonerLayoutActivationKind.Pair,
        "pair-uid");
    private static readonly IntonerLayoutRefDto LayoutA = LayoutRef('a', 1);
    private static readonly IntonerLayoutRefDto LayoutB = LayoutRef('b', 2);

    [Fact]
    public async Task Barrier_waits_for_the_policy_pass_but_not_background_preparation()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));

        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);

        var request = await harness.Preparer.NextAsync();
        Assert.False(request.Completion.Task.IsCompleted);
        Assert.Equal(IntonerLayoutActivationPhase.Staging, harness.GetActivation(ActivationKey).Phase);

        await harness.StopAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => harness.Coordinator.DrainForTestsAsync());
    }

    [Fact]
    public async Task Apply_exception_keeps_prepared_files_for_retry_and_other_installations_can_progress()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: TimeSpan.FromSeconds(2));
        var attempts = 0;
        harness.Intoner.BeforeApply = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("Apply failed for test");
        };
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var firstRequest = await harness.Preparer.NextAsync();
        var first = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        firstRequest.Succeed(first.Prepared);

        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);
        Assert.True(first.IsLeased);
        Assert.Contains("Apply failed for test", harness.GetActivation(ActivationKey).Message, StringComparison.Ordinal);

        var otherKey = ActivationKey with { Id = "other-pair" };
        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(SourceNamespace,
        [
            new(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"), true),
            new(otherKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"), true),
        ]));
        var otherRequest = await harness.Preparer.NextAsync();
        Assert.Equal(otherKey, otherRequest.ActivationKey);
        var other = await PreparedFixture.CreateAsync(LayoutB, "Layout B");
        otherRequest.Succeed(other.Prepared);

        await EventuallyAsync(() => harness.TryGetActivation(otherKey)?.Phase == IntonerLayoutActivationPhase.Applied);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Applied);
        Assert.Equal(2, harness.Preparer.RequestCount);
        Assert.Equal(3, Volatile.Read(ref attempts));
        Assert.True(first.IsLeased);
        Assert.True(other.IsLeased);
    }

    [Fact]
    public async Task Preparation_completed_after_shutdown_releases_its_files_without_applying()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(ignorePreparationCancellation: true);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var request = await harness.Preparer.NextAsync();

        await harness.StopAsync();
        Assert.True(request.CancellationToken.IsCancellationRequested);
        var late = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        request.Succeed(late.Prepared);

        await EventuallyAsync(() => !late.IsLeased);
        Assert.Empty(harness.Intoner.AppliedSources);
    }

    [Fact]
    public async Task New_publication_with_unchanged_content_does_not_clear_a_final_failure()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var request = await harness.Preparer.NextAsync();
        request.Fail(new IntonerLayoutPreparationResult.Failure("Invalid content", Retryable: false));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);

        var updated = LayoutB with { SnapshotSha256 = LayoutA.SnapshotSha256 };
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(updated), Summary(updated, "Updated publication"));

        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Summary?.LayoutRef == updated);
        Assert.Equal(IntonerLayoutActivationPhase.Error, harness.GetActivation(ActivationKey).Phase);
        Assert.Equal("Invalid content", harness.GetActivation(ActivationKey).Message);
        Assert.Equal(1, harness.Preparer.RequestCount);
    }

    [Fact]
    public async Task Removal_failure_remains_visible_without_a_catalog_summary_or_retained_layout_key()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        harness.Intoner.RejectNextRemove();

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.WantNone, null, receiveIntent: false);

        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);
        Assert.Equal("Removal rejected for test", harness.GetActivation(ActivationKey).Message);
        Assert.Null(harness.GetActivation(ActivationKey).Summary);
        Assert.True(applied.IsLeased);
    }

    [Fact]
    public async Task Large_pair_snapshot_preserves_independent_staging_and_unsubscribed_entries()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var entries = Enumerable.Range(0, 10_000).Select(index =>
        {
            var key = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, $"pair-{index}");
            var layout = LayoutA with { SnapshotSha256 = index.ToString("x64") };
            return index < 100
                ? new IntonerLayoutPolicyEntry(key, IntonerLayoutDesiredState.Want(layout), Summary(layout, $"Layout {index}"), true)
                : new IntonerLayoutPolicyEntry(key, IntonerLayoutDesiredState.WantNone, null, false);
        }).ToImmutableArray();

        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(SourceNamespace, entries));
        await EventuallyAsync(() => harness.Coordinator.Current.Activations.Count == entries.Length);

        var activations = harness.Coordinator.Current.Activations;
        Assert.Equal(100, harness.Preparer.RequestCount);
        foreach (var entry in entries)
        {
            var activation = activations[entry.ActivationKey];
            Assert.Equal(entry.ReceiveIntent ? IntonerLayoutActivationPhase.Staging : IntonerLayoutActivationPhase.Absent,
                activation.Phase);
            Assert.Null(activation.AppliedLayout);
        }
    }

    [Fact]
    public async Task Retired_installations_retry_cannot_clear_a_new_final_failure_with_the_same_message()
    {
        var time = new FakeTimeProvider();
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: TimeSpan.FromSeconds(2), timeProvider: time);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var first = await harness.Preparer.NextAsync();
        first.Fail(new IntonerLayoutPreparationResult.Failure("same failure", Retryable: true));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.WantNone, null);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Absent);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var second = await harness.Preparer.NextAsync();
        second.Fail(new IntonerLayoutPreparationResult.Failure("same failure", Retryable: false));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);

        time.Advance(TimeSpan.FromSeconds(3));
        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);
        Assert.Equal(2, harness.Preparer.RequestCount);
        Assert.Equal("same failure", harness.GetActivation(ActivationKey).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Object could not be loaded.")]
    public async Task Accepted_runtime_failure_is_degraded_not_a_retryable_installation_failure(string message)
    {
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: TimeSpan.FromMilliseconds(25));
        harness.Intoner.AcceptNextApplyWithRuntimeFailure(message);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var request = await harness.Preparer.NextAsync();
        var prepared = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        request.Succeed(prepared.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Degraded);

        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.Equal(message, harness.GetActivation(ActivationKey).Message);
        Assert.True(prepared.IsLeased);
        harness.Coordinator.QueueRefresh();
        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);
        Assert.Single(harness.Intoner.AppliedSources);
        Assert.Equal(1, harness.Preparer.RequestCount);
        Assert.Equal(string.IsNullOrEmpty(message) ? IntonerLayoutActivationPhase.Applied : IntonerLayoutActivationPhase.Degraded,
            harness.GetActivation(ActivationKey).Phase);

        harness.Intoner.ReplaceHost(Guid.NewGuid(), clearOwnedSources: true);
        var replacementRequest = await harness.Preparer.NextAsync();
        var replacement = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        replacementRequest.Succeed(replacement.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Applied);
        Assert.Empty(harness.GetActivation(ActivationKey).Message);
        Assert.False(prepared.IsLeased);
        Assert.True(replacement.IsLeased);
    }

    [Fact]
    public async Task Known_want_none_removes_a_source_first_observed_after_policy()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        harness.Intoner.PublishAvailability(new(IntonerApi.IntonerApiConnectionStatus.Unavailable));
        await EventuallyAsync(() => !harness.Coordinator.Current.Availability.IsAvailable);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.WantNone, null, receiveIntent: false);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Desired == IntonerLayoutDesiredKind.WantNone);

        var source = OwnedSourceWithLocalFile(@"C:\LightlessCache\late-source.tex");
        harness.Intoner.AddOwnedSource(source);
        harness.Intoner.PublishAvailability(Ready(Guid.NewGuid()));

        await EventuallyAsync(() => harness.Intoner.RemovedSources.Count == 1);
        Assert.Empty(harness.Intoner.OwnedSources);
    }

    [Theory]
    [InlineData(IntonerApi.TemporarySourceMutationStatus.StaleRevision)]
    [InlineData(IntonerApi.TemporarySourceMutationStatus.SourceMismatch)]
    [InlineData(IntonerApi.TemporarySourceMutationStatus.ObjectNotFound)]
    public async Task Stale_mutation_observation_recovers_without_an_external_event(
        IntonerApi.TemporarySourceMutationStatus rejection)
    {
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: TimeSpan.FromMilliseconds(25));
        var observations = harness.Intoner.OwnedSourceObservationCount;
        harness.Intoner.RejectNextApply(rejection);

        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");

        Assert.True(harness.Intoner.OwnedSourceObservationCount > observations);
        Assert.Single(harness.Intoner.AppliedSources);
        Assert.True(applied.IsLeased);
    }

    [Fact]
    public async Task Successful_replacement_retires_its_predecessor_without_an_external_event()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var previous = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        var current = await harness.ApplyAsync(ActivationKey, LayoutB, "Layout B");

        await EventuallyAsync(() => harness.Intoner.RemovedSources.Count == 1);
        Assert.Equal("Layout B", Assert.Single(harness.Intoner.OwnedSources).Name);
        Assert.False(previous.IsLeased);
        Assert.True(current.IsLeased);
    }

    [Fact]
    public async Task Unknown_during_replacement_preserves_the_accepted_predecessor()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(ignorePreparationCancellation: true);
        var previous = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"));
        var request = await harness.Preparer.NextAsync();
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Unknown, Summary(LayoutB, "Layout B"));
        await EventuallyAsync(() => request.CancellationToken.IsCancellationRequested);
        var stale = await PreparedFixture.CreateAsync(LayoutB, "Layout B");
        request.Succeed(stale.Prepared);

        await EventuallyAsync(() => !stale.IsLeased);
        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.True(previous.IsLeased);
    }

    [Fact]
    public async Task Retired_and_recreated_installation_rejects_its_old_preparation()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(ignorePreparationCancellation: true);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Old"));
        var oldRequest = await harness.Preparer.NextAsync();
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.WantNone, null);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Absent);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "New"));
        var newRequest = await harness.Preparer.NextAsync();
        var stale = await PreparedFixture.CreateAsync(LayoutA, "Old");
        oldRequest.Succeed(stale.Prepared);
        await EventuallyAsync(() => !stale.IsLeased);
        Assert.Empty(harness.Intoner.AppliedSources);

        var current = await PreparedFixture.CreateAsync(LayoutA, "New");
        newRequest.Succeed(current.Prepared);
        await EventuallyAsync(() => harness.Intoner.AppliedSources.Count == 1);
        Assert.Equal("New", Assert.Single(harness.Intoner.OwnedSources).Name);
    }

    [Fact]
    public async Task Recovered_predecessor_survives_a_replacement_before_revalidation_finishes()
    {
        var source = OwnedSourceWithLocalFile(@"C:\LightlessCache\recovered.tex");
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [source]);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Recovered A"));
        var revalidation = await harness.Preparer.NextAsync();
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"));
        var successor = await harness.Preparer.NextAsync();
        successor.Fail(new IntonerLayoutPreparationResult.Failure("invalid successor", Retryable: false));

        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);
        Assert.True(revalidation.CancellationToken.IsCancellationRequested);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.Equal(source.SourceId, Assert.Single(harness.Intoner.OwnedSources).SourceId);
    }

    [Fact]
    public async Task Cancelled_preparation_cannot_interfere_with_a_restarted_attempt_after_reconnect()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(ignorePreparationCancellation: true);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var oldRequest = await harness.Preparer.NextAsync();
        harness.Intoner.PublishAvailability(new(IntonerApi.IntonerApiConnectionStatus.Unavailable));
        await EventuallyAsync(() => oldRequest.CancellationToken.IsCancellationRequested);
        harness.Intoner.PublishAvailability(Ready(Guid.NewGuid()));
        var newRequest = await harness.Preparer.NextAsync();

        var stale = await PreparedFixture.CreateAsync(LayoutA, "Stale attempt");
        oldRequest.Succeed(stale.Prepared);
        await EventuallyAsync(() => !stale.IsLeased);
        Assert.Empty(harness.Intoner.AppliedSources);
        var current = await PreparedFixture.CreateAsync(LayoutA, "Current attempt");
        newRequest.Succeed(current.Prepared);
        await EventuallyAsync(() => harness.Intoner.AppliedSources.Count == 1);
        Assert.Equal("Current attempt", Assert.Single(harness.Intoner.AppliedSources).Name);
    }

    [Fact]
    public async Task Unexpected_preparation_failure_is_retryable()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: TimeSpan.FromMilliseconds(25));
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var failed = await harness.Preparer.NextAsync();
        failed.Fail(new IOException("temporary cache failure"));

        var retry = await harness.Preparer.NextAsync();
        Assert.Equal(LayoutA, retry.Summary.LayoutRef);
    }

    [Fact]
    public async Task Unknown_preserves_the_last_accepted_source_and_its_resources()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Unknown, Summary(LayoutA, "Layout A"));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Desired: IntonerLayoutDesiredKind.Unknown,
            Phase: IntonerLayoutActivationPhase.Unknown,
        });

        var snapshot = harness.GetActivation(ActivationKey);
        Assert.Equal(LayoutA, snapshot.AppliedLayout);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.True(applied.IsLeased);
    }

    [Fact]
    public async Task Want_none_removes_the_accepted_source_and_releases_its_resources()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.WantNone, summary: null, receiveIntent: false);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Desired: IntonerLayoutDesiredKind.WantNone,
            Phase: IntonerLayoutActivationPhase.Absent,
            AppliedLayout: null,
        });

        Assert.Single(harness.Intoner.RemovedSources);
        Assert.Empty(harness.Intoner.OwnedSources);
        Assert.False(applied.IsLeased);
    }

    [Fact]
    public async Task Superseded_async_preparation_cannot_replace_the_newer_desired_layout()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(ignorePreparationCancellation: true);

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var staleRequest = await harness.Preparer.NextAsync();
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"));
        var currentRequest = await harness.Preparer.NextAsync();
        await EventuallyAsync(() => staleRequest.CancellationToken.IsCancellationRequested);

        var current = await PreparedFixture.CreateAsync(LayoutB, "Layout B");
        currentRequest.Succeed(current.Prepared);
        await EventuallyAsync(() => harness.Intoner.AppliedSources.Count == 1);

        var stale = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        staleRequest.Succeed(stale.Prepared);
        await EventuallyAsync(() => !stale.IsLeased);

        Assert.Equal("Layout B", Assert.Single(harness.Intoner.AppliedSources).Name);
        Assert.Equal(LayoutB, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.True(current.IsLeased);
    }

    [Fact]
    public async Task Failed_successor_preparation_keeps_the_current_layout_and_resources_applied()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var current = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"));
        var successor = await harness.Preparer.NextAsync();
        successor.Fail(new IntonerLayoutPreparationResult.Failure("successor is malformed", Retryable: false));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Desired: IntonerLayoutDesiredKind.Want,
            Phase: IntonerLayoutActivationPhase.Error,
            Message: "successor is malformed",
        });

        var snapshot = harness.GetActivation(ActivationKey);
        Assert.Equal(LayoutA, snapshot.AppliedLayout);
        Assert.Equal("Layout A", Assert.Single(harness.Intoner.OwnedSources).Name);
        Assert.Single(harness.Intoner.AppliedSources);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.True(current.IsLeased);
    }

    [Fact]
    public async Task Final_preparation_failure_waits_for_a_different_desired_revision()
    {
        var retryDelay = TimeSpan.FromMilliseconds(25);
        var time = new FakeTimeProvider();
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: retryDelay, timeProvider: time);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var failed = await harness.Preparer.NextAsync();

        failed.Fail(new IntonerLayoutPreparationResult.Failure("snapshot is invalid", Retryable: false));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Error,
            Message: "snapshot is invalid",
        });
        time.Advance(retryDelay * 4);
        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);
        Assert.Equal(1, harness.Preparer.RequestCount);

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"));
        var replacement = await harness.Preparer.NextAsync();
        Assert.Equal(LayoutB, replacement.Summary.LayoutRef);
    }

    [Fact]
    public async Task Retryable_preparation_failure_retries_the_same_desired_revision()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(
            retryDelay: TimeSpan.FromMilliseconds(25));
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var failed = await harness.Preparer.NextAsync();

        failed.Fail(new IntonerLayoutPreparationResult.Failure("download interrupted", Retryable: true));

        var retry = await harness.Preparer.NextAsync();
        Assert.Equal(LayoutA, retry.Summary.LayoutRef);
        Assert.Equal(2, harness.Preparer.RequestCount);
    }

    [Fact]
    public async Task Retry_deadlines_are_independent_and_do_not_retry_a_final_failure()
    {
        var time = new FakeTimeProvider();
        var retryDelay = TimeSpan.FromSeconds(5);
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: retryDelay, timeProvider: time);
        var otherKey = ActivationKey with { Id = "other-pair" };
        var finalKey = ActivationKey with { Id = "final-pair" };
        var finalLayout = LayoutRef('c', 3);
        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(SourceNamespace,
        [
            new(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"), true),
            new(otherKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"), true),
            new(finalKey, IntonerLayoutDesiredState.Want(finalLayout), Summary(finalLayout, "Invalid layout"), true),
        ]));
        var requests = new[]
        {
            await harness.Preparer.NextAsync(),
            await harness.Preparer.NextAsync(),
            await harness.Preparer.NextAsync(),
        }.ToDictionary(request => request.ActivationKey);

        requests[finalKey].Fail(new IntonerLayoutPreparationResult.Failure("Invalid content", Retryable: false));
        requests[ActivationKey].Fail(new IntonerLayoutPreparationResult.Failure("Download A failed", Retryable: true));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Error);
        time.Advance(retryDelay - TimeSpan.FromMilliseconds(1));
        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);
        Assert.Equal(3, harness.Preparer.RequestCount);
        time.Advance(TimeSpan.FromMilliseconds(1));
        var firstRetry = await harness.Preparer.NextAsync();
        Assert.Equal(ActivationKey, firstRetry.ActivationKey);

        requests[otherKey].Fail(new IntonerLayoutPreparationResult.Failure("Download B failed", Retryable: true));
        await EventuallyAsync(() => harness.TryGetActivation(otherKey)?.Phase == IntonerLayoutActivationPhase.Error);
        time.Advance(retryDelay);
        var secondRetry = await harness.Preparer.NextAsync();
        Assert.Equal(otherKey, secondRetry.ActivationKey);
        Assert.False(firstRetry.CancellationToken.IsCancellationRequested);
        Assert.Equal(5, harness.Preparer.RequestCount);
        Assert.Equal("Invalid content", harness.GetActivation(finalKey).Message);
    }

    [Fact]
    public async Task Final_mutation_rejection_releases_the_staged_candidate()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        harness.Intoner.RejectNextApply(Intoner.Objects.Api.TemporarySourceMutationStatus.InvalidCollection);
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var request = await harness.Preparer.NextAsync();
        var candidate = await PreparedFixture.CreateAsync(LayoutA, "Layout A");

        request.Succeed(candidate.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Error,
        });

        Assert.False(candidate.IsLeased);
        Assert.Empty(harness.Intoner.AppliedSources);
    }

    [Fact]
    public async Task Reobserving_accepted_content_preserves_its_pin_and_publication_without_preparing_again()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        var observations = harness.Intoner.OwnedSourceObservationCount;
        harness.Coordinator.QueueRefresh();
        await EventuallyAsync(() => harness.Intoner.OwnedSourceObservationCount > observations);

        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.True(applied.IsLeased);
        Assert.Equal(1, harness.Preparer.RequestCount);
        Assert.Equal(0, harness.RecoveryLeases.AttemptCount);
    }

    [Fact]
    public async Task Reobserving_changed_content_replaces_the_accepted_pin_with_a_recovered_pin()
    {
        const string changedPath = @"C:\LightlessCache\changed-source.tex";
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        var oldPinHeldDuringAcquisition = false;
        harness.RecoveryLeases.BeforeAcquire = () => oldPinHeldDuringAcquisition = applied.IsLeased;
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Unknown, Summary(LayoutA, "Layout A"));
        await EventuallyAsync(() => harness.GetActivation(ActivationKey).Desired == IntonerLayoutDesiredKind.Unknown);
        harness.Intoner.SetOwnedSources([OwnedSourceWithLocalFile(changedPath)]);
        harness.Coordinator.QueueRefresh();

        await EventuallyAsync(() => !applied.IsLeased && harness.RecoveryLeases.IsPathLeased(changedPath));
        Assert.True(oldPinHeldDuringAcquisition);
        Assert.Null(harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.Equal(1, harness.Preparer.RequestCount);
    }

    [Fact]
    public async Task A_changed_resource_free_source_releases_old_resources_without_inventing_an_applied_publication()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Unknown, Summary(LayoutA, "Layout A"));
        await EventuallyAsync(() => harness.GetActivation(ActivationKey).Desired == IntonerLayoutDesiredKind.Unknown);
        harness.Intoner.SetOwnedSources([harness.Intoner.OwnedSources.Single() with { Name = "Changed" }]);
        harness.Coordinator.QueueRefresh();

        await EventuallyAsync(() => harness.GetActivation(ActivationKey).AppliedLayout is null);
        Assert.False(applied.IsLeased);
        Assert.Equal(0, harness.RecoveryLeases.AttemptCount);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.Single(harness.Intoner.OwnedSources);
    }

    [Fact]
    public async Task A_new_host_with_identical_content_keeps_the_pin_until_revalidated_adoption()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var previous = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        harness.Intoner.ReplaceHost(Guid.NewGuid(), clearOwnedSources: false);
        var revalidation = await harness.Preparer.NextAsync();
        Assert.True(previous.IsLeased);

        var current = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        revalidation.Succeed(current.Prepared);
        await EventuallyAsync(() => !previous.IsLeased);

        Assert.True(current.IsLeased);
        Assert.Single(harness.Intoner.AppliedSources); // Adopted; no second mutation.
        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
    }

    [Fact]
    public async Task Reloaded_local_files_remain_pinned_while_desired_state_is_unknown_then_release_after_removal()
    {
        const string localPath = @"C:\LightlessCache\surviving-resource.tex";
        var source = OwnedSourceWithLocalFile(localPath);
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [source]);
        await EventuallyAsync(() => harness.RecoveryLeases.IsPathLeased(localPath));

        harness.Submit(
            ActivationKey,
            IntonerLayoutDesiredState.Unknown,
            Summary(LayoutA, "Layout A"));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Desired: IntonerLayoutDesiredKind.Unknown,
            Phase: IntonerLayoutActivationPhase.Unknown,
        });

        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.Empty(harness.Intoner.AppliedSources);
        Assert.Equal(source.SourceId, Assert.Single(harness.Intoner.OwnedSources).SourceId);
        Assert.True(harness.RecoveryLeases.IsPathLeased(localPath));

        var recoveryAttempts = harness.RecoveryLeases.AttemptCount;
        var observations = harness.Intoner.OwnedSourceObservationCount;
        harness.Coordinator.QueueRefresh();
        await EventuallyAsync(() => harness.Intoner.OwnedSourceObservationCount > observations);
        Assert.Equal(recoveryAttempts, harness.RecoveryLeases.AttemptCount);
        Assert.True(harness.RecoveryLeases.IsPathLeased(localPath));

        harness.Submit(
            ActivationKey,
            IntonerLayoutDesiredState.WantNone,
            summary: null,
            receiveIntent: false);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Absent,
        });

        Assert.False(harness.RecoveryLeases.IsPathLeased(localPath));
    }

    [Fact]
    public async Task Failed_reload_releases_stale_pin_and_retries_the_changed_source()
    {
        const string localPath = @"C:\LightlessCache\resource.avfx";
        const string changedPath = @"C:\LightlessCache\changed-resource.avfx";
        var source = OwnedSourceWithLocalFile(localPath);
        var retryDelay = TimeSpan.FromMilliseconds(50);
        var time = new FakeTimeProvider();
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [source],
            retryDelay: retryDelay, timeProvider: time);
        await EventuallyAsync(() => harness.RecoveryLeases.IsPathLeased(localPath));
        harness.Submit(
            ActivationKey,
            IntonerLayoutDesiredState.Unknown,
            Summary(LayoutA, "Layout A"));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Unknown,
        });

        harness.RecoveryLeases.FailAcquisition = true;
        var host = harness.Intoner.Availability.Info?.InstanceId
            ?? throw new InvalidOperationException("The test Intoner host has no identity.");
        harness.Intoner.PublishAvailability(Unavailable());
        await EventuallyAsync(() =>
            harness.Coordinator.Current.Availability.Status
            == Intoner.Objects.Api.IntonerApiConnectionStatus.Unavailable);
        harness.Intoner.SetOwnedSources(
            [OwnedSourceWithLocalFile(changedPath) with { Revision = source.Revision + 1 }]);
        var attemptsBeforeFailedReload = harness.RecoveryLeases.AttemptCount;
        harness.Intoner.PublishAvailability(Ready(host));
        // Lease acquisition starts before the coordinator publishes the reload result.
        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);
        Assert.Equal(attemptsBeforeFailedReload + 1, harness.RecoveryLeases.AttemptCount);
        var failedReload = harness.GetActivation(ActivationKey);
        Assert.Equal(IntonerLayoutActivationPhase.Unknown, failedReload.Phase);
        Assert.Contains("could not be pinned", failedReload.Message, StringComparison.Ordinal);

        Assert.False(harness.RecoveryLeases.IsPathLeased(localPath));
        Assert.False(harness.RecoveryLeases.IsPathLeased(changedPath));
        Assert.Equal(source.SourceId, Assert.Single(harness.Intoner.OwnedSources).SourceId);
        Assert.Empty(harness.Intoner.RemovedSources);

        harness.RecoveryLeases.FailAcquisition = false;
        time.Advance(retryDelay);
        await harness.Coordinator.DrainForTestsAsync().WaitAsync(TestTimeout);
        Assert.False(harness.RecoveryLeases.IsPathLeased(localPath));
        Assert.True(harness.RecoveryLeases.IsPathLeased(changedPath));
        Assert.Equal(attemptsBeforeFailedReload + 2, harness.RecoveryLeases.AttemptCount);
        Assert.Empty(harness.GetActivation(ActivationKey).Message);
    }

    [Fact]
    public async Task Accepted_prepared_replacement_supersedes_the_recovered_reload_pin()
    {
        const string localPath = @"C:\LightlessCache\replaced-resource.tex";
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [OwnedSourceWithLocalFile(localPath)]);
        await EventuallyAsync(() => harness.RecoveryLeases.IsPathLeased(localPath));

        harness.Submit(
            ActivationKey,
            IntonerLayoutDesiredState.Want(LayoutA),
            Summary(LayoutA, "Layout A"));
        var request = await harness.Preparer.NextAsync();
        var prepared = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        request.Succeed(prepared.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Applied,
            AppliedLayout: not null,
        });

        Assert.False(harness.RecoveryLeases.IsPathLeased(localPath));
        Assert.True(prepared.IsLeased);
    }

    [Fact]
    public async Task Unpinnable_reloaded_source_still_uses_its_observed_session_for_removal()
    {
        const string corruptPath = @"C:\LightlessCache\corrupt-resource.tex";
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [OwnedSourceWithLocalFile(corruptPath)],
            failedRecoveryPaths: [corruptPath]);
        await EventuallyAsync(() => harness.RecoveryLeases.AttemptCount > 0);

        harness.Submit(
            ActivationKey,
            IntonerLayoutDesiredState.WantNone,
            summary: null,
            receiveIntent: false);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Absent,
        });

        var removal = Assert.Single(harness.Intoner.RemovedSources);
        Assert.Equal(OwnedSourceWithLocalFile(corruptPath).SourceId, removal.SourceId);
        Assert.Empty(harness.Intoner.OwnedSources);
    }

    [Fact]
    public async Task One_unpinnable_source_does_not_block_removal_of_another_source()
    {
        const string corruptPath = @"C:\LightlessCache\corrupt-one.tex";
        const string healthyPath = @"C:\LightlessCache\healthy-two.tex";
        var secondKey = new IntonerLayoutActivationKeyDto(
            IntonerLayoutActivationKind.Pair,
            "second-pair-uid");
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources:
            [
                OwnedSourceWithLocalFile(corruptPath),
                OwnedSourceWithLocalFile(healthyPath, LayoutB),
            ],
            failedRecoveryPaths: [corruptPath]);
        await EventuallyAsync(() => harness.RecoveryLeases.IsPathLeased(healthyPath));

        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(
            SourceNamespace,
            [
                new IntonerLayoutPolicyEntry(
                    ActivationKey,
                    IntonerLayoutDesiredState.WantNone,
                    Summary: null,
                    ReceiveIntent: false),
                new IntonerLayoutPolicyEntry(
                    secondKey,
                    IntonerLayoutDesiredState.WantNone,
                    Summary: null,
                    ReceiveIntent: false),
            ]));
        await EventuallyAsync(() => harness.Intoner.RemovedSources.Count == 2);

        Assert.Empty(harness.Intoner.OwnedSources);
        Assert.False(harness.RecoveryLeases.IsPathLeased(healthyPath));
    }

    [Fact]
    public async Task Equal_wanted_layouts_install_once()
    {
        var shellKey = new IntonerLayoutActivationKeyDto(
            IntonerLayoutActivationKind.Syncshell,
            "shell-gid");
        var shellLayout = LayoutRef('a', 9);
        await using var harness = await CoordinatorHarness.CreateAsync();
        var policy = new IntonerLayoutPolicySnapshot(
            SourceNamespace,
            [
                new IntonerLayoutPolicyEntry(
                    ActivationKey,
                    IntonerLayoutDesiredState.Want(LayoutA),
                    Summary(LayoutA, "Pair layout"),
                    ReceiveIntent: true),
                new IntonerLayoutPolicyEntry(
                    shellKey,
                    IntonerLayoutDesiredState.Want(shellLayout),
                    Summary(shellLayout, "Shell layout"),
                    ReceiveIntent: true),
            ]);

        harness.Coordinator.SubmitPolicy(policy);
        var request = await harness.Preparer.NextAsync();
        var prepared = await PreparedFixture.CreateAsync(request.Summary.LayoutRef, request.Summary.Name);
        request.Succeed(prepared.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(shellKey) is
        {
            Phase: IntonerLayoutActivationPhase.Applied,
            AppliedLayout: not null,
        });

        Assert.Equal(1, harness.Preparer.RequestCount);
        Assert.Single(harness.Intoner.OwnedSources);
        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.Equal(shellLayout, harness.GetActivation(shellKey).AppliedLayout);

        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(
            SourceNamespace,
            [
                new IntonerLayoutPolicyEntry(
                    ActivationKey,
                    IntonerLayoutDesiredState.WantNone,
                    Summary(LayoutA, "Pair layout"),
                    ReceiveIntent: false),
                new IntonerLayoutPolicyEntry(
                    shellKey,
                    IntonerLayoutDesiredState.Want(shellLayout),
                    Summary(shellLayout, "Shell layout"),
                    ReceiveIntent: true),
            ]));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Desired: IntonerLayoutDesiredKind.WantNone,
            AppliedLayout: null,
        });

        Assert.Equal(IntonerLayoutActivationPhase.Applied, harness.GetActivation(shellKey).Phase);
        Assert.Equal(1, harness.Preparer.RequestCount);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.True(prepared.IsLeased);
    }

    [Fact]
    public async Task Wanted_untrusted_equal_content_is_reapplied_instead_of_falsely_adopted()
    {
        const string corruptPath = @"C:\LightlessCache\equal-looking-corrupt.tex";
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [OwnedSourceWithLocalFile(corruptPath)],
            failedRecoveryPaths: [corruptPath]);
        await EventuallyAsync(() => harness.RecoveryLeases.AttemptCount > 0);

        harness.Submit(
            ActivationKey,
            IntonerLayoutDesiredState.Want(LayoutA),
            Summary(LayoutA, "Reloaded layout"));
        var request = await harness.Preparer.NextAsync();
        var prepared = await PreparedFixture.CreateAsync(
            LayoutA,
            "Reloaded layout",
            collections: CollectionsWithLocalFile(corruptPath));
        request.Succeed(prepared.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Applied,
        });

        Assert.Single(harness.Intoner.AppliedSources);
        Assert.True(prepared.IsLeased);
    }

    [Fact]
    public async Task Disconnect_preserves_last_known_current_and_new_host_reobserves_then_reapplies()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var firstProjection = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        var firstSession = Assert.Single(harness.Intoner.AppliedSources).SessionId;

        harness.Intoner.PublishAvailability(Unavailable());
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.MissingDependency,
            AppliedLayout: not null,
        });

        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.Empty(harness.Intoner.RemovedSources);
        Assert.True(firstProjection.IsLeased);

        harness.Intoner.ReplaceHost(Guid.NewGuid(), clearOwnedSources: true);
        var replay = await harness.Preparer.NextAsync();
        await EventuallyAsync(() => !firstProjection.IsLeased);
        var secondProjection = await PreparedFixture.CreateAsync(LayoutA, "Layout A");
        replay.Succeed(secondProjection.Prepared);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            Phase: IntonerLayoutActivationPhase.Applied,
            AppliedLayout: not null,
        });

        Assert.Equal(2, harness.Intoner.AppliedSources.Count);
        var secondSession = harness.Intoner.AppliedSources[1].SessionId;
        Assert.NotEqual(firstSession, secondSession);
        Assert.Equal(LayoutA, harness.GetActivation(ActivationKey).AppliedLayout);
        Assert.True(secondProjection.IsLeased);
    }

    [Fact]
    public async Task Omitted_activation_is_retired_without_replaying_a_want_none_tombstone()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(SourceNamespace, []));

        await EventuallyAsync(() => harness.Coordinator.Current.Activations.IsEmpty && !applied.IsLeased);
        Assert.Empty(harness.Intoner.OwnedSources);
        Assert.Single(harness.Intoner.RemovedSources);
    }

    [Fact]
    public async Task Forced_shutdown_releases_a_prepared_result_queued_behind_an_inflight_mutation()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        using var resumeApply = new ManualResetEventSlim();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Intoner.BeforeApply = () =>
        {
            applyStarted.TrySetResult();
            Assert.True(resumeApply.Wait(TestTimeout));
        };
        var secondKey = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "second-pair");
        harness.Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(SourceNamespace,
        [
            new(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"), true),
            new(secondKey, IntonerLayoutDesiredState.Want(LayoutB), Summary(LayoutB, "Layout B"), true),
        ]));
        var firstRequest = await harness.Preparer.NextAsync();
        var secondRequest = await harness.Preparer.NextAsync();
        var first = await PreparedFixture.CreateAsync(firstRequest.Summary.LayoutRef, firstRequest.Summary.Name);
        var queued = await PreparedFixture.CreateAsync(secondRequest.Summary.LayoutRef, secondRequest.Summary.Name);
        try
        {
            firstRequest.Succeed(first.Prepared);
            await applyStarted.Task.WaitAsync(TestTimeout);
            secondRequest.Succeed(queued.Prepared);
            // Wait until the result is queued so shutdown races the same way each time.
            // This doesn't need a test hook in the production code.
            await EventuallyAsync(() => harness.HasQueuedCommands);
            await harness.Coordinator.StopAsync(new CancellationToken(canceled: true));
        }
        finally
        {
            resumeApply.Set();
        }

        await EventuallyAsync(() => !first.IsLeased && !queued.IsLeased);
        Assert.Single(harness.Intoner.AppliedSources);
        Assert.Empty(harness.Intoner.OwnedSources);
    }

    [Fact]
    public async Task Orderly_shutdown_removes_only_the_owned_source_then_releases_its_resources()
    {
        var unrelatedSource = new Intoner.Objects.Api.TemporarySourceInfo(
            "another-plugin/source",
            Guid.NewGuid(),
            "Unrelated",
            Revision: 1,
            DateTime.UtcNow,
            ImmutableArray<Intoner.Objects.Api.WorldObject>.Empty,
            ImmutableArray<Intoner.Objects.Api.TemporaryObjectCollection>.Empty);
        await using var harness = await CoordinatorHarness.CreateAsync(
            initialOwnedSources: [unrelatedSource]);
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        var lightlessSource = Assert.Single(
            harness.Intoner.OwnedSources,
            source => source.SourceId.StartsWith("Lightless.Intoner/", StringComparison.Ordinal));
        var leaseHeldDuringRemoval = false;
        harness.Intoner.BeforeRemove = () => leaseHeldDuringRemoval = applied.IsLeased;

        await harness.StopAsync();

        var removal = Assert.Single(harness.Intoner.RemovedSources);
        Assert.Equal(lightlessSource.SourceId, removal.SourceId);
        Assert.Collection(
            harness.Intoner.OwnedSources,
            source => Assert.Equal(unrelatedSource.SourceId, source.SourceId));
        Assert.False(applied.IsLeased);
        Assert.True(leaseHeldDuringRemoval);
    }

    [Fact]
    public async Task Shutdown_does_not_retry_a_rejected_removal()
    {
        await using var harness = await CoordinatorHarness.CreateAsync(retryDelay: TimeSpan.FromMilliseconds(25));
        var applied = await harness.ApplyAsync(ActivationKey, LayoutA, "Layout A");
        harness.Intoner.RejectNextRemove();

        await harness.StopAsync();

        Assert.True(harness.Coordinator.ExecuteTask!.IsCompleted);
        Assert.Single(harness.Intoner.RemovedSources);
        Assert.Single(harness.Intoner.OwnedSources);
        Assert.False(applied.IsLeased);
    }

    [Fact]
    public async Task Shutdown_removes_newly_observed_sources_without_recovering_their_files()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        harness.Intoner.AddOwnedSource(OwnedSourceWithLocalFile(@"C:\LightlessCache\late-source.tex"));
        var recoveryAttempts = harness.RecoveryLeases.AttemptCount;

        await harness.StopAsync();

        Assert.Single(harness.Intoner.RemovedSources);
        Assert.Empty(harness.Intoner.OwnedSources);
        Assert.Equal(recoveryAttempts, harness.RecoveryLeases.AttemptCount);
    }

    [Fact]
    public async Task Object_locations_report_catalog_match_separately_from_intoner_runtime()
    {
        await using var harness = await CoordinatorHarness.CreateAsync();
        var objectId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var coveredLocation = Location(worldId: 74, territoryId: 282, divisionId: 2, wardId: 5, houseId: 30, roomId: 7);
        var worldObject = WorldObject(objectId, coveredLocation);

        harness.Submit(ActivationKey, IntonerLayoutDesiredState.Want(LayoutA), Summary(LayoutA, "Layout A"));
        var request = await harness.Preparer.NextAsync();
        var projection = await PreparedFixture.CreateAsync(
            LayoutA,
            "Layout A",
            [worldObject]);
        request.Succeed(projection.Prepared);
        await EventuallyAsync(() => harness.Intoner.AppliedSources.Count == 1);

        var applied = Assert.Single(harness.Intoner.AppliedSources);
        Assert.Collection(applied.Objects, item => Assert.Equal(worldObject, item));
        var sceneObjectId = Guid.Parse("44444444-4444-4444-4444-444444444444");

        var activeScene = new Intoner.Objects.Api.ObjectSceneSnapshot(
            Revision: 1,
            PersistentRevision: 1,
            DefaultLayoutId: null,
            StandaloneObjects: [],
            LoadedLayouts: [new Intoner.Objects.Api.LoadedObjectLayout(
                Intoner.Objects.Api.LoadedObjectLayoutType.Temporary,
                null,
                $"ipc:13:LightlessSync:{applied.SourceId}",
                applied.SessionId,
                applied.Name,
                applied.Revision,
                DateTime.UtcNow,
                [worldObject with { Id = sceneObjectId }])],
            RuntimeStates: [new Intoner.Objects.Api.RuntimeObjectState(sceneObjectId, Intoner.Objects.Api.RuntimeObjectStateKind.Active, null)],
            CurrentLocation: coveredLocation);
        harness.Intoner.PublishScene(activeScene with
        {
            RuntimeStates = [new Intoner.Objects.Api.RuntimeObjectState(sceneObjectId,
                Intoner.Objects.Api.RuntimeObjectStateKind.LoadFailed, "Could not load")],
        });
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey)?.Phase == IntonerLayoutActivationPhase.Degraded);
        harness.Intoner.PublishScene(activeScene);
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            AffectsCurrentLocation: true,
            Runtime: IntonerLayoutRuntimeState.ActiveHere,
            Phase: IntonerLayoutActivationPhase.Applied,
        });

        var otherRoom = coveredLocation with { RoomId = coveredLocation.RoomId + 1 };
        harness.Intoner.PublishScene(new Intoner.Objects.Api.ObjectSceneSnapshot(
            Revision: 2,
            PersistentRevision: 1,
            DefaultLayoutId: null,
            StandaloneObjects: [],
            LoadedLayouts: [new Intoner.Objects.Api.LoadedObjectLayout(
                Intoner.Objects.Api.LoadedObjectLayoutType.Temporary,
                null,
                $"ipc:13:LightlessSync:{applied.SourceId}",
                applied.SessionId,
                applied.Name,
                applied.Revision,
                DateTime.UtcNow,
                [worldObject with { Id = sceneObjectId }])],
            RuntimeStates: [new Intoner.Objects.Api.RuntimeObjectState(sceneObjectId, Intoner.Objects.Api.RuntimeObjectStateKind.LocationMismatch, null)],
            CurrentLocation: otherRoom));
        await EventuallyAsync(() => harness.TryGetActivation(ActivationKey) is
        {
            AffectsCurrentLocation: false,
            Runtime: IntonerLayoutRuntimeState.NotForCurrentLocation,
        });
    }

    private static void AssertWant(IntonerLayoutDesiredState desired, IntonerLayoutRefDto expected)
    {
        Assert.Equal(IntonerLayoutDesiredKind.Want, desired.Kind);
        Assert.Equal(expected, desired.LayoutRef);
    }

    private static IntonerLayoutRefDto LayoutRef(char digestCharacter, long publicationRevision)
        => new(
            Guid.Parse($"{publicationRevision:D8}-2222-2222-2222-222222222222"),
            publicationRevision,
            SnapshotFormatVersion: 1,
            new string(digestCharacter, IntonerLayoutRefDto.Sha256HexLength));

    private static IntonerLayoutSummaryDto Summary(IntonerLayoutRefDto layoutRef, string name)
        => new(
            layoutRef,
            name,
            Description: null,
            ObjectCount: 1,
            ResourceCount: 1,
            TotalResourceBytes: 1,
            LocationCount: 1,
            DateTimeOffset.UnixEpoch,
            IntonerLayoutPublicationAvailability.Available);

    private static Intoner.Objects.Api.TemporarySourceInfo OwnedSourceWithLocalFile(
        string path,
        IntonerLayoutRefDto? layout = null)
    {
        layout ??= LayoutA;
        return new Intoner.Objects.Api.TemporarySourceInfo(
            $"Lightless.Intoner/v1/{SourceNamespace}/l/{layout.SnapshotSha256}",
            Guid.NewGuid(),
            "Reloaded layout",
            Revision: 7,
            DateTime.UtcNow,
            ImmutableArray<Intoner.Objects.Api.WorldObject>.Empty,
            CollectionsWithLocalFile(path));
    }

    private static ImmutableArray<Intoner.Objects.Api.TemporaryObjectCollection> CollectionsWithLocalFile(string path)
        =>
        [
            new Intoner.Objects.Api.TemporaryObjectCollection(
                "collection",
                "Collection",
                [
                    new Intoner.Objects.Api.TemporaryObjectCollectionRedirect(
                        "chara/common/texture/test.tex",
                        new Intoner.Objects.Api.TemporaryCollectionReplacement
                        {
                            Kind = Intoner.Objects.Api.TemporaryCollectionReplacementKind.LocalFile,
                            Path = path,
                        }),
                ]),
        ];

    private static Intoner.Objects.Api.ObjectLocationData Location(
        ushort worldId,
        uint territoryId,
        uint divisionId,
        uint wardId,
        uint houseId,
        uint roomId)
        => new(
            worldId,
            $"World {worldId}",
            territoryId,
            $"Territory {territoryId}",
            divisionId,
            wardId,
            houseId,
            roomId);

    private static Intoner.Objects.Api.WorldObject WorldObject(Guid id, Intoner.Objects.Api.ObjectLocationData location)
        => new(
            id,
            "Object",
            Intoner.Objects.Api.WorldObjectKind.BgObject,
            Visible: true,
            new Intoner.Objects.Api.WorldObjectTransform(
                new Intoner.Objects.Api.ObjectVector3(1, 2, 3),
                new Intoner.Objects.Api.ObjectVector3(4, 5, 6),
                new Intoner.Objects.Api.ObjectVector3(1, 1, 1)),
            DateTime.UnixEpoch,
            location,
            CollectionId: string.Empty,
            new Intoner.Objects.Api.WorldObjectModelData(
                BgObject: new Intoner.Objects.Api.BgObjectModelData(
                    "bg/test.mdl",
                    1,
                    new Intoner.Objects.Api.ObjectVector4(1, 1, 1, 1),
                    false)));

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TestTimeout)
        {
            if (condition())
                return;
            await Task.Delay(10);
        }

        Assert.True(condition(), "The expected asynchronous Intoner state transition did not occur.");
    }

    private sealed class CoordinatorHarness : IAsyncDisposable
    {
        private bool _stopped;

        private CoordinatorHarness(bool ignorePreparationCancellation, TimeSpan? retryDelay, TimeProvider? timeProvider)
        {
            var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, null!);
            Intoner = new FakeIntonerAdapter(Ready(Guid.NewGuid()));
            Preparer = new ControlledPreparer(ignorePreparationCancellation);
            RecoveryLeases = new FakeManagedCachePathLeaseProvider();
            Coordinator = new IntonerLayoutCoordinator(
                NullLogger<IntonerLayoutCoordinator>.Instance,
                mediator,
                Intoner,
                Preparer,
                RecoveryLeases,
                retryDelay ?? TimeSpan.FromSeconds(5), timeProvider);
        }

        internal IntonerLayoutCoordinator Coordinator { get; }
        internal FakeIntonerAdapter Intoner { get; }
        internal ControlledPreparer Preparer { get; }
        internal FakeManagedCachePathLeaseProvider RecoveryLeases { get; }

        internal bool HasQueuedCommands
        {
            get
            {
                var commands = typeof(IntonerLayoutCoordinator)
                    .GetField("_commands", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(Coordinator)!;
                var reader = commands.GetType().GetProperty("Reader")!.GetValue(commands)!;
                return (bool)reader.GetType().GetMethod("TryPeek")!.Invoke(reader, [null])!;
            }
        }

        internal static async Task<CoordinatorHarness> CreateAsync(
            bool ignorePreparationCancellation = false,
            IReadOnlyCollection<Intoner.Objects.Api.TemporarySourceInfo>? initialOwnedSources = null,
            TimeSpan? retryDelay = null,
            IReadOnlyCollection<string>? failedRecoveryPaths = null, TimeProvider? timeProvider = null)
        {
            var harness = new CoordinatorHarness(ignorePreparationCancellation, retryDelay, timeProvider);
            foreach (var path in failedRecoveryPaths ?? [])
                harness.RecoveryLeases.SetPathFailure(path, failed: true);
            foreach (var source in initialOwnedSources ?? [])
                harness.Intoner.AddOwnedSource(source);
            await harness.Coordinator.StartAsync(CancellationToken.None);
            await EventuallyAsync(() => harness.Coordinator.Current.Availability.IsAvailable);
            return harness;
        }

        internal void Submit(
            IntonerLayoutActivationKeyDto key,
            IntonerLayoutDesiredState desired,
            IntonerLayoutSummaryDto? summary,
            bool receiveIntent = true)
            => Coordinator.SubmitPolicy(new IntonerLayoutPolicySnapshot(
                SourceNamespace,
                [new IntonerLayoutPolicyEntry(key, desired, summary, receiveIntent)]));

        internal async Task<PreparedFixture> ApplyAsync(
            IntonerLayoutActivationKeyDto key,
            IntonerLayoutRefDto layoutRef,
            string name)
        {
            Submit(key, IntonerLayoutDesiredState.Want(layoutRef), Summary(layoutRef, name));
            var request = await Preparer.NextAsync();
            Assert.Equal(layoutRef, request.Summary.LayoutRef);
            var projection = await PreparedFixture.CreateAsync(layoutRef, name);
            Assert.True(projection.IsLeased);
            request.Succeed(projection.Prepared);
            await EventuallyAsync(() => TryGetActivation(key) is
            {
                Phase: IntonerLayoutActivationPhase.Applied,
                AppliedLayout: not null,
            });
            return projection;
        }

        internal IntonerLayoutActivationSnapshot? TryGetActivation(IntonerLayoutActivationKeyDto key)
            => Coordinator.Current.Activations.GetValueOrDefault(key);

        internal IntonerLayoutActivationSnapshot GetActivation(IntonerLayoutActivationKeyDto key)
            => Coordinator.Current.Activations[key];

        internal async Task StopAsync()
        {
            if (_stopped)
                return;
            _stopped = true;
            using var timeout = new CancellationTokenSource(TestTimeout);
            await Coordinator.StopAsync(timeout.Token);
        }

        public ValueTask DisposeAsync()
            => new(StopAsync());
    }

    private sealed class ControlledPreparer(bool ignoreCancellation) : IIntonerLayoutPreparer
    {
        private readonly Channel<PreparationRequest> _requests = Channel.CreateUnbounded<PreparationRequest>();
        private int _requestCount;

        internal int RequestCount => Volatile.Read(ref _requestCount);

        public Task<IntonerLayoutPreparationResult> PrepareAsync(
            IntonerLayoutActivationKeyDto activationKey,
            IntonerLayoutSummaryDto summary,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var request = new PreparationRequest(
                activationKey,
                summary,
                cancellationToken);
            Assert.True(_requests.Writer.TryWrite(request));
            return ignoreCancellation
                ? request.Completion.Task
                : request.Completion.Task.WaitAsync(cancellationToken);
        }

        internal Task<PreparationRequest> NextAsync()
            => _requests.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
    }

    private sealed record PreparationRequest(
        IntonerLayoutActivationKeyDto ActivationKey,
        IntonerLayoutSummaryDto Summary,
        CancellationToken CancellationToken)
    {
        internal TaskCompletionSource<IntonerLayoutPreparationResult> Completion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Succeed(PreparedIntonerLayout prepared)
            => Assert.True(Completion.TrySetResult(new IntonerLayoutPreparationResult.Success(prepared)));

        internal void Fail(IntonerLayoutPreparationResult.Failure failure)
            => Assert.True(Completion.TrySetResult(failure));

        internal void Fail(Exception exception)
            => Assert.True(Completion.TrySetException(exception));
    }

    private sealed class PreparedFixture
    {
        private readonly CacheLeaseRegistry _leases;
        private readonly string _leasedHash;

        private PreparedFixture(
            PreparedIntonerLayout prepared,
            CacheLeaseRegistry leases,
            string leasedHash)
        {
            Prepared = prepared;
            _leases = leases;
            _leasedHash = leasedHash;
        }

        internal PreparedIntonerLayout Prepared { get; }
        internal bool IsLeased => _leases.GetLeasedHashesSnapshot().Contains(_leasedHash);

        internal static async Task<PreparedFixture> CreateAsync(
            IntonerLayoutRefDto layoutRef,
            string name,
            ImmutableArray<Intoner.Objects.Api.WorldObject> objects = default,
            ImmutableArray<Intoner.Objects.Api.TemporaryObjectCollection> collections = default)
        {
            var leasedHash = FileCacheKey.NormalizeHash(Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{layoutRef.LayoutId:N}:{layoutRef.PublicationRevision}:{name}"))));
            var leases = new CacheLeaseRegistry();
            var lease = await leases.AcquireAsync([leasedHash]);
            var resources = new FileResourceMaterialization(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [leasedHash] = Path.Combine("managed-cache", leasedHash),
                },
                new Dictionary<string, FileResourceMaterializationStatus>(StringComparer.Ordinal)
                {
                    [leasedHash] = FileResourceMaterializationStatus.Ready,
                },
                lease);
            var prepared = new PreparedIntonerLayout(
                layoutRef,
                name,
                objects.IsDefault ? ImmutableArray<Intoner.Objects.Api.WorldObject>.Empty : objects,
                collections.IsDefault ? ImmutableArray<Intoner.Objects.Api.TemporaryObjectCollection>.Empty : collections,
                resources);
            var fixture = new PreparedFixture(prepared, leases, leasedHash);
            Assert.True(fixture.IsLeased);
            return fixture;
        }
    }

    private sealed class FakeManagedCachePathLeaseProvider : IManagedCachePathLeaseProvider
    {
        private readonly CacheLeaseRegistry _leases = new();
        private readonly ConcurrentDictionary<string, byte> _failedPaths = new(
            StringComparer.OrdinalIgnoreCase);
        private int _attemptCount;
        private int _failAcquisition;

        internal int AttemptCount => Volatile.Read(ref _attemptCount);
        internal Action? BeforeAcquire { get; set; }
        internal bool FailAcquisition
        {
            get => Volatile.Read(ref _failAcquisition) != 0;
            set => Volatile.Write(ref _failAcquisition, value ? 1 : 0);
        }

        public bool TryAcquireVerified(
            IReadOnlyCollection<string> paths,
            out ManagedCachePathLease? lease)
        {
            BeforeAcquire?.Invoke();
            Interlocked.Increment(ref _attemptCount);
            lease = null;
            if (FailAcquisition || paths.Any(_failedPaths.ContainsKey))
            {
                return false;
            }

            if (paths.Count == 0)
            {
                return true;
            }

            var cacheLease = _leases.TryAcquire(paths.Select(PathHash));
            if (cacheLease is null)
            {
                return false;
            }

            lease = new ManagedCachePathLease(cacheLease);
            return true;
        }

        internal bool IsPathLeased(string path)
            => _leases.GetLeasedHashesSnapshot().Contains(PathHash(path));

        internal void SetPathFailure(string path, bool failed)
        {
            if (failed)
                _failedPaths[path] = 0;
            else
                _failedPaths.TryRemove(path, out _);
        }

        private static string PathHash(string path)
            => FileCacheKey.NormalizeHash(Crypto.ComputeHash(
                Encoding.UTF8.GetBytes(path),
                Crypto.HashAlgo.Blake3));
    }

    private sealed class FakeIntonerAdapter : IIntonerIpcAdapter
    {
        internal Action? BeforeApply { get; set; }
        internal Action? BeforeRemove { get; set; }
        private readonly Lock _gate = new();
        private readonly List<Intoner.Objects.Api.TemporarySourceApplyRequest> _appliedSources = [];
        private readonly List<Intoner.Objects.Api.TemporarySourceRemoveRequest> _removedSources = [];
        private int _ownedSourceObservationCount;
        private ImmutableArray<Intoner.Objects.Api.TemporarySourceInfo> _ownedSources = [];
        private Intoner.Objects.Api.ObjectSceneSnapshot _scene = new(
            0,
            0,
            null,
            [],
            [],
            [],
            Location(0, 0, 0, 0, 0, 0));
        private Intoner.Objects.Api.IntonerApiAvailability _availability;
        private Intoner.Objects.Api.TemporarySourceMutationResult? _nextApplyReceipt;
        private bool _rejectNextRemove;
        private Action<Intoner.Objects.Api.IntonerApiAvailability>? _availabilityChanged;
        private Action<Intoner.Objects.Api.ObjectSceneChanged>? _sceneChanged;

        internal FakeIntonerAdapter(Intoner.Objects.Api.IntonerApiAvailability availability)
        {
            _availability = availability;
        }

        public Intoner.Objects.Api.IntonerApiAvailability Availability => Volatile.Read(ref _availability);

        public event Action<Intoner.Objects.Api.IntonerApiAvailability> AvailabilityChanged
        {
            add => _availabilityChanged += value;
            remove => _availabilityChanged -= value;
        }

        public event Action<Intoner.Objects.Api.SavedObjectLayoutsChanged> SavedLayoutsChanged
        {
            add { }
            remove { }
        }

        public event Action<Intoner.Objects.Api.ObjectSceneChanged> SceneChanged
        {
            add => _sceneChanged += value;
            remove => _sceneChanged -= value;
        }

        internal IReadOnlyList<Intoner.Objects.Api.TemporarySourceApplyRequest> AppliedSources
        {
            get
            {
                lock (_gate)
                    return _appliedSources.ToArray();
            }
        }

        internal IReadOnlyList<Intoner.Objects.Api.TemporarySourceRemoveRequest> RemovedSources
        {
            get
            {
                lock (_gate)
                    return _removedSources.ToArray();
            }
        }

        internal IReadOnlyList<Intoner.Objects.Api.TemporarySourceInfo> OwnedSources
        {
            get
            {
                lock (_gate)
                    return _ownedSources;
            }
        }

        internal int OwnedSourceObservationCount
            => Volatile.Read(ref _ownedSourceObservationCount);

        public Intoner.Objects.Api.IntonerApiAvailability RefreshAvailability() => Availability;

        public IntonerIpcCallResult<Intoner.Objects.Api.SavedObjectLayoutsSnapshot> GetSavedLayouts()
            => IntonerIpcCallResult<Intoner.Objects.Api.SavedObjectLayoutsSnapshot>.Succeeded(
                new Intoner.Objects.Api.SavedObjectLayoutsSnapshot(
                    Availability.Info?.InstanceId ?? Guid.Empty,
                    0,
                    ImmutableArray<Intoner.Objects.Api.SavedObjectLayoutInfo>.Empty),
                Availability);

        public IntonerIpcCallResult<Intoner.Objects.Api.SavedObjectLayout?> GetSavedLayout(Guid layoutId)
            => IntonerIpcCallResult<Intoner.Objects.Api.SavedObjectLayout?>.Succeeded(
                null,
                Availability);

        public Task<IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceBuildResult>> BuildTemporarySourceAsync(
            Intoner.Objects.Api.TemporarySourceBuildRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceBuildResult>.Failed(
                IntonerIpcCallStatus.Unavailable,
                Availability,
                "Not used by coordinator tests."));

        public IntonerIpcCallResult<IReadOnlyList<Intoner.Objects.Api.TemporarySourceInfo>> GetOwnedTemporarySources()
        {
            Interlocked.Increment(ref _ownedSourceObservationCount);
            var availability = Availability;
            if (!availability.IsAvailable)
            {
                return IntonerIpcCallResult<IReadOnlyList<Intoner.Objects.Api.TemporarySourceInfo>>.Failed(
                    IntonerIpcCallStatus.Unavailable,
                    availability,
                    "Intoner is unavailable.");
            }

            lock (_gate)
            {
                return IntonerIpcCallResult<IReadOnlyList<Intoner.Objects.Api.TemporarySourceInfo>>.Succeeded(
                    _ownedSources,
                    availability);
            }
        }

        public IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceMutationResult> ApplyTemporarySource(
            Intoner.Objects.Api.TemporarySourceApplyRequest source)
        {
            BeforeApply?.Invoke();
            var availability = Availability;
            Intoner.Objects.Api.TemporarySourceMutationResult? receipt;
            lock (_gate)
            {
                receipt = _nextApplyReceipt;
                _nextApplyReceipt = null;
                if (receipt is { IsAccepted: false })
                {
                    return IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceMutationResult>.Succeeded(
                        receipt with { SourceRevision = source.Revision },
                        availability);
                }
                _appliedSources.Add(source);
                var owned = new Intoner.Objects.Api.TemporarySourceInfo(
                    source.SourceId,
                    source.SessionId,
                    source.Name,
                    source.Revision,
                    DateTime.UtcNow,
                    source.Objects,
                    source.Collections);
                _ownedSources = [.. _ownedSources.Where(item => item.SourceId != source.SourceId), owned];
            }

            return IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceMutationResult>.Succeeded(
                receipt is not null ? receipt with { SourceRevision = source.Revision }
                : new Intoner.Objects.Api.TemporarySourceMutationResult(
                    Intoner.Objects.Api.TemporarySourceMutationStatus.Success,
                    source.Revision,
                    IsAccepted: true,
                    SceneRevision: source.Revision,
                    Message: string.Empty),
                availability);
        }

        public IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceMutationResult> RemoveTemporarySource(
            Intoner.Objects.Api.TemporarySourceRemoveRequest request)
        {
            BeforeRemove?.Invoke();
            var availability = Availability;
            lock (_gate)
            {
                _removedSources.Add(request);
                if (_rejectNextRemove)
                {
                    _rejectNextRemove = false;
                    return IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult>.Succeeded(
                        new(IntonerApi.TemporarySourceMutationStatus.InvalidSource, request.Revision,
                            IsAccepted: false, SceneRevision: 0, Message: "Removal rejected for test"), availability);
                }
                _ownedSources = [.. _ownedSources.Where(item => item.SourceId != request.SourceId)];
            }

            return IntonerIpcCallResult<Intoner.Objects.Api.TemporarySourceMutationResult>.Succeeded(
                new Intoner.Objects.Api.TemporarySourceMutationResult(
                    Intoner.Objects.Api.TemporarySourceMutationStatus.Success,
                    request.Revision,
                    IsAccepted: true,
                    SceneRevision: request.Revision,
                    Message: string.Empty),
                availability);
        }

        public IntonerIpcCallResult<Intoner.Objects.Api.ObjectSceneSnapshot> GetSceneRuntime()
        {
            var availability = Availability;
            lock (_gate)
                return IntonerIpcCallResult<Intoner.Objects.Api.ObjectSceneSnapshot>.Succeeded(_scene, availability);
        }

        internal void PublishAvailability(Intoner.Objects.Api.IntonerApiAvailability availability)
        {
            Volatile.Write(ref _availability, availability);
            _availabilityChanged?.Invoke(availability);
        }

        internal void ReplaceHost(Guid hostInstanceId, bool clearOwnedSources)
        {
            if (clearOwnedSources)
            {
                lock (_gate)
                    _ownedSources = [];
            }

            PublishAvailability(Ready(hostInstanceId));
        }

        internal void AddOwnedSource(Intoner.Objects.Api.TemporarySourceInfo source)
        {
            lock (_gate)
                _ownedSources = [.. _ownedSources.Where(item => item.SourceId != source.SourceId), source];
        }

        internal void SetOwnedSources(ImmutableArray<Intoner.Objects.Api.TemporarySourceInfo> sources)
        {
            lock (_gate)
                _ownedSources = sources;
        }

        internal void RejectNextApply(Intoner.Objects.Api.TemporarySourceMutationStatus status)
        {
            lock (_gate)
            {
                _nextApplyReceipt = new Intoner.Objects.Api.TemporarySourceMutationResult(
                    status,
                    SourceRevision: 0,
                    IsAccepted: false,
                    SceneRevision: 0,
                    Message: "rejected for test");
            }
        }

        internal void RejectNextRemove()
        {
            lock (_gate)
                _rejectNextRemove = true;
        }

        internal void AcceptNextApplyWithRuntimeFailure(string message)
        {
            lock (_gate)
            {
                _nextApplyReceipt = new Intoner.Objects.Api.TemporarySourceMutationResult(
                    Intoner.Objects.Api.TemporarySourceMutationStatus.RuntimeApplyFailed,
                    SourceRevision: 0,
                    IsAccepted: true,
                    SceneRevision: 0,
                    Message: message);
            }
        }

        internal void PublishScene(Intoner.Objects.Api.ObjectSceneSnapshot scene)
        {
            lock (_gate)
                _scene = scene;
            _sceneChanged?.Invoke(new Intoner.Objects.Api.ObjectSceneChanged(
                Availability.Info?.InstanceId ?? Guid.Empty,
                scene.Revision));
        }
    }

    private static Intoner.Objects.Api.IntonerApiAvailability Unavailable()
        => new(Intoner.Objects.Api.IntonerApiConnectionStatus.Unavailable);

    private static Intoner.Objects.Api.IntonerApiAvailability Ready(Guid hostInstanceId)
        => new(
            Intoner.Objects.Api.IntonerApiConnectionStatus.Ready,
            new Intoner.Objects.Api.ObjectApiInfo(
                new Intoner.Objects.Api.ObjectApiVersion(1, 0),
                "test",
                hostInstanceId,
                Intoner.Objects.Api.ObjectApiHostState.Ready,
                Intoner.Objects.Api.ObjectApiCapabilities.TemporarySources));
}
