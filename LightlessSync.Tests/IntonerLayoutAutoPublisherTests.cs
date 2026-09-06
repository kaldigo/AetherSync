using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Immutable;
using System.Net;
using System.Threading.Channels;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutAutoPublisherTests
{
    private const string ServiceUri = "wss://example.test";
    private const string UserUid = "user-a";
    private const string Digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly Guid LocalLayoutId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Newer_local_revision_with_unchanged_personal_head_is_pending()
    {
        var publication = Summary(revision: 7, Digest, description: null);
        var catalog = Catalog(personal: publication, personalRevision: 7);
        var binding = Binding(
            new IntonerLayoutPublicationTargetDto(IntonerLayoutPublicationTargetKind.Personal),
            acceptedLocalRevision: 3,
            acceptedServerRevision: 7,
            acceptedDigest: Digest);

        var candidate = Assert.Single(IntonerLayoutAutoPublisher.GetPendingPublications(
            [binding],
            SavedLayouts(localRevision: 4),
            catalog));

        Assert.Equal(LocalLayoutId, candidate.LocalSavedLayoutId);
        Assert.Equal(4, candidate.LocalRevision);
        Assert.Equal(7, candidate.ExpectedServerPublicationRevision);
        Assert.Equal(IntonerLayoutPublicationTargetKind.Personal, candidate.Target.Kind);
    }

    [Fact]
    public void First_publication_and_unchanged_local_revision_are_not_automatic()
    {
        var target = new IntonerLayoutPublicationTargetDto(IntonerLayoutPublicationTargetKind.Personal);
        var catalog = Catalog(personal: Summary(7, Digest, null), personalRevision: 7);
        var unpublishedBinding = new IntonerLayoutPublicationBindingConfig
        {
            ServiceUri = ServiceUri,
            UserUID = UserUid,
            Target = target,
            LocalSavedLayoutId = LocalLayoutId,
        };
        var unchangedBinding = Binding(target, 4, 7, Digest);

        Assert.Empty(IntonerLayoutAutoPublisher.GetPendingPublications(
            [unpublishedBinding, unchangedBinding],
            SavedLayouts(localRevision: 4),
            catalog));
    }

    [Theory]
    [InlineData(8, Digest)]
    [InlineData(7, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    public void A_changed_server_head_stops_automatic_publication(
        long currentServerRevision,
        string currentDigest)
    {
        var target = new IntonerLayoutPublicationTargetDto(IntonerLayoutPublicationTargetKind.Personal);
        var binding = Binding(target, 3, 7, Digest);
        var catalog = Catalog(
            personal: Summary(currentServerRevision, currentDigest, null),
            personalRevision: currentServerRevision);

        Assert.Empty(IntonerLayoutAutoPublisher.GetPendingPublications(
            [binding],
            SavedLayouts(localRevision: 4),
            catalog));
    }

    [Fact]
    public void Syncshell_publication_keeps_its_server_description()
    {
        const string groupGid = "group-a";
        const string description = "Keep this description";
        var target = new IntonerLayoutPublicationTargetDto(
            IntonerLayoutPublicationTargetKind.Syncshell,
            groupGid);
        var key = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, groupGid);
        var summary = Summary(12, Digest, description);
        var catalog = Catalog(entries: ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutCatalogEntryDto>
            .Empty
            .Add(key, new IntonerLayoutCatalogEntryDto(key, summary, PublicationRevision: 12)));

        var candidate = Assert.Single(IntonerLayoutAutoPublisher.GetPendingPublications(
            [Binding(target, 20, 12, Digest)],
            SavedLayouts(localRevision: 21),
            catalog));

        Assert.Equal(description, candidate.Description);
        Assert.Equal(groupGid, candidate.Target.GroupGID);
    }

    [Fact]
    public void A_stale_catalog_never_starts_automatic_publication()
    {
        var target = new IntonerLayoutPublicationTargetDto(IntonerLayoutPublicationTargetKind.Personal);
        var catalog = Catalog(personal: Summary(7, Digest, null), personalRevision: 7) with
        {
            HasFullCatalog = false,
        };

        Assert.Empty(IntonerLayoutAutoPublisher.GetPendingPublications(
            [Binding(target, 3, 7, Digest)],
            SavedLayouts(localRevision: 4),
            catalog));
    }

    [Fact]
    public void An_unrelated_stale_entry_does_not_block_automatic_publication()
    {
        var target = new IntonerLayoutPublicationTargetDto(IntonerLayoutPublicationTargetKind.Personal);
        var catalog = Catalog(personal: Summary(7, Digest, null), personalRevision: 7)
            .InvalidateEntries([new(IntonerLayoutActivationKind.Pair, "other")]);

        Assert.False(catalog.IsCurrent);
        Assert.Single(IntonerLayoutAutoPublisher.GetPendingPublications(
            [Binding(target, 3, 7, Digest)], SavedLayouts(localRevision: 4), catalog));

        catalog = catalog.InvalidateEntries([catalog.Scope!.OwnPublicationKey]);
        Assert.Empty(IntonerLayoutAutoPublisher.GetPendingPublications(
            [Binding(target, 3, 7, Digest)], SavedLayouts(localRevision: 4), catalog));
    }

    [Fact]
    public async Task Retry_keeps_the_first_failure_deadline_finishes_the_batch_and_reads_current_inputs()
    {
        await using var fixture = new WorkerFixture(includeSyncshell: true);
        await fixture.Worker.StartAsync(CancellationToken.None);
        fixture.Connect();
        var first = await fixture.NextPublicationAsync();
        Assert.EndsWith("/personal", first.Uri.AbsolutePath);
        first.Fail();

        var second = await fixture.NextPublicationAsync();
        Assert.Contains("group-a", second.Uri.AbsolutePath);
        fixture.Time.Advance(TimeSpan.FromMinutes(1));
        second.Fail();
        Assert.Equal(TimeSpan.FromMinutes(4), await fixture.Time.NextDelayAsync());

        var replacementSession = fixture.Connect();
        fixture.Intoner.ChangeRevision(9);
        fixture.Time.Advance(TimeSpan.FromSeconds(239));
        Assert.False(fixture.Publications.Reader.TryPeek(out _));

        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        var retry = await fixture.NextPublicationAsync();
        Assert.Same(replacementSession, retry.Session);
        Assert.Equal("Layout 9", retry.Publication!.Name);
    }

    [Fact]
    public async Task Saved_layout_edits_wait_for_three_seconds_of_quiet_including_an_edit_at_timestamp_zero()
    {
        await using var fixture = new WorkerFixture();
        await fixture.Worker.StartAsync(CancellationToken.None);
        fixture.Intoner.ChangeRevision(5);
        fixture.Connect();
        Assert.Equal(TimeSpan.FromSeconds(3), await fixture.Time.NextDelayAsync());
        fixture.Time.Advance(TimeSpan.FromSeconds(2));
        fixture.Intoner.ChangeRevision(6);
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(2), await fixture.Time.NextDelayAsync());
        Assert.False(fixture.Publications.Reader.TryPeek(out _));
        fixture.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("Layout 6", (await fixture.NextPublicationAsync()).Publication!.Name);
    }

    [Fact]
    public async Task Stopping_cancels_a_retry_wait_without_advancing_time()
    {
        await using var fixture = new WorkerFixture();
        await fixture.Worker.StartAsync(CancellationToken.None);
        fixture.Connect();
        (await fixture.NextPublicationAsync()).Fail();
        Assert.Equal(TimeSpan.FromMinutes(5), await fixture.Time.NextDelayAsync());
        await fixture.Worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fixture.Worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Http_rate_limiting_retries_and_records_the_eventual_publication()
    {
        await using var fixture = new WorkerFixture();
        await fixture.Worker.StartAsync(CancellationToken.None);
        fixture.Connect();
        var first = await fixture.NextPublicationAsync();
        first.Completion.SetResult(new(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{\"status\":429,\"title\":\"Too many requests\"}"),
        });
        Assert.Equal(TimeSpan.FromMinutes(5), await fixture.Time.NextDelayAsync());

        fixture.Time.Advance(TimeSpan.FromSeconds(299));
        Assert.False(fixture.Publications.Reader.TryPeek(out _));
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        var retry = await fixture.NextPublicationAsync();
        Assert.Equal(first.Publication!.Name, retry.Publication!.Name);
        retry.Complete(IntonerLayoutPublicationMutationStatus.Success);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.Configuration.GetBinding(ServiceUri, UserUid,
                   new(IntonerLayoutPublicationTargetKind.Personal))?.LastPublication?.LocalRevision != 4)
            await Task.Delay(10, timeout.Token);
        Assert.Equal(10, fixture.Configuration.GetBinding(ServiceUri, UserUid,
            new(IntonerLayoutPublicationTargetKind.Personal))!.LastPublication!.ServerPublicationRevision);
    }

    [Fact]
    public async Task A_rejected_candidate_is_not_retried_with_a_transiently_failed_candidate()
    {
        await using var fixture = new WorkerFixture(includeSyncshell: true);
        await fixture.Worker.StartAsync(CancellationToken.None);
        fixture.Connect();
        var first = await fixture.NextPublicationAsync();
        Assert.EndsWith("/personal", first.Uri.AbsolutePath);
        first.Complete(IntonerLayoutPublicationMutationStatus.InvalidSnapshot, HttpStatusCode.BadRequest);

        var second = await fixture.NextPublicationAsync();
        Assert.Contains("group-a", second.Uri.AbsolutePath);
        second.Fail();
        Assert.Equal(TimeSpan.FromMinutes(5), await fixture.Time.NextDelayAsync());
        fixture.Time.Advance(TimeSpan.FromMinutes(5));

        var retry = await fixture.NextPublicationAsync();
        Assert.Equal(second.Uri, retry.Uri);
    }

    private sealed class ObservedTimeProvider : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _delays = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _delays.Writer.TryWrite(dueTime);
            return timer;
        }

        internal Task<TimeSpan> NextDelayAsync()
            => _delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class WorkerFixture : IAsyncDisposable
    {
        private readonly IntonerPublicationTestEnvironment _environment = new() { PauseMutations = true };

        internal ObservedTimeProvider Time { get; } = new();
        internal PublicationIntoner Intoner => _environment.Intoner;
        internal IntonerLayoutConfigService Configuration => _environment.Configuration;
        internal IntonerLayoutAutoPublisher Worker { get; }
        internal Channel<PublicationHttpRequest> Publications => _environment.Mutations;

        internal WorkerFixture(bool includeSyncshell = false)
        {
            Intoner.SetLayout(LocalLayoutId, 4);
            var targets = new List<IntonerLayoutPublicationTargetDto> { new(IntonerLayoutPublicationTargetKind.Personal) };
            if (includeSyncshell)
                targets.Add(new(IntonerLayoutPublicationTargetKind.Syncshell, "group-a"));
            foreach (var target in targets)
            {
                _environment.Configuration.Select(ServiceUri, UserUid, target, LocalLayoutId);
                _environment.Configuration.RecordPublication(ServiceUri, UserUid, target, LocalLayoutId, 3, Digest, 7);
            }

            var key = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, "group-a");
            _environment.ServerCatalog = new IntonerLayoutCatalogDto(Summary(7, Digest, null),
                includeSyncshell ? [new(key, Summary(7, Digest, null), PublicationRevision: 7)] : [],
                OwnPersonalPublicationRevision: 7);
            Worker = new(NullLogger<IntonerLayoutAutoPublisher>.Instance, _environment.Sessions, Intoner,
                _environment.Catalog, _environment.Configuration, _environment.Publisher, _environment.Snapshots,
                _environment.Mediator, Time);
        }

        internal ApiConnectionSession Connect()
            => _environment.Connect(ServiceUri, UserUid);

        internal Task<PublicationHttpRequest> NextPublicationAsync() => _environment.NextMutationAsync();

        public async ValueTask DisposeAsync()
        {
            await Worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Worker.Dispose();
            _environment.Dispose();
        }
    }

    private static IntonerLayoutPublicationBindingConfig Binding(
        IntonerLayoutPublicationTargetDto target,
        long acceptedLocalRevision,
        long acceptedServerRevision,
        string acceptedDigest)
        => new()
        {
            ServiceUri = ServiceUri,
            UserUID = UserUid,
            Target = target,
            LocalSavedLayoutId = LocalLayoutId,
            LastPublication = new IntonerLayoutPublishedRevisionConfig(
                acceptedLocalRevision,
                acceptedDigest,
                acceptedServerRevision),
        };

    private static Intoner.Objects.Api.SavedObjectLayoutsSnapshot SavedLayouts(long localRevision)
        => new(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            localRevision,
            [new Intoner.Objects.Api.SavedObjectLayoutInfo(
                LocalLayoutId,
                "Layout",
                localRevision,
                DateTime.UnixEpoch,
                DateTime.UnixEpoch)]);

    private static IntonerLayoutCatalogSnapshot Catalog(
        IntonerLayoutSummaryDto? personal = null,
        long personalRevision = 0,
        ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutCatalogEntryDto>? entries = null)
        => new(
            IntonerLayoutCatalogScope.ForSession(ServiceUri, UserUid),
            true,
            personal,
            personalRevision,
            IntonerLayoutPersonalAudienceSnapshot.Default,
            entries ?? ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutCatalogEntryDto>.Empty);

    private static IntonerLayoutSummaryDto Summary(
        long revision,
        string digest,
        string? description)
        => new(
            new IntonerLayoutRefDto(
                Guid.Parse("33333333-3333-3333-3333-333333333333"),
                revision,
                1,
                digest),
            "Layout",
            description,
            1,
            0,
            0,
            1,
            DateTimeOffset.UnixEpoch,
            IntonerLayoutPublicationAvailability.Available);
}
