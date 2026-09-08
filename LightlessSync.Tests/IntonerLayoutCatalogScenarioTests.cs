using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.API.SignalR;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Intoner;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Threading.Channels;

namespace LightlessSync.Tests;

public sealed class IntonerLayoutCatalogScenarioTests
{
    [Fact]
    public async Task Ready_session_loads_its_catalog()
    {
        var source = new ScenarioSessionSource();
        var session = source.NewSession();
        using var catalog = CreateCatalog(source, (_, _) => Task.FromResult(Catalog("loaded")));

        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.Equal("loaded", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
    }

    [Fact]
    public async Task Callback_marks_the_catalog_stale_and_starts_refreshing_without_a_delay()
    {
        var source = new ScenarioSessionSource();
        var session = source.NewSession();
        var refresh = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCount = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => Interlocked.Increment(ref fetchCount) == 1
                ? Task.FromResult(Catalog("initial"))
                : refresh.Task);
        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        catalog.RecordInvalidation();

        Assert.False(catalog.Current.IsCurrent);
        Assert.Equal("initial", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
        Assert.Equal(2, fetchCount);
        refresh.SetResult(Catalog("refreshed"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.Equal("refreshed", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
    }

    [Fact]
    public async Task Confirmed_intent_notifies_only_until_the_subscription_is_disposed()
    {
        var source = new ScenarioSessionSource();
        var session = source.NewSession();
        using var catalog = CreateCatalog(source, (_, _) => Task.FromResult(Catalog("catalog")));
        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        var entry = Assert.Single(catalog.Current.LastKnownEntries.Values);
        var notifications = 0;
        using var subscription = catalog.Subscribe(() => { }, (confirmedSession, confirmedEntry) =>
        {
            Assert.Same(session, confirmedSession);
            Assert.Same(entry, confirmedEntry);
            Assert.Same(entry, catalog.Current.LastKnownEntries[entry.ActivationKey]);
            notifications++;
        });

        Assert.True(catalog.CommitIntentMutation(session, entry));
        Assert.Equal(1, notifications);
        subscription.Dispose();
        Assert.True(catalog.CommitIntentMutation(session, entry));
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task Invalidations_during_a_query_coalesce_into_one_followup_query()
    {
        var source = new ScenarioSessionSource();
        var firstRefresh = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRefresh = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCount = 0;
        using var catalog = CreateCatalog(source, (_, _) => Interlocked.Increment(ref fetchCount) switch
        {
            1 => Task.FromResult(Catalog("initial")),
            2 => firstRefresh.Task,
            3 => secondRefresh.Task,
            _ => throw new InvalidOperationException("Unexpected fetch"),
        });
        var session = source.NewSession();
        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        catalog.RecordInvalidation();
        await WaitUntilAsync(() => fetchCount == 2);
        catalog.RecordInvalidation();
        catalog.RecordInvalidation();

        firstRefresh.SetResult(Catalog("raced"));
        await WaitUntilAsync(() => fetchCount == 3);
        secondRefresh.SetResult(Catalog("current"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.Equal("current", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
    }

    [Fact]
    public async Task Failed_refresh_preserves_the_last_catalog_and_retries()
    {
        var source = new ScenarioSessionSource();
        var time = new CatalogTimeProvider();
        var fetchCount = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => Interlocked.Increment(ref fetchCount) switch
            {
                1 => Task.FromResult(Catalog("initial")),
                2 => Task.FromException<IntonerLayoutCatalogDto>(new IOException("transient")),
                3 => Task.FromResult(Catalog("recovered")),
                _ => throw new InvalidOperationException("Unexpected fetch"),
            },
            time);
        var session = source.NewSession();
        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.True(catalog.Invalidate(session));
        Assert.InRange(await time.NextTimerAsync(),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6));
        Assert.False(catalog.Current.IsCurrent);
        Assert.Equal("initial", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);

        time.Advance(TimeSpan.FromSeconds(6));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Equal("recovered", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
    }

    [Fact]
    public async Task Disconnect_retains_the_last_catalog_as_stale()
    {
        var source = new ScenarioSessionSource();
        using var catalog = CreateCatalog(source, (_, _) => Task.FromResult(Catalog("retained")));
        source.Publish(source.NewSession());
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        source.Publish(null);

        Assert.False(catalog.Current.IsCurrent);
        Assert.Equal("retained", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
    }

    [Fact]
    public async Task New_account_does_not_reuse_the_previous_accounts_catalog()
    {
        var source = new ScenarioSessionSource();
        var secondFetch = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCount = 0;
        using var catalog = CreateCatalog(source, (_, _) => Interlocked.Increment(ref fetchCount) == 1
            ? Task.FromResult(Catalog("first account"))
            : secondFetch.Task);
        source.Publish(source.NewSession(uid: "user-a"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        source.Publish(source.NewSession(uid: "user-b"));

        Assert.False(catalog.Current.IsCurrent);
        Assert.Empty(catalog.Current.LastKnownEntries);
        secondFetch.SetResult(Catalog("second account"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
    }

    [Fact]
    public async Task Known_connection_change_hides_the_previous_accounts_catalog_before_connecting()
    {
        var source = new ScenarioSessionSource();
        using var catalog = CreateCatalog(source, (_, _) => Task.FromResult(Catalog("first account")));
        source.Publish(source.NewSession());
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        catalog.PrepareForConnection("wss://other.test", "user-b");

        Assert.False(catalog.Current.IsCurrent);
        Assert.Empty(catalog.Current.LastKnownEntries);
    }

    [Fact]
    public void Unavailable_feature_is_current_and_empty_without_querying()
    {
        var source = new ScenarioSessionSource();
        var fetchCount = 0;
        using var catalog = CreateCatalog(source, (_, _) =>
        {
            Interlocked.Increment(ref fetchCount);
            return Task.FromResult(Catalog("unexpected"));
        });
        var session = source.NewSession(capabilities: new IntonerLayoutCapabilitiesDto());

        source.Publish(session);

        Assert.True(catalog.Current.IsCurrent);
        Assert.Empty(catalog.Current.LastKnownEntries);
        Assert.False(catalog.Invalidate(session));
        Assert.Equal(0, fetchCount);
    }

    [Fact]
    public async Task Disabled_feature_clears_contents_and_reenabled_session_resumes_querying()
    {
        var source = new ScenarioSessionSource();
        var fetchCount = 0;
        using var catalog = CreateCatalog(source, (_, _) =>
        {
            Interlocked.Increment(ref fetchCount);
            return Task.FromResult(Catalog("retained"));
        });
        source.Publish(source.NewSession());
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        source.Publish(source.NewSession(capabilities: EnabledCapabilities() with
        {
            Enabled = false,
        }));

        Assert.True(catalog.Current.IsCurrent);
        Assert.Empty(catalog.Current.LastKnownEntries);
        Assert.Equal(1, fetchCount);

        source.Publish(source.NewSession());
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.Equal("retained", Assert.Single(catalog.Current.LastKnownEntries.Values).Summary!.Name);
        Assert.Equal(2, fetchCount);
    }

    [Fact]
    public async Task Successful_intent_mutation_updates_the_current_catalog_without_refetching()
    {
        var source = new ScenarioSessionSource();
        var fetchCount = 0;
        using var catalog = CreateCatalog(source, (_, _) =>
        {
            Interlocked.Increment(ref fetchCount);
            return Task.FromResult(Catalog("layout"));
        });
        var session = source.NewSession();
        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        var entry = Assert.Single(catalog.Current.LastKnownEntries.Values) with { ReceiveIntent = false };

        Assert.True(catalog.CommitIntentMutation(session, entry));

        Assert.True(catalog.Current.IsCurrent);
        Assert.False(Assert.Single(catalog.Current.LastKnownEntries.Values).ReceiveIntent);
        Assert.Equal(1, fetchCount);
    }

    [Fact]
    public async Task Mutation_result_during_a_stale_catalog_is_known_until_the_next_callback()
    {
        var source = new ScenarioSessionSource();
        var holdRefresh = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCount = 0;
        using var catalog = CreateCatalog(source, (_, _) => Interlocked.Increment(ref fetchCount) == 1
            ? Task.FromResult(Catalog("layout"))
            : holdRefresh.Task);
        var session = source.NewSession();
        source.Publish(session);
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.True(catalog.Invalidate(session));
        await WaitUntilAsync(() => fetchCount == 2);
        var entry = Assert.Single(catalog.Current.LastKnownEntries.Values) with { ReceiveIntent = false };

        Assert.True(catalog.CommitIntentMutation(session, entry));
        Assert.True(catalog.Current.IsEntryKnown(entry.ActivationKey));

        catalog.RecordInvalidation();
        Assert.False(catalog.Current.IsEntryKnown(entry.ActivationKey));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_session_command_rejects_a_completion_after_session_replacement(bool returnsValue)
    {
        using var environment = new IntonerPublicationTestEnvironment();
        var session = environment.Connect();
        var invocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocationResult = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        environment.Hub.Handler = (_, _, _) =>
        {
            invocationStarted.TrySetResult();
            return invocationResult.Task;
        };
        Task command = returnsValue
            ? environment.Api.IntonerLayoutsGetCatalog()
            : environment.Api.RenewIntonerLayoutPersonalLeaseAsync(session, CancellationToken.None);

        await invocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Leave the old token uncanceled so this exercises the post-response session check.
        environment.Sessions.SetCurrent(null);
        invocationResult.SetResult(returnsValue ? Catalog("obsolete") : null);

        await Assert.ThrowsAsync<OperationCanceledException>(() => command);
    }

    [Fact]
    public void Catalog_snapshot_copies_server_metadata_and_freezes_its_collections()
    {
        var scope = IntonerLayoutCatalogScope.ForSession("wss://example.test", "user-a");
        var catalog = Catalog("Published layout") with
        {
            PersonalAudience = new(IntonerLayoutPersonalAudience.SelectedDirectPairs, ["User2", "User1"]),
        };
        var entry = Assert.Single(catalog.Entries);
        catalog = catalog with
        {
            OwnPersonalPublication = entry.Summary,
            OwnPersonalPublicationRevision = entry.PublicationRevision,
        };

        var snapshot = IntonerLayoutCatalogSnapshot.FromCatalog(scope, catalog);
        catalog.Entries.Clear();
        catalog.PersonalAudience.SelectedPairUIDs.Clear();

        Assert.Equal(scope, snapshot.Scope);
        Assert.True(snapshot.IsCurrent);
        Assert.Equal(entry, Assert.Single(snapshot.LastKnownEntries).Value);
        Assert.Equal(entry.Summary, snapshot.LastKnownOwnPersonalPublication);
        Assert.Equal(entry.PublicationRevision, snapshot.LastKnownOwnPersonalPublicationRevision);
        Assert.Equal(IntonerLayoutPersonalAudience.SelectedDirectPairs, snapshot.PersonalAudience.Audience);
        Assert.Equal(["User1", "User2"], snapshot.PersonalAudience.SelectedPairUIDs.ToArray());
    }

    [Fact]
    public void Catalog_snapshot_preserves_subscription_and_revision_without_a_current_summary()
    {
        var scope = IntonerLayoutCatalogScope.ForSession("wss://example.test", "user-a");
        var entry = new IntonerLayoutCatalogEntryDto(
            new(IntonerLayoutActivationKind.Pair, "publisher"), null, ReceiveIntent: true, PublicationRevision: 7);

        var snapshot = IntonerLayoutCatalogSnapshot.FromCatalog(scope, new(null, [entry], 9));

        Assert.True(snapshot.IsEntryKnown(entry.ActivationKey));
        Assert.Equal(entry, snapshot.LastKnownEntries[entry.ActivationKey]);
        Assert.Null(snapshot.LastKnownOwnPersonalPublication);
        Assert.Equal(9, snapshot.LastKnownOwnPersonalPublicationRevision);
        Assert.Equal(IntonerLayoutPersonalAudienceSnapshot.Default, snapshot.PersonalAudience);
    }

    [Fact]
    public void Connection_configuration_only_changes_catalog_scope_for_service_or_account_changes()
    {
        var oauth = new ConnectionConfigurationSignature(
            0,
            "wss://example.test",
            HttpTransportType.WebSockets,
            UseOAuth2: true,
            CredentialFingerprint: "token-a",
            Uid: "user-a",
            MisconfigReason: OAuthMisconfigReason.None);

        Assert.False(ApiController.ChangesIntonerCatalogIdentity(
            oauth,
            oauth with { CredentialFingerprint = "token-b", TransportType = HttpTransportType.LongPolling }));
        Assert.True(ApiController.ChangesIntonerCatalogIdentity(oauth, oauth with { Uid = "user-b" }));
        Assert.True(ApiController.ChangesIntonerCatalogIdentity(
            oauth,
            oauth with { ServiceUri = "wss://other.test" }));
    }

    [Fact]
    public async Task Targeted_invalidation_preserves_unrelated_entries_and_never_fetches_the_full_catalog()
    {
        var source = new ScenarioSessionSource();
        var a = Assert.Single(Catalog("a").Entries);
        var b = a with { ActivationKey = new(IntonerLayoutActivationKind.Pair, "other") };
        var response = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullFetches = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => { fullFetches++; return Task.FromResult(new IntonerLayoutCatalogDto(null, [a, b])); },
            fetchEntries: (_, keys, _) =>
            {
                Assert.Equal(a.ActivationKey, Assert.Single(keys));
                return response.Task;
            });
        source.Publish(source.NewSession());

        catalog.RecordInvalidation([a.ActivationKey]);

        Assert.False(catalog.Current.IsCurrent);
        Assert.False(catalog.Current.IsEntryKnown(a.ActivationKey));
        Assert.True(catalog.Current.IsEntryKnown(b.ActivationKey));
        Assert.Same(b, catalog.Current.LastKnownEntries[b.ActivationKey]);
        response.SetResult(new(null, [a with { Summary = a.Summary! with { Name = "updated" } }]));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Equal(1, fullFetches);
        Assert.Same(b, catalog.Current.LastKnownEntries[b.ActivationKey]);
    }

    [Fact]
    public async Task Unrelated_invalidation_during_a_targeted_query_does_not_discard_its_result()
    {
        var source = new ScenarioSessionSource();
        var a = Assert.Single(Catalog("a").Entries);
        var b = a with { ActivationKey = new(IntonerLayoutActivationKind.Pair, "other") };
        var first = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(new IntonerLayoutCatalogDto(null, [a, b])),
            fetchEntries: (_, keys, _) => Interlocked.Increment(ref requests) == 1 ? first.Task : second.Task);
        source.Publish(source.NewSession());

        catalog.RecordInvalidation([a.ActivationKey]);
        catalog.RecordInvalidation([b.ActivationKey]);
        first.SetResult(new(null, [a]));
        await WaitUntilAsync(() => requests == 2);

        Assert.True(catalog.Current.IsEntryKnown(a.ActivationKey));
        Assert.False(catalog.Current.IsEntryKnown(b.ActivationKey));
        second.SetResult(new(null, [b]));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
    }

    [Fact]
    public async Task Same_entry_changed_during_a_query_stays_unknown_until_its_followup()
    {
        var source = new ScenarioSessionSource();
        var entry = Assert.Single(Catalog("a").Entries);
        var first = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(Catalog("a")),
            fetchEntries: (_, _, _) => Interlocked.Increment(ref requests) == 1 ? first.Task : second.Task);
        source.Publish(source.NewSession());

        catalog.RecordInvalidation([entry.ActivationKey]);
        catalog.RecordInvalidation([entry.ActivationKey]);
        first.SetResult(Catalog("obsolete"));
        await WaitUntilAsync(() => requests == 2);
        Assert.False(catalog.Current.IsEntryKnown(entry.ActivationKey));
        Assert.Equal("a", catalog.Current.LastKnownEntries[entry.ActivationKey].Summary!.Name);
        second.SetResult(Catalog("fresh"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Equal("fresh", catalog.Current.LastKnownEntries[entry.ActivationKey].Summary!.Name);
    }

    [Fact]
    public async Task Full_refresh_merges_unrelated_results_without_overwriting_a_newer_intent_result()
    {
        var source = new ScenarioSessionSource();
        var response = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var catalog = CreateCatalog(source, (_, _) => response.Task);
        var session = source.NewSession();
        source.Publish(session);
        var entry = Assert.Single(Catalog("latest").Entries) with { ReceiveIntent = false };
        Assert.True(catalog.CommitIntentMutation(session, entry));

        response.SetResult(Catalog("older"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.Same(entry, catalog.Current.LastKnownEntries[entry.ActivationKey]);
    }

    [Fact]
    public async Task Invalidation_during_initial_catalog_fetch_only_requires_a_scoped_followup()
    {
        var source = new ScenarioSessionSource();
        var full = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var targeted = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = Assert.Single(Catalog("a").Entries);
        var fullFetches = 0;
        var targetedFetches = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => { fullFetches++; return full.Task; },
            fetchEntries: (_, _, _) => { targetedFetches++; return targeted.Task; });
        source.Publish(source.NewSession());
        catalog.RecordInvalidation([entry.ActivationKey]);

        full.SetResult(Catalog("old"));
        await WaitUntilAsync(() => targetedFetches == 1);
        Assert.True(catalog.Current.HasFullCatalog);
        Assert.False(catalog.Current.IsEntryKnown(entry.ActivationKey));
        targeted.SetResult(Catalog("new"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Equal(1, fullFetches);
    }

    [Fact]
    public async Task Targeted_absence_removes_the_entry_and_remains_authoritative()
    {
        var source = new ScenarioSessionSource();
        var entry = Assert.Single(Catalog("a").Entries);
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(Catalog("a")),
            fetchEntries: (_, _, _) => Task.FromResult(new IntonerLayoutCatalogDto(null,
                [new(entry.ActivationKey, null)])));
        source.Publish(source.NewSession());

        catalog.RecordInvalidation([entry.ActivationKey]);

        Assert.True(catalog.Current.IsCurrent);
        Assert.True(catalog.Current.IsEntryKnown(entry.ActivationKey));
        Assert.Empty(catalog.Current.LastKnownEntries);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Own_publication_refresh_updates_owner_metadata_without_creating_a_self_subscription()
    {
        var source = new ScenarioSessionSource();
        var entry = Assert.Single(Catalog("a").Entries);
        var ownKey = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "user-a");
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(Catalog("a")),
            fetchEntries: (_, _, _) => Task.FromResult(new IntonerLayoutCatalogDto(entry.Summary,
                [new(ownKey, entry.Summary, false, 1)], 1,
                new(IntonerLayoutPersonalAudience.AllPairs, []))));
        source.Publish(source.NewSession());

        catalog.RecordInvalidation([ownKey]);

        Assert.True(catalog.Current.IsCurrent);
        Assert.Same(entry.Summary, catalog.Current.LastKnownOwnPersonalPublication);
        Assert.Equal(IntonerLayoutPersonalAudience.AllPairs, catalog.Current.PersonalAudience.Audience);
        Assert.DoesNotContain(ownKey, catalog.Current.LastKnownEntries.Keys);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Entry_batches_are_bounded_and_duplicate_invalidations_are_coalesced()
    {
        var source = new ScenarioSessionSource();
        var first = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new List<IntonerLayoutActivationKeyDto[]>();
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(new IntonerLayoutCatalogDto(null, [])),
            fetchEntries: (_, keys, _) =>
            {
                batches.Add(keys.ToArray());
                return batches.Count == 1 ? first.Task : Task.FromResult(new IntonerLayoutCatalogDto(null,
                    keys.Select(key => new IntonerLayoutCatalogEntryDto(key, null)).ToList()));
            });
        source.Publish(source.NewSession());
        var keys = Enumerable.Range(0, 300).Select(i => new IntonerLayoutActivationKeyDto(
            IntonerLayoutActivationKind.Pair, $"uid{i}")).ToArray();
        catalog.RecordInvalidation([keys[0]]);
        catalog.RecordInvalidation(keys.Skip(1).Concat(keys.Skip(1)).ToArray());
        first.SetResult(new(null, [new(keys[0], null)]));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.All(batches, batch => Assert.InRange(batch.Length, 1, 128));
        Assert.Equal(300, batches.Sum(batch => batch.Length));
    }

    [Fact]
    public async Task Failed_targeted_refresh_retries_only_that_entry_and_preserves_other_knowledge()
    {
        var source = new ScenarioSessionSource();
        var entry = Assert.Single(Catalog("a").Entries);
        var other = entry with { ActivationKey = new(IntonerLayoutActivationKind.Pair, "other") };
        var time = new CatalogTimeProvider();
        var requests = 0;
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(new IntonerLayoutCatalogDto(null, [entry, other])),
            timeProvider: time,
            fetchEntries: (_, keys, _) =>
            {
                Assert.Equal(entry.ActivationKey, Assert.Single(keys));
                return ++requests == 1 ? Task.FromException<IntonerLayoutCatalogDto>(new IOException("offline"))
                    : Task.FromResult(Catalog("recovered"));
            });
        source.Publish(source.NewSession());
        catalog.RecordInvalidation([entry.ActivationKey]);
        await time.NextTimerAsync();

        Assert.True(catalog.Current.IsEntryKnown(other.ActivationKey));
        Assert.False(catalog.Current.IsEntryKnown(entry.ActivationKey));
        time.Advance(TimeSpan.FromSeconds(6));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Mutation_result_supersedes_an_older_targeted_response_without_a_refetch()
    {
        var source = new ScenarioSessionSource();
        var response = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = Assert.Single(Catalog("a").Entries);
        var session = source.NewSession();
        var requests = 0;
        var otherKey = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "other");
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(Catalog("a")),
            fetchEntries: (_, keys, _) =>
            {
                if (keys.Contains(otherKey))
                    return Task.FromResult(new IntonerLayoutCatalogDto(null, [new(otherKey, null)]));
                requests++;
                return response.Task;
            });
        source.Publish(session);
        catalog.RecordInvalidation([entry.ActivationKey]);
        var confirmed = entry with { ReceiveIntent = false };
        Assert.True(catalog.CommitIntentMutation(session, confirmed));
        catalog.RecordInvalidation([otherKey]);
        response.SetResult(Catalog("obsolete"));
        Assert.True(catalog.Current.IsEntryKnown(entry.ActivationKey));
        // Waiting for a current catalog also waits for the other entry's queued query.
        // By then, the earlier response has been processed and we can check the result.
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Same(confirmed, catalog.Current.LastKnownEntries[entry.ActivationKey]);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task Superseded_targeted_failure_does_not_back_off_before_unrelated_work()
    {
        var source = new ScenarioSessionSource();
        var failure = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = Assert.Single(Catalog("a").Entries);
        var otherKey = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "other");
        var time = new CatalogTimeProvider();
        var session = source.NewSession();
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(Catalog("a")),
            timeProvider: time,
            fetchEntries: (_, keys, _) => keys.Contains(otherKey)
                ? Task.FromResult(new IntonerLayoutCatalogDto(null, [new(otherKey, null)])) : failure.Task);
        source.Publish(session);
        catalog.RecordInvalidation([entry.ActivationKey]);
        Assert.True(catalog.CommitIntentMutation(session, entry with { ReceiveIntent = false }));
        catalog.RecordInvalidation([otherKey]);

        failure.SetException(new IOException("obsolete"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.False(time.Timers.Reader.TryRead(out _));
        Assert.True(catalog.Current.IsEntryKnown(otherKey));
    }

    [Fact]
    public async Task Newer_audience_response_survives_an_older_own_publication_refresh()
    {
        var source = new ScenarioSessionSource();
        var response = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = source.NewSession();
        var ownKey = new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "user-a");
        using var catalog = CreateCatalog(
            source,
            (_, _) => Task.FromResult(Catalog("a")), fetchEntries: (_, _, _) => response.Task);
        source.Publish(session);
        catalog.RecordInvalidation([ownKey]);
        Assert.True(catalog.CommitPersonalAudienceMutation(session,
            new(IntonerLayoutPersonalAudience.AllPairs, [])));
        response.SetResult(new(null, [new(ownKey, null)], 0,
            new(IntonerLayoutPersonalAudience.DirectPairs, [])));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);

        Assert.Equal(IntonerLayoutPersonalAudience.AllPairs, catalog.Current.PersonalAudience.Audience);
    }

    [Fact]
    public async Task Broad_invalidation_during_a_targeted_read_does_not_restore_its_old_knowledge()
    {
        var source = new ScenarioSessionSource();
        var full = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var targeted = new TaskCompletionSource<IntonerLayoutCatalogDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullRequests = 0;
        var entry = Assert.Single(Catalog("a").Entries);
        using var catalog = CreateCatalog(
            source,
            (_, _) => ++fullRequests == 1 ? Task.FromResult(Catalog("a")) : full.Task,
            fetchEntries: (_, _, _) => targeted.Task);
        source.Publish(source.NewSession());
        catalog.RecordInvalidation([entry.ActivationKey]);
        catalog.RecordInvalidation();
        targeted.SetResult(Catalog("obsolete"));
        await WaitUntilAsync(() => fullRequests == 2);

        Assert.False(catalog.Current.IsEntryKnown(entry.ActivationKey));
        full.SetResult(Catalog("fresh"));
        await WaitUntilAsync(() => catalog.Current.IsCurrent);
        Assert.Equal("fresh", catalog.Current.LastKnownEntries[entry.ActivationKey].Summary!.Name);
    }

    private static IntonerLayoutCatalogService CreateCatalog(
        ScenarioSessionSource source,
        Func<ApiConnectionSession, CancellationToken, Task<IntonerLayoutCatalogDto>> fetch,
        TimeProvider? timeProvider = null,
        Func<ApiConnectionSession, IReadOnlyList<IntonerLayoutActivationKeyDto>, CancellationToken,
            Task<IntonerLayoutCatalogDto>>? fetchEntries = null)
    {
        source.FetchCatalog = fetch;
        source.FetchEntries = fetchEntries;
        return new(NullLogger<IntonerLayoutCatalogService>.Instance, source, timeProvider);
    }

    private static IntonerLayoutCapabilitiesDto EnabledCapabilities()
        => new()
        {
            Supported = true,
            Enabled = true,
        };

    private static IntonerLayoutCatalogDto Catalog(string name)
    {
        var layoutRef = new IntonerLayoutRefDto(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            1,
            SnapshotFormatVersion: 1,
            new string('a', IntonerLayoutRefDto.Sha256HexLength));
        var summary = new IntonerLayoutSummaryDto(
            layoutRef,
            name,
            null,
            1,
            1,
            1,
            0,
            DateTimeOffset.UnixEpoch,
            IntonerLayoutPublicationAvailability.Available);
        return new IntonerLayoutCatalogDto(
            null,
            [new IntonerLayoutCatalogEntryDto(
                new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Pair, "publisher"),
                summary,
                true,
                PublicationRevision: layoutRef.PublicationRevision)]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class ScenarioSessionSource : IApiConnectionSessionSource
    {
        internal Func<ApiConnectionSession, CancellationToken, Task<IntonerLayoutCatalogDto>>? FetchCatalog;
        internal Func<ApiConnectionSession, IReadOnlyList<IntonerLayoutActivationKeyDto>, CancellationToken,
            Task<IntonerLayoutCatalogDto>>? FetchEntries;
        private readonly List<Action<ApiConnectionSession?>> _subscribers = [];
        private ApiConnectionSession? _current;

        public void Subscribe(Action<ApiConnectionSession?> subscriber)
        {
            _subscribers.Add(subscriber);
            subscriber(_current);
        }

        public void Unsubscribe(Action<ApiConnectionSession?> subscriber)
            => _subscribers.Remove(subscriber);

        internal void Publish(ApiConnectionSession? session)
        {
            _current = session;
            foreach (var subscriber in _subscribers.ToArray())
                subscriber(session);
        }

        internal ApiConnectionSession NewSession(string serviceUri = "wss://example.test", string uid = "user-a",
            IntonerLayoutCapabilitiesDto? capabilities = null)
        {
            var hub = new TestHubConnection();
            var session = hub.CreateSession(serviceUri, uid, capabilities);
            hub.Handler = async (method, args, token) => method switch
            {
                nameof(ILightlessHub.IntonerLayoutsGetCatalog) => await FetchCatalog!(session, token),
                nameof(ILightlessHub.IntonerLayoutsGetCatalogEntries) => await FetchEntries!(session,
                    (IReadOnlyList<IntonerLayoutActivationKeyDto>)args[0]!, token),
                _ => throw new InvalidOperationException($"Unexpected hub invocation: {method}"),
            };
            return session;
        }
    }

    private sealed class CatalogTimeProvider : FakeTimeProvider
    {
        internal Channel<TimeSpan> Timers { get; } = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Timers.Writer.TryWrite(dueTime);
            return timer;
        }

        internal async Task<TimeSpan> NextTimerAsync()
            => await Timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }
}
