using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.User;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using LocalFileReplacementData = LightlessSync.PlayerData.Data.LocalFileReplacementData;

namespace LightlessSync.Tests
{
    public sealed class PairOutboundDistributionCoordinatorScenarioTests
    {
        [Fact]
        public async Task Three_recipients_receive_each_consecutive_delta_and_repetition_is_a_no_op()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);

            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForAttemptCountAsync(1);
            harness.CommitPetNames("Gamma");
            await harness.Transport.WaitForAttemptCountAsync(2);

            var noOpBarrier = harness.Recipients.CaptureCount + 1;
            harness.CommitPetNames("Gamma");
            harness.Coordinator.RecipientsChanged();
            await harness.Recipients.WaitForCaptureCountAsync(noOpBarrier);

            Assert.Collection(harness.Transport.SuccessfulSends,
                beta => AssertVisualDelta(beta, "Beta", Harness.Alice, Harness.Bob, Harness.Carol),
                gamma => AssertVisualDelta(gamma, "Gamma", Harness.Alice, Harness.Bob, Harness.Carol));
        }

        [Fact]
        public async Task Recipient_departure_during_send_discards_assertion_and_return_gets_full()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            harness.Transport.PauseNextSend();
            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForPauseAsync();

            var departureCapture = harness.Recipients.CaptureCount + 1;
            harness.SetRecipients([Harness.Alice, Harness.Carol]);
            harness.Coordinator.RecipientsChanged();
            harness.Transport.Resume();
            await harness.Transport.WaitForAttemptCountAsync(1);
            await harness.Recipients.WaitForCaptureCountAsync(departureCapture);

            harness.Transport.Clear();
            harness.SetRecipients([Harness.Alice, Harness.Bob, Harness.Carol]);
            harness.Coordinator.RecipientsChanged();
            await harness.Transport.WaitForAttemptAsync(attempt =>
                attempt.Route == "full" && attempt.Succeeded && RecipientUids(attempt).SequenceEqual(["bob"]));

            var assertion = Assert.Single(harness.Transport.SuccessfulSends);
            Assert.Equal("full", assertion.Route);
            Assert.Equal("bob", Assert.Single(assertion.Recipients).UID);
            Assert.Equal("Beta", Assert.IsType<CharacterData>(assertion.Payload).PetNamesData);
        }

        [Fact]
        public async Task Full_reassert_queued_during_an_older_send_survives_its_completion()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            harness.Transport.PauseNextSend();
            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForPauseAsync();

            harness.Coordinator.Reassert("bob", "test reassert during send");
            harness.Transport.Resume();
            await harness.Transport.WaitForAttemptCountAsync(2);

            Assert.Collection(harness.Transport.SuccessfulSends,
                first => AssertVisualDelta(first, "Beta", Harness.Alice, Harness.Bob, Harness.Carol), second =>
                {
                    Assert.Equal("full", second.Route);
                    Assert.Equal("bob", Assert.Single(second.Recipients).UID);
                });
        }

        [Fact]
        public async Task Recipient_refresh_coalesces_duplicates_without_losing_a_change_during_capture()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            harness.Recipients.ResetCaptureCount();
            harness.Recipients.AfterNextCapture(() =>
            {
                harness.SetRecipients([]);
                for (var notification = 0; notification < 100; notification++)
                {
                    harness.Coordinator.RecipientsChanged();
                }
            });

            harness.Coordinator.RecipientsChanged();
            await harness.Recipients.WaitForCaptureCountAsync(2);

            Assert.Equal(2, harness.Recipients.CaptureCount);

            var observationBarrier = harness.Recipients.CaptureCount + 1;
            harness.CommitPetNames("Beta");
            harness.Coordinator.RecipientsChanged();
            await harness.Recipients.WaitForCaptureCountAsync(observationBarrier);
            Assert.Empty(harness.Transport.Attempts);
        }

        [Fact]
        public async Task Replacing_the_exact_session_cancels_old_send_and_new_session_asserts_full()
        {
            await using var harness = await Harness.CreateAsync();
            var oldSession = harness.Sessions.CurrentSession!;
            harness.Transport.PauseNextSend();
            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForPauseAsync();

            var replacement = Harness.CreateSession("replacement");
            harness.Sessions.Replace(replacement);
            await harness.Transport.WaitForAttemptAsync(attempt =>
                ReferenceEquals(attempt.Session, replacement) && attempt.Route == "full" && attempt.Succeeded);

            var sent = harness.Transport.SuccessfulSends;
            var replacementAssertion = Assert.Single(sent, attempt => ReferenceEquals(attempt.Session, replacement));
            Assert.Equal("full", replacementAssertion.Route);
            Assert.Equal("Beta", Assert.IsType<CharacterData>(replacementAssertion.Payload).PetNamesData);
            Assert.DoesNotContain(sent, attempt => ReferenceEquals(attempt.Session, replacement) && attempt.Route != "full");
            Assert.All(sent.Where(attempt => !ReferenceEquals(attempt.Session, replacement)),
                attempt => Assert.Same(oldSession, attempt.Session));
        }

        [Fact]
        public async Task Accepted_completion_from_a_retired_session_cannot_mark_the_replacement_asserted()
        {
            await using var harness = await Harness.CreateAsync();
            var oldSession = harness.Sessions.CurrentSession!;
            harness.Transport.PauseNextSendIgnoringCancellation();
            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForPauseAsync();

            var replacement = Harness.CreateSession("replacement-after-stale-success");
            harness.Sessions.Replace(replacement);
            harness.Transport.Resume();
            await harness.Transport.WaitForAttemptCountAsync(2);

            Assert.Collection(harness.Transport.SuccessfulSends, staleAccepted =>
            {
                Assert.Same(oldSession, staleAccepted.Session);
                Assert.Equal("visual", staleAccepted.Route);
            }, replacementAssertion =>
            {
                Assert.Same(replacement, replacementAssertion.Session);
                Assert.Equal("full", replacementAssertion.Route);
                Assert.Equal("Beta", Assert.IsType<CharacterData>(replacementAssertion.Payload).PetNamesData);
            });
        }

        [Fact]
        public async Task Successful_preparation_remains_reusable_after_session_replacement()
        {
            await using var harness = await Harness.CreateAsync();
            var oldSession = harness.Sessions.CurrentSession!;
            harness.Transport.PauseNextPreparationIgnoringCancellation();
            harness.CommitMods();
            await harness.Transport.WaitForPauseAsync();

            var replacement = Harness.CreateSession("replacement-during-preparation");
            harness.Sessions.Replace(replacement);
            harness.Transport.Resume();
            await harness.Transport.WaitForAttemptCountAsync(1);

            // Prepared data can be reused across connections. Replacing the connection
            // clears the record of successful sends, but does not prepare the same data again.
            Assert.Same(oldSession, Assert.Single(harness.Transport.PreparationSessions));
            var assertion = Assert.Single(harness.Transport.SuccessfulSends);
            Assert.Same(replacement, assertion.Session);
            Assert.Equal("full", assertion.Route);
            Assert.Single(Assert.IsType<CharacterData>(assertion.Payload).FileReplacements[ObjectKind.Player]);
        }

        [Fact]
        public async Task Desired_change_during_preparation_is_applied_before_any_send()
        {
            await using var harness = await Harness.CreateAsync();
            harness.Transport.PauseNextPreparation();
            harness.CommitMods();
            await harness.Transport.WaitForPauseAsync();

            harness.CommitPetNames("latest", retainCurrentFiles: true);
            harness.Transport.Resume();
            await harness.Transport.WaitForAttemptCountAsync(1);

            var sent = Assert.Single(harness.Transport.SuccessfulSends);
            Assert.Equal("full", sent.Route);
            var payload = Assert.IsType<CharacterData>(sent.Payload);
            Assert.Equal("latest", payload.PetNamesData);
            Assert.Single(payload.FileReplacements[ObjectKind.Player]);
        }

        [Fact]
        public async Task Failed_required_mod_preparation_is_retried_before_any_assertion_advances()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            harness.Transport.FailNextPreparationWithException();

            harness.CommitMods();
            await harness.Transport.WaitForPreparationCountAsync(1);
            Assert.Empty(harness.Transport.Attempts);

            await harness.Transport.WaitForPreparationCountAsync(2);
            await harness.Transport.WaitForSuccessfulRecipientsAsync(Harness.Alice, Harness.Bob, Harness.Carol);

            Assert.Equal(2, harness.Transport.PreparedModInputs.Count);
            var attemptedHashes = harness.Transport.PreparedModInputs
                .Select(input => Assert.Single(input.FileReplacements[ObjectKind.Player]).Hash)
                .ToArray();
            Assert.Equal([new string('A', 64), new string('A', 64)], attemptedHashes);
            Assert.All(harness.Transport.SuccessfulSends, static sent => Assert.Equal("mods", sent.Route));
            Assert.Equal(["alice", "bob", "carol"],
                harness.Transport.SuccessfulSends.SelectMany(RecipientUids).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task No_recipients_skips_resource_preparation_but_retains_latest_desired_for_return()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            var emptyCapture = harness.Recipients.CaptureCount + 1;
            harness.SetRecipients([]);
            harness.Coordinator.RecipientsChanged();
            await harness.Recipients.WaitForCaptureCountAsync(emptyCapture);
            harness.Transport.Clear();

            harness.CommitMods();
            var observationBarrier = harness.Recipients.CaptureCount + 1;
            harness.Coordinator.RecipientsChanged();
            await harness.Recipients.WaitForCaptureCountAsync(observationBarrier);

            Assert.Empty(harness.Transport.PreparedModInputs);
            Assert.Empty(harness.Transport.Attempts);

            harness.SetRecipients([Harness.Alice, Harness.Bob, Harness.Carol]);
            harness.Coordinator.RecipientsChanged();
            await harness.Transport.WaitForPreparationCountAsync(1);
            await harness.Transport.WaitForAttemptCountAsync(1);

            var assertion = Assert.Single(harness.Transport.SuccessfulSends);
            Assert.Equal("full", assertion.Route);
            AssertRecipientSet(assertion, Harness.Alice, Harness.Bob, Harness.Carol);
            var payload = Assert.IsType<CharacterData>(assertion.Payload);
            Assert.Equal("Alpha", payload.PetNamesData);
            Assert.Single(payload.FileReplacements[ObjectKind.Player]);
        }

        [Fact]
        public async Task Unavailable_delta_route_reopens_as_a_full_assertion()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            harness.Transport.RejectVisual = true;

            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForAttemptCountAsync(2);

            Assert.Collection(harness.Transport.Attempts, visual =>
            {
                Assert.Equal("visual", visual.Route);
                Assert.False(visual.Succeeded);
                AssertRecipientSet(visual, Harness.Alice, Harness.Bob, Harness.Carol);
            }, full =>
            {
                Assert.Equal("full", full.Route);
                Assert.True(full.Succeeded);
                AssertRecipientSet(full, Harness.Alice, Harness.Bob, Harness.Carol);
            });
        }

        [Fact]
        public async Task Failed_transport_retry_uses_the_latest_desired_for_all_recipients_despite_other_wakeups()
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);
            harness.Transport.FailNextVisualWithException();

            harness.CommitPetNames("Beta");
            await harness.Transport.WaitForAttemptAsync();

            harness.CommitPetNames("Gamma");
            var captureTarget = harness.Recipients.CaptureCount + 1;
            for (var notification = 0; notification < 100; notification++)
            {
                harness.Coordinator.RecipientsChanged();
            }

            await harness.Recipients.WaitForCaptureCountAsync(captureTarget);
            await harness.Transport.WaitForAttemptCountAsync(2);

            Assert.Collection(harness.Transport.Attempts, failed =>
            {
                Assert.Equal("visual", failed.Route);
                Assert.False(failed.Succeeded);
                AssertRecipientSet(failed, Harness.Alice, Harness.Bob, Harness.Carol);
            }, retried =>
            {
                Assert.Equal("visual", retried.Route);
                Assert.True(retried.Succeeded);
                AssertRecipientSet(retried, Harness.Alice, Harness.Bob, Harness.Carol);
                Assert.Equal("Gamma", Assert.Single(Assert.IsType<PairVisualDeltaDto>(retried.Payload).Entries).Data);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Reassertion_is_durable_on_either_side_of_a_recipient_scan(bool refreshFirst)
        {
            await using var harness = await Harness.CreateAsync(Harness.Alice, Harness.Bob, Harness.Carol);

            if (refreshFirst)
            {
                harness.Coordinator.RecipientsChanged();
                harness.Coordinator.Reassert("bob", "test reassert after refresh");
            }
            else
            {
                harness.Coordinator.Reassert("bob", "test reassert before refresh");
                harness.Coordinator.RecipientsChanged();
            }

            await harness.Transport.WaitForAttemptCountAsync(1);

            var assertion = Assert.Single(harness.Transport.SuccessfulSends);
            Assert.Equal("full", assertion.Route);
            Assert.Equal("bob", Assert.Single(assertion.Recipients).UID);
        }

        [Fact]
        public async Task Local_recapture_sends_only_the_actual_projection_difference()
        {
            await using var harness = await Harness.CreateAsync();

            harness.CommitPetNames("Beta", true);
            await harness.Transport.WaitForAttemptCountAsync(1);

            var changed = Assert.Single(harness.Transport.SuccessfulSends);
            Assert.Equal("visual", changed.Route);

            harness.Transport.Clear();
            var observationBarrier = harness.Recipients.CaptureCount + 1;
            harness.CommitPetNames("Beta", true);
            harness.Coordinator.RecipientsChanged();
            await harness.Recipients.WaitForCaptureCountAsync(observationBarrier);

            Assert.Empty(harness.Transport.Attempts);
        }

        private static void AssertVisualDelta(SendAttempt attempt, string expectedValue, params UserData[] recipients)
        {
            Assert.Equal("visual", attempt.Route);
            Assert.True(attempt.Succeeded);
            AssertRecipientSet(attempt, recipients);
            Assert.Equal(expectedValue, Assert.Single(Assert.IsType<PairVisualDeltaDto>(attempt.Payload).Entries).Data);
        }

        private static void AssertRecipientSet(SendAttempt attempt, params UserData[] recipients)
        {
            Assert.Equal(recipients.Select(static recipient => recipient.UID).Order(StringComparer.Ordinal),
                RecipientUids(attempt).Order(StringComparer.Ordinal));
        }

        private static IEnumerable<string> RecipientUids(SendAttempt attempt)
        {
            return attempt.Recipients.Select(static recipient => recipient.UID);
        }

        private sealed class Harness : IAsyncDisposable
        {
            private static readonly Lazy<IServiceProvider> Services = new(static () =>
            {
                var services = new ServiceCollection();
                services.AddTestSyncIntegrations();
                return services.BuildServiceProvider(true);
            });

            public static readonly UserData Alice = new("alice", "Alice");
            public static readonly UserData Bob = new("bob", "Bob");
            public static readonly UserData Carol = new("carol", "Carol");

            private readonly CharacterSyncAlgebra _algebra;
            private readonly LocalCharacterDataSnapshotStore _store;
            private readonly LightlessConfigService _configuration;
            private readonly LightlessMediator _mediator;
            private CharacterSyncSnapshot _desired;

            private Harness(IReadOnlyList<UserData> initialRecipients)
            {
                _algebra = Services.Value.GetRequiredService<CharacterSyncAlgebra>();
                _store = new LocalCharacterDataSnapshotStore(_algebra);
                _desired = CharacterSyncAlgebra.Empty;
                _configuration = new LightlessConfigService(
                    Path.Combine(Path.GetTempPath(), $"lightless-outbound-actor-{Guid.NewGuid():N}"));
                _mediator = new LightlessMediator(NullLogger<LightlessMediator>.Instance,
                    new PerformanceCollectorService(NullLogger<PerformanceCollectorService>.Instance, _configuration),
                    _configuration);
                Recipients = new FakeRecipientSource(initialRecipients.Select(static user =>
                    new PairOutboundRecipientState(user, true)));
                Sessions = new FakeSessionSource(CreateSession("initial"));
                Transport = new FakeTransport();
                Coordinator = new PairOutboundDistributionCoordinator(
                    NullLogger<PairOutboundDistributionCoordinator>.Instance, Transport, _store, _algebra, _mediator,
                    new PairOutboundDispatchRules(_algebra), Recipients, Sessions, new ShutdownParticipants());
            }

            public PairOutboundDistributionCoordinator Coordinator { get; }
            public FakeTransport Transport { get; }
            public FakeRecipientSource Recipients { get; }
            public FakeSessionSource Sessions { get; }

            public static async Task<Harness> CreateAsync(params UserData[] recipients)
            {
                var harness = new Harness(recipients.Length == 0 ? [Alice] : recipients);
                harness.CommitPetNames("Alpha", true);
                await harness.Transport.WaitForAttemptCountAsync(1);
                var baseline = Assert.Single(harness.Transport.SuccessfulSends);
                Assert.Equal("full", baseline.Route);
                AssertRecipientSet(baseline, recipients.Length == 0 ? [Alice] : recipients);
                harness.Transport.Clear();
                return harness;
            }

            public void SetRecipients(IEnumerable<UserData> users)
            {
                Recipients.Set(users.Select(static user => new PairOutboundRecipientState(user, true)));
            }

            public void CommitPetNames(string value, bool fullRefresh = false, bool retainCurrentFiles = false)
            {
                var source = retainCurrentFiles ? _desired : CharacterSyncAlgebra.Empty;
                var update = _algebra.ImportVisualPatch(new PairVisualDeltaDto([
                    new PairVisualDeltaEntryDto(ObjectKind.Player, PairChangeType.PetNames, value)
                ]));
                _desired = _algebra.ApplyPatch(source, update).Snapshot;
                Commit(fullRefresh ? [ObjectKind.Player] : null);
            }

            public void CommitMods()
            {
                var mod = new PairModDeltaDto
                {
                    FileReplacements = new Dictionary<ObjectKind, List<FileReplacementData>>
                    {
                        [ObjectKind.Player] =
                        [
                            new FileReplacementData
                            {
                                Hash = new string('A', 64), GamePaths = ["chara/equipment/e0001/model.mdl"]
                            }
                        ]
                    }
                };
                _desired = _algebra.ApplyDelta(_desired, new PairVisualDeltaDto(), mod).Snapshot;
                Commit();
            }

            public async ValueTask DisposeAsync()
            {
                await Coordinator.ShutdownAsync();
                Sessions.Dispose();
                _configuration.Dispose();
            }

            private void Commit(IReadOnlyCollection<ObjectKind>? fullRefresh = null)
            {
                _store.CommitObserved(_desired, new Dictionary<ObjectKind, List<LocalFileReplacementData>>(), fullRefresh);
            }

            public static ApiConnectionSession CreateSession(string name)
            {
                var serviceUri = $"http://localhost/{name}";
                var hub = new HubConnectionBuilder().WithUrl(serviceUri).Build();
                var server = new ServerStorage { ServerUri = serviceUri };
                var identifier = new JwtIdentifier(serviceUri, "character", string.Empty, "secret", UseOAuth2: false);
                return new ApiConnectionSession(
                    hub,
                    serviceUri,
                    new ConnectionDto(new UserData("self", "Self")),
                    server,
                    identifier);
            }
        }

        private sealed class FakeRecipientSource(IEnumerable<PairOutboundRecipientState> initial)
            : IPairOutboundRecipientSource
        {
            private readonly Lock _gate = new();
            private readonly SemaphoreSlim _captureSignal = new(0);
            private List<PairOutboundRecipientState> _current = [.. initial];
            private Action? _afterNextCapture;
            private int _captureCount;

            public int CaptureCount => Volatile.Read(ref _captureCount);

            public void CollectVisibleOutboundRecipients(Dictionary<string, PairOutboundRecipientState> destination)
            {
                List<PairOutboundRecipientState> captured;
                lock (_gate)
                {
                    captured = [.. _current];
                }

                Interlocked.Increment(ref _captureCount);
                _captureSignal.Release();
                Interlocked.Exchange(ref _afterNextCapture, null)?.Invoke();
                foreach (var recipient in captured)
                {
                    destination[recipient.User.UID] = recipient;
                }
            }

            public void AfterNextCapture(Action action)
            {
                Interlocked.Exchange(ref _afterNextCapture, action);
            }

            public void ResetCaptureCount()
            {
                Interlocked.Exchange(ref _captureCount, 0);
                while (_captureSignal.Wait(0)) { }
            }

            public async Task WaitForCaptureCountAsync(int expected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (CaptureCount < expected)
                {
                    await _captureSignal.WaitAsync(timeout.Token);
                }
            }

            public void Set(IEnumerable<PairOutboundRecipientState> recipients)
            {
                lock (_gate)
                {
                    _current = [.. recipients];
                }
            }
        }

        private sealed class FakeSessionSource(ApiConnectionSession initial) : IApiConnectionSessionSource, IDisposable
        {
            private readonly Lock _gate = new();
            private readonly List<Action<ApiConnectionSession?>> _subscribers = [];
            public ApiConnectionSession? CurrentSession { get; private set; } = initial;

            public void Subscribe(Action<ApiConnectionSession?> subscriber)
            {
                lock (_gate)
                {
                    _subscribers.Add(subscriber);
                    subscriber(CurrentSession);
                }
            }

            public void Unsubscribe(Action<ApiConnectionSession?> subscriber)
            {
                lock (_gate)
                {
                    _subscribers.Remove(subscriber);
                }
            }

            public void Replace(ApiConnectionSession replacement)
            {
                Action<ApiConnectionSession?>[] subscribers;
                lock (_gate)
                {
                    CurrentSession?.End();
                    CurrentSession = replacement;
                    subscribers = [.. _subscribers];
                }

                foreach (var subscriber in subscribers)
                {
                    subscriber(replacement);
                }
            }

            public void Dispose()
            {
                CurrentSession?.End();
                CurrentSession = null;
            }
        }

        private sealed record SendAttempt(
            string Route,
            ApiConnectionSession Session,
            IReadOnlyList<UserData> Recipients,
            object Payload,
            bool Succeeded);

        private sealed class FakeTransport : IPairOutboundTransport
        {
            private readonly Lock _gate = new();
            private readonly List<SendAttempt> _attempts = [];
            private readonly List<ApiConnectionSession> _preparationSessions = [];
            private readonly List<PairModDeltaDto> _preparedModInputs = [];
            private readonly SemaphoreSlim _attemptSignal = new(0);
            private readonly SemaphoreSlim _preparationSignal = new(0);
            private TaskCompletionSource _pauseReached = NewSignal();
            private TaskCompletionSource _resume = NewSignal();
            private TaskCompletionSource _attemptRecorded = NewSignal();
            private int _failPreparationWithException;
            private int _ignoreCancellationForPausedPreparation;
            private int _ignoreCancellationForPausedSend;
            private int _pausePreparation;
            private int _pauseSend;
            private int _failVisualWithException;

            public bool RejectVisual { get; set; }

            public IReadOnlyList<SendAttempt> Attempts
            {
                get
                {
                    lock (_gate)
                    {
                        return [.. _attempts];
                    }
                }
            }

            public IReadOnlyList<SendAttempt> SuccessfulSends =>
                Attempts.Where(static attempt => attempt.Succeeded).ToArray();

            public IReadOnlyList<ApiConnectionSession> PreparationSessions
            {
                get
                {
                    lock (_gate)
                    {
                        return [.. _preparationSessions];
                    }
                }
            }

            public IReadOnlyList<PairModDeltaDto> PreparedModInputs
            {
                get
                {
                    lock (_gate)
                    {
                        return [.. _preparedModInputs];
                    }
                }
            }

            public void PauseNextPreparation()
            {
                Interlocked.Exchange(ref _pausePreparation, 1);
            }

            public void PauseNextPreparationIgnoringCancellation()
            {
                Interlocked.Exchange(ref _ignoreCancellationForPausedPreparation, 1);
                PauseNextPreparation();
            }

            public void PauseNextSend()
            {
                Interlocked.Exchange(ref _pauseSend, 1);
            }

            public void PauseNextSendIgnoringCancellation()
            {
                Interlocked.Exchange(ref _ignoreCancellationForPausedSend, 1);
                PauseNextSend();
            }

            public Task WaitForPauseAsync()
            {
                return _pauseReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            public Task WaitForAttemptAsync()
            {
                return _attemptRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            public async Task WaitForAttemptAsync(Func<SendAttempt, bool> predicate)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!Attempts.Any(predicate))
                {
                    await _attemptSignal.WaitAsync(timeout.Token);
                }
            }

            public async Task WaitForAttemptCountAsync(int expected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (Attempts.Count < expected)
                {
                    await _attemptSignal.WaitAsync(timeout.Token);
                }
            }

            public async Task WaitForPreparationCountAsync(int expected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (PreparationSessions.Count < expected)
                {
                    await _preparationSignal.WaitAsync(timeout.Token);
                }
            }

            public async Task WaitForSuccessfulRecipientsAsync(params UserData[] recipients)
            {
                var expected = recipients.Select(static recipient => recipient.UID).ToHashSet(StringComparer.Ordinal);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!expected.IsSubsetOf(SuccessfulSends.SelectMany(RecipientUids)))
                {
                    await _attemptSignal.WaitAsync(timeout.Token);
                }
            }

            public void Resume()
            {
                _resume.TrySetResult();
            }

            public void FailNextVisualWithException()
            {
                Interlocked.Exchange(ref _failVisualWithException, 1);
            }

            public void FailNextPreparationWithException()
            {
                Interlocked.Exchange(ref _failPreparationWithException, 1);
            }

            public ValueTask<PulsarPreparationResult> PreparePulsarAsync(ApiConnectionSession session, PulsarData? data,
                IReadOnlyList<UserData> recipients, CancellationToken cancellationToken)
            {
                return new ValueTask<PulsarPreparationResult>(new PulsarPreparationResult(data));
            }

            public async Task<PairModDeltaDto> PrepareModsAsync(ApiConnectionSession session, PairModDeltaDto data,
                List<UserData> recipients, CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    _preparationSessions.Add(session);
                    _preparedModInputs.Add(data);
                }

                _preparationSignal.Release();
                if (Interlocked.Exchange(ref _pausePreparation, 0) != 0)
                {
                    var pauseToken = Interlocked.Exchange(ref _ignoreCancellationForPausedPreparation, 0) != 0
                        ? CancellationToken.None
                        : cancellationToken;
                    await PauseAsync(pauseToken);
                }

                if (Interlocked.Exchange(ref _failPreparationWithException, 0) != 0)
                {
                    throw new InvalidOperationException("Synthetic required mod preparation failure");
                }

                return data;
            }

            public async Task<bool> SendFullAsync(ApiConnectionSession session, CharacterData data,
                List<UserData> recipients, CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref _pauseSend, 0) != 0)
                {
                    await PauseSendAsync(cancellationToken);
                }

                return Record("full", session, recipients, data, true);
            }

            public async Task<bool> SendVisualBatchAsync(ApiConnectionSession session,
                PairOutboundDto<PairVisualDeltaDto> payload, CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref _pauseSend, 0) != 0)
                {
                    await PauseSendAsync(cancellationToken);
                }

                if (Interlocked.Exchange(ref _failVisualWithException, 0) != 0)
                {
                    Record("visual", session, payload.Recipients, payload.Payload, false);
                    throw new InvalidOperationException("Synthetic visual transport failure");
                }

                return Record("visual", session, payload.Recipients, payload.Payload, !RejectVisual);
            }

            public async Task<bool> SendModsAsync(ApiConnectionSession session, UserModDataMessageDto payload,
                CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref _pauseSend, 0) != 0)
                {
                    await PauseSendAsync(cancellationToken);
                }

                return Record("mods", session, payload.Recipients, payload, true);
            }

            public void Clear()
            {
                lock (_gate)
                {
                    _attempts.Clear();
                    _preparationSessions.Clear();
                    _preparedModInputs.Clear();
                }

                while (_attemptSignal.Wait(0)) { }

                while (_preparationSignal.Wait(0)) { }

                _pauseReached = NewSignal();
                _resume = NewSignal();
                _attemptRecorded = NewSignal();
                Interlocked.Exchange(ref _pausePreparation, 0);
                Interlocked.Exchange(ref _pauseSend, 0);
                Interlocked.Exchange(ref _ignoreCancellationForPausedPreparation, 0);
                Interlocked.Exchange(ref _ignoreCancellationForPausedSend, 0);
                Interlocked.Exchange(ref _failPreparationWithException, 0);
                Interlocked.Exchange(ref _failVisualWithException, 0);
            }

            private Task PauseSendAsync(CancellationToken cancellationToken)
            {
                return Interlocked.Exchange(ref _ignoreCancellationForPausedSend, 0) != 0
                    ? PauseAsync(CancellationToken.None)
                    : PauseAsync(cancellationToken);
            }

            private async Task PauseAsync(CancellationToken cancellationToken)
            {
                _pauseReached.TrySetResult();
                await _resume.Task.WaitAsync(cancellationToken);
            }

            private bool Record(string route, ApiConnectionSession session, IReadOnlyList<UserData> recipients,
                object payload, bool succeeded)
            {
                lock (_gate)
                {
                    _attempts.Add(new SendAttempt(route, session, [.. recipients], payload, succeeded));
                }

                _attemptRecorded.TrySetResult();
                _attemptSignal.Release();

                return succeeded;
            }

            private static TaskCompletionSource NewSignal()
            {
                return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }
}