using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.Dto.User;
using LightlessSync.API.SignalR;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Threading.Channels;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutReceivePolicyTests
{
    [Fact]
    public async Task Initial_catalog_receives_existing_subscriptions_without_settling()
    {
        await using var harness = await Harness.CreateAsync(Entry("a"));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
        Assert.False(harness.Delays.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task Catalog_is_current_while_incoming_layouts_wait_to_settle()
    {
        await using var harness = await Harness.CreatePendingAsync(Entry("a"));
        var delay = await harness.NextDelayAsync();

        Assert.True(harness.Catalog.Current.IsCurrent);
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        delay.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task Settling_admits_a_layout_without_another_catalog_notification()
    {
        await using var harness = await Harness.CreateWithoutNotificationsAsync(Entry("a", receiveIntent: false));
        await harness.RefreshWithoutNotificationAsync(Entry("a"));
        harness.UpdatePolicy();
        var delay = await harness.NextDelayAsync();

        delay.Complete();

        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task A_new_revision_restarts_settling_even_if_its_notification_has_not_arrived()
    {
        await using var harness = await Harness.CreateWithoutNotificationsAsync(Entry("a", receiveIntent: false));
        await harness.RefreshWithoutNotificationAsync(Entry("a"));
        harness.UpdatePolicy();
        var first = await harness.NextDelayAsync();
        await harness.RefreshWithoutNotificationAsync(Entry("a", revision: 2));

        first.Complete();

        var second = await harness.NextDelayAsync();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        second.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want, revision: 2);
    }

    [Fact]
    public async Task Settling_rechecks_local_settings_without_restarting_the_remaining_targets()
    {
        await using var harness = await Harness.CreateWithoutNotificationsAsync(
            Entry("a", receiveIntent: false), Entry("b", receiveIntent: false));
        await harness.RefreshWithoutNotificationAsync(Entry("a"), Entry("b"));
        harness.UpdatePolicy();
        var delay = await harness.NextDelayAsync();
        harness.Blacklisted.Add("a");

        delay.Complete();

        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.WantNone);
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Want);
        Assert.False(harness.Delays.Reader.TryPeek(out _));

        harness.Blacklisted.Clear();
        harness.UpdatePolicy();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        (await harness.NextDelayAsync()).Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task One_invalidated_entry_during_bootstrap_does_not_delay_other_initial_subscriptions()
    {
        await using var harness = await Harness.CreateAsync(Entry("a"), Entry("b"));
        var full = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var partial = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.PendingFetch = full.Task;
        harness.PendingEntryFetch = partial.Task;
        harness.Source.Publish(harness.NewSession("user-b"));
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Unknown);
        harness.Catalog.RecordInvalidation([Entry("a").ActivationKey]);

        full.SetResult(harness.ServerCatalog);
        await WaitUntilAsync(() => harness.Catalog.Current.HasFullCatalog);
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Want);
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        Assert.False(harness.Delays.Reader.TryPeek(out _));

        partial.SetResult(new(null, [Entry("a")]));
        (await harness.NextDelayAsync()).Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task Publication_burst_restarts_settling_and_submits_only_the_final_targets()
    {
        await using var harness = await Harness.CreateAsync(Entry("a"), Entry("b"));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);

        harness.Refresh(Entry("a", revision: 2), Entry("b"));
        var first = await harness.NextDelayAsync();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        harness.Refresh(Entry("a", revision: 2), Entry("b", revision: 2));
        var last = await harness.NextDelayAsync();

        Assert.True(first.IsDisposed);
        first.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Unknown);
        last.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want, revision: 2);
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Want, revision: 2);
    }

    [Theory]
    [InlineData(IntonerLayoutActivationKind.Pair)]
    [InlineData(IntonerLayoutActivationKind.Syncshell)]
    public async Task Subscribe_bypasses_only_its_own_activation(IntonerLayoutActivationKind kind)
    {
        await using var harness = await Harness.CreatePendingAsync(Entry("a", receiveIntent: false, kind: kind), Entry("b"));
        var pending = await harness.NextDelayAsync();
        harness.Commit(Entry("a", kind: kind));

        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Unknown);
        if (pending.IsDisposed)
            pending = await harness.NextDelayAsync();
        pending.Complete();
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task Unsubscribe_during_settling_is_immediate_and_cannot_be_undone_by_the_timer()
    {
        await using var harness = await Harness.CreatePendingAsync(Entry("a"), Entry("b"));
        var pending = await harness.NextDelayAsync();
        harness.Commit(Entry("a", receiveIntent: false));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.WantNone);

        pending.Complete();
        await harness.ExpectAsync("b", IntonerLayoutDesiredKind.Want);
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.WantNone);
    }

    [Fact]
    public async Task Audience_change_does_not_restart_receive_settling()
    {
        await using var harness = await Harness.CreatePendingAsync(Entry("a"));
        var pending = await harness.NextDelayAsync();
        Assert.True(harness.Catalog.CommitPersonalAudienceMutation(harness.Session,
            new(IntonerLayoutPersonalAudience.AllPairs, [])));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        Assert.True(harness.Catalog.Current.IsCurrent);
        Assert.False(pending.IsDisposed);

        pending.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task Unchanged_catalog_does_not_delay_an_already_admitted_subscription()
    {
        await using var harness = await Harness.CreateAsync(Entry("a", receiveIntent: false));
        harness.Commit(Entry("a"));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);

        harness.Refresh(Entry("a"));

        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
        while (harness.Delays.Reader.TryRead(out var delay))
            Assert.True(delay.IsDisposed);
    }

    [Fact]
    public async Task Disconnect_cancels_pending_admission_and_reconnect_waits_for_fresh_facts()
    {
        await using var harness = await Harness.CreatePendingAsync(Entry("a"));
        var old = await harness.NextDelayAsync();
        harness.Source.Publish(null);
        await WaitUntilAsync(() => old.IsDisposed);
        old.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);

        harness.Source.Publish(harness.Session);
        var fresh = await harness.NextDelayAsync();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        fresh.Complete();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task New_account_does_not_inherit_admission_or_accept_an_old_accounts_bypass()
    {
        await using var harness = await Harness.CreateAsync(Entry("a", receiveIntent: false));
        harness.Commit(Entry("a"));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
        harness.ServerCatalog = new(null, [Entry("a")]);
        var freshCatalog = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.PendingFetch = freshCatalog.Task;
        harness.Source.Publish(harness.NewSession("another-user"));

        Assert.False(harness.Catalog.CommitIntentMutation(harness.Session, Entry("a")));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Unknown);
        freshCatalog.SetResult(harness.ServerCatalog);
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
    }

    [Fact]
    public async Task Stop_cancels_settling_and_prevents_later_policy_publication()
    {
        await using var harness = await Harness.CreatePendingAsync(Entry("a"));
        var pending = await harness.NextDelayAsync();
        await harness.ReceivePolicy.StopAsync(CancellationToken.None);
        await harness.Coordinator.DrainForTestsAsync();
        var snapshot = harness.Coordinator.Current;

        pending.Complete();
        harness.Refresh(Entry("a", revision: 2));
        Assert.True(pending.IsDisposed);
        await harness.Coordinator.DrainForTestsAsync();
        Assert.Same(snapshot, harness.Coordinator.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_pause_or_blacklist_and_resumption_of_an_unchanged_layout_are_immediate(bool blacklist)
    {
        await using var harness = await Harness.CreateAsync(Entry("a"));
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);

        if (blacklist)
            harness.Blacklisted.Add("a");
        else
            harness.Collection.PairsByUid["a"].SetPersistentOwnPermissions(UserPermissions.Paused);
        harness.WakePolicy();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.WantNone);

        harness.Blacklisted.Clear();
        harness.Collection.PairsByUid["a"].SetPersistentOwnPermissions(UserPermissions.NoneSet);
        harness.WakePolicy();
        await harness.ExpectAsync("a", IntonerLayoutDesiredKind.Want);
        Assert.False(harness.Delays.Reader.TryPeek(out _));
    }

    private static IntonerLayoutCatalogEntryDto Entry(string uid, long revision = 1, bool receiveIntent = true,
        IntonerLayoutActivationKind kind = IntonerLayoutActivationKind.Pair)
    {
        var layout = new IntonerLayoutRefDto(Guid.Parse("11111111-1111-1111-1111-111111111111"),
            revision, 1, new string(revision == 1 ? 'a' : 'b', 64));
        return new(new(kind, uid),
            new(layout, "layout", null, 1, 0, 0, 0, DateTimeOffset.UnixEpoch,
                IntonerLayoutPublicationAvailability.Available), receiveIntent, revision);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class PendingDelay(TimerCallback callback, object? state) : ITimer
    {
        private int _disposed;
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        internal void Complete() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class PolicyTimeProvider : TimeProvider
    {
        internal Channel<PendingDelay> Delays { get; } = Channel.CreateUnbounded<PendingDelay>();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(3), dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new PendingDelay(callback, state);
            Delays.Writer.TryWrite(timer);
            return timer;
        }
    }

    private sealed class SessionSource : IApiConnectionSessionSource
    {
        private Action<ApiConnectionSession?>? _subscriber;
        public void Subscribe(Action<ApiConnectionSession?> subscriber) => _subscriber = subscriber;
        public void Unsubscribe(Action<ApiConnectionSession?> subscriber) => _subscriber = null;
        internal void Publish(ApiConnectionSession? session) => _subscriber?.Invoke(session);
    }

    private sealed class Harness : IAsyncDisposable
    {
        internal SessionSource Source { get; } = new();
        internal ApiConnectionSession Session { get; }
        private readonly TestHubConnection _hub = new();
        internal IntonerLayoutCatalogService Catalog { get; }
        internal IntonerLayoutReceivePolicy ReceivePolicy { get; }
        internal IntonerLayoutCoordinator Coordinator { get; }
        internal PairCollectionView Collection { get; }
        internal HashSet<string> Blacklisted { get; }
        private readonly BlacklistService _blacklist;
        internal IntonerLayoutCatalogDto ServerCatalog { get; set; }
        internal Task<IntonerLayoutCatalogDto>? PendingFetch { get; set; }
        internal Task<IntonerLayoutCatalogDto>? PendingEntryFetch { get; set; }
        private readonly PolicyTimeProvider _timeProvider = new();
        internal Channel<PendingDelay> Delays => _timeProvider.Delays;

        private Harness(IntonerLayoutCatalogEntryDto[] entries)
        {
            ServerCatalog = new(null, entries.ToList());
            _hub.Handler = HandleHubInvocationAsync;
            Session = NewSession();
            Catalog = new(NullLogger<IntonerLayoutCatalogService>.Instance, Source);
            var pairs = entries.Where(entry => entry.ActivationKey.Kind == IntonerLayoutActivationKind.Pair)
                .ToDictionary(entry => entry.ActivationKey.Id, entry =>
                new Pair(NullLogger<Pair>.Instance,
                    new UserFullPairDto(new UserData(entry.ActivationKey.Id), IndividualPairStatus.Bidirectional,
                        [], UserPermissions.NoneSet, UserPermissions.NoneSet),
                    null!, null!, null!, null!, null!));
            var groups = entries.Where(entry => entry.ActivationKey.Kind == IntonerLayoutActivationKind.Syncshell)
                .ToDictionary(entry => entry.ActivationKey.Id, entry =>
                    new GroupFullInfoDto(new GroupData(entry.ActivationKey.Id), new UserData("owner"),
                        default, default, default, [], 1));
            Collection = PairCollectionView.Empty with { PairsByUid = pairs, GroupsByGid = groups };
            var mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance, null!, null!);
            var pairManager = PairManagerSnapshotTests.Manager(pairs, groups.Values.ToArray());
            _blacklist = new(NullLogger<BlacklistService>.Instance, mediator, null!);
            Blacklisted = (HashSet<string>)typeof(BlacklistService)
                .GetField("_blacklistedUids", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_blacklist)!;
            Coordinator = new(NullLogger<IntonerLayoutCoordinator>.Instance, mediator,
                new UnavailableIntoner(), null!, null!);
            ReceivePolicy = new(NullLogger<IntonerLayoutReceivePolicy>.Instance, mediator,
                Catalog, pairManager, _blacklist, Coordinator, _timeProvider);
        }

        internal ApiConnectionSession NewSession(string uid = "user-a") => _hub.CreateSession(uid: uid);

        private async Task<object?> HandleHubInvocationAsync(string method, object?[] args, CancellationToken token)
        {
            if (method == nameof(ILightlessHub.IntonerLayoutsGetCatalog))
                return await (PendingFetch ?? Task.FromResult(ServerCatalog));
            Assert.Equal(nameof(ILightlessHub.IntonerLayoutsGetCatalogEntries), method);
            var keys = Assert.IsType<List<IntonerLayoutActivationKeyDto>>(Assert.Single(args));
            return await (PendingEntryFetch ?? Task.FromResult(new IntonerLayoutCatalogDto(null,
                keys.Select(key => ServerCatalog.Entries.FirstOrDefault(entry => entry.ActivationKey == key)
                    ?? new IntonerLayoutCatalogEntryDto(key, null)).ToList())));
        }

        internal static async Task<Harness> CreateAsync(params IntonerLayoutCatalogEntryDto[] entries)
        {
            var harness = new Harness(entries);
            await harness.Coordinator.StartAsync(CancellationToken.None);
            await harness.ReceivePolicy.StartAsync(CancellationToken.None);
            harness.Source.Publish(harness.Session);
            foreach (var entry in entries)
                await harness.ExpectAsync(entry.ActivationKey.Id,
                    entry.ReceiveIntent ? IntonerLayoutDesiredKind.Want : IntonerLayoutDesiredKind.WantNone);
            return harness;
        }

        internal static async Task<Harness> CreatePendingAsync(params IntonerLayoutCatalogEntryDto[] entries)
        {
            var harness = await CreateAsync(entries.Select(entry => entry with { ReceiveIntent = false }).ToArray());
            harness.Refresh(entries);
            return harness;
        }

        // Drive policy notifications ourselves to test a timer running before a queued notification.
        internal static async Task<Harness> CreateWithoutNotificationsAsync(params IntonerLayoutCatalogEntryDto[] entries)
        {
            var harness = new Harness(entries);
            await harness.Coordinator.StartAsync(CancellationToken.None);
            harness.Source.Publish(harness.Session);
            await WaitUntilAsync(() => harness.Catalog.Current.IsCurrent);
            harness.UpdatePolicy();
            return harness;
        }

        internal async Task RefreshWithoutNotificationAsync(params IntonerLayoutCatalogEntryDto[] entries)
        {
            Refresh(entries);
            await WaitUntilAsync(() => Catalog.Current.IsCurrent && entries.All(entry =>
                Catalog.Current.LastKnownEntries.GetValueOrDefault(entry.ActivationKey) == entry));
        }

        internal void UpdatePolicy()
            => typeof(IntonerLayoutReceivePolicy)
                .GetMethod("UpdatePolicy", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)!
                .Invoke(ReceivePolicy, null);

        internal void Refresh(params IntonerLayoutCatalogEntryDto[] entries)
        {
            ServerCatalog = new(null, entries.ToList());
            Catalog.RecordInvalidation();
        }

        internal void Commit(IntonerLayoutCatalogEntryDto entry)
            => Assert.True(Catalog.CommitIntentMutation(Session, entry));

        internal void WakePolicy()
            => Assert.True(Catalog.CommitPersonalAudienceMutation(Session,
                new(IntonerLayoutPersonalAudience.DirectPairs, [])));

        internal async Task<PendingDelay> NextDelayAsync()
            => await Delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        internal async Task ExpectAsync(string uid, IntonerLayoutDesiredKind kind, long? revision = null)
        {
            await Coordinator.DrainForTestsAsync();
            await WaitUntilAsync(() => Coordinator.Current.Activations.Values.Any(entry =>
                entry.ActivationKey.Id == uid && entry.Desired == kind
                && (revision is null || entry.Summary?.LayoutRef.PublicationRevision == revision)));
        }

        public async ValueTask DisposeAsync()
        {
            await ReceivePolicy.StopAsync(CancellationToken.None);
            Catalog.Dispose();
            await Coordinator.StopAsync(CancellationToken.None);
            Coordinator.Dispose();
            _blacklist.Dispose();
            await _hub.DisposeAsync();
        }
    }

    // Policy decisions remain observable when Intoner is absent, without preparing or installing layouts.
    private sealed class UnavailableIntoner : IIntonerIpcAdapter
    {
        public IntonerApi.IntonerApiAvailability Availability { get; } = new(IntonerApi.IntonerApiConnectionStatus.Unavailable);
        public event Action<IntonerApi.IntonerApiAvailability> AvailabilityChanged { add { } remove { } }
        public event Action<IntonerApi.SavedObjectLayoutsChanged> SavedLayoutsChanged { add { } remove { } }
        public event Action<IntonerApi.ObjectSceneChanged> SceneChanged { add { } remove { } }
        public IntonerApi.IntonerApiAvailability RefreshAvailability() => Availability;
        public IntonerIpcCallResult<IReadOnlyList<IntonerApi.TemporarySourceInfo>> GetOwnedTemporarySources()
            => IntonerIpcCallResult<IReadOnlyList<IntonerApi.TemporarySourceInfo>>.Failed(
                IntonerIpcCallStatus.Unavailable, Availability, "Intoner is unavailable");
        public IntonerIpcCallResult<IntonerApi.SavedObjectLayoutsSnapshot> GetSavedLayouts() => throw new NotSupportedException();
        public IntonerIpcCallResult<IntonerApi.SavedObjectLayout?> GetSavedLayout(Guid layoutId) => throw new NotSupportedException();
        public Task<IntonerIpcCallResult<IntonerApi.TemporarySourceBuildResult>> BuildTemporarySourceAsync(
            IntonerApi.TemporarySourceBuildRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> ApplyTemporarySource(
            IntonerApi.TemporarySourceApplyRequest source) => throw new NotSupportedException();
        public IntonerIpcCallResult<IntonerApi.TemporarySourceMutationResult> RemoveTemporarySource(
            IntonerApi.TemporarySourceRemoveRequest request) => throw new NotSupportedException();
        public IntonerIpcCallResult<IntonerApi.ObjectSceneSnapshot> GetSceneRuntime() => throw new NotSupportedException();
    }
}
