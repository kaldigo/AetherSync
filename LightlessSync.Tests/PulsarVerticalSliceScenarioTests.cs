using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Pulsar.Api;
using System.Collections.Immutable;

namespace LightlessSync.Tests
{
    public sealed class PulsarVerticalSliceScenarioTests
    {
        private const string CurrentHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        private const string PrefetchHash = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
        private const string CurrentSha1 = "1111111111111111111111111111111111111111";
        private const string PrefetchSha1 = "2222222222222222222222222222222222222222";
        private const string Payload = """{"positionMs":1200,"isPlaying":true}""";

        [Theory]
        [InlineData((int)FileTransferStatus.Ready, true)]
        [InlineData((int)FileTransferStatus.Missing, false)]
        [InlineData((int)FileTransferStatus.Failed, false)]
        public async Task Capture_requires_current_but_treats_prefetch_as_best_effort(int prefetchStatusValue,
            bool keepsPrefetch)
        {
            var prefetchStatus = (FileTransferStatus)prefetchStatusValue;
            var transfer = new ScriptedFileTransfer
            {
                IngestHandler = (file, _) =>
                    Task.FromResult(file.Blake3Hash.Equals(CurrentHash, StringComparison.OrdinalIgnoreCase)
                        ? FileTransferStatus.Ready
                        : prefetchStatus)
            };
            var pulsar = CreatePulsar(transfer,
                () => PlayerData(CurrentHash.ToLowerInvariant(), PrefetchHash.ToLowerInvariant(), Payload));

            var result = await CaptureAsync(pulsar);
            Assert.True(result.Patch.TryGetString(PairChangeType.Pulsar, ObjectKind.Player, out var encoded));
            var captured = Decode(encoded);

            Assert.Equal(CurrentHash, captured.CurrentHash);
            Assert.Equal(keepsPrefetch ? PrefetchHash : null, PulsarIntegration.GetPrefetchHash(captured));
            Assert.Equal(Payload, captured.Cursor);
            Assert.Equal([CurrentHash, PrefetchHash],
                transfer.IngestRequests.Select(file => file.Blake3Hash.ToUpperInvariant()));
            Assert.DoesNotContain("/broadcast/", encoded, StringComparison.Ordinal);
            Assert.DoesNotContain(CurrentSha1, encoded, StringComparison.Ordinal);
            Assert.DoesNotContain(PrefetchSha1, encoded, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData((int)FileTransferStatus.Failed, true)]
        [InlineData((int)FileTransferStatus.Invalid, false)]
        [InlineData((int)FileTransferStatus.Missing, true)]
        [InlineData((int)FileTransferStatus.Forbidden, false)]
        [InlineData((int)FileTransferStatus.Oversized, false)]
        public async Task Required_capture_failure_is_retryable_only_when_transient(int statusValue, bool retryable)
        {
            var transfer = new ScriptedFileTransfer
            {
                IngestHandler = (_, _) => Task.FromResult((FileTransferStatus)statusValue)
            };
            var pulsar = CreatePulsar(transfer, () => PlayerData(CurrentHash, null, Payload));

            if (retryable)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(pulsar));
            }
            else
            {
                var result = await CaptureAsync(pulsar);
                Assert.Contains(new CharacterFieldKey(PairChangeType.Pulsar, ObjectKind.Player), result.Patch.Fields);
                Assert.True(result.Patch.TryGetString(PairChangeType.Pulsar, ObjectKind.Player, out var value));
                Assert.Empty(value);
            }

            Assert.Single(transfer.IngestRequests);
        }

        [Theory]
        [InlineData((int)FileTransferStatus.Invalid)]
        [InlineData((int)FileTransferStatus.Forbidden)]
        [InlineData((int)FileTransferStatus.Oversized)]
        public async Task Terminally_invalid_current_capture_clears_the_previous_authoritative_value(int statusValue)
        {
            var transfer = new ScriptedFileTransfer
            {
                IngestHandler = (_, _) => Task.FromResult((FileTransferStatus)statusValue)
            };
            var pulsar = CreatePulsar(transfer, () => PlayerData(CurrentHash, null, Payload));
            var baselineBuilder = new CharacterSyncBuilder();
            PulsarIntegration.FieldDefinition.SetEncoded(baselineBuilder, ObjectKind.Player,
                PulsarIntegration.Encode(CreateData(CurrentHash, PrefetchHash, Payload)));

            var result = await CaptureAsync(pulsar);
            var updated = result.ApplyTo(baselineBuilder.Build(), new Dictionary<ObjectKind, LocalModCaptureSidecar>(),
                new CharacterSyncAlgebra([PulsarIntegration.FieldDefinition]));

            Assert.Equal(string.Empty, updated.GetString(PairChangeType.Pulsar, ObjectKind.Player));
            Assert.Contains(new CharacterFieldKey(PairChangeType.Pulsar, ObjectKind.Player), result.Patch.Fields);
        }

        [Fact]
        public async Task Oversized_capture_clears_before_file_ingest()
        {
            var transfer = new ScriptedFileTransfer();
            var pulsar = CreatePulsar(transfer,
                () => PlayerData(CurrentHash, null, new string('x', PulsarIntegration.MaxPayloadUtf8Bytes + 1)));

            var result = await CaptureAsync(pulsar);

            Assert.Contains(new CharacterFieldKey(PairChangeType.Pulsar, ObjectKind.Player), result.Patch.Fields);
            Assert.Empty(transfer.IngestRequests);
        }

        [Fact]
        public async Task Full_capture_queries_but_changed_capture_uses_the_latest_supplied_value()
        {
            var captureCalls = 0;
            var transfer = new ScriptedFileTransfer();
            var pulsar = CreatePulsar(transfer, () =>
            {
                captureCalls++;
                return null;
            });

            AssertStop(await CaptureAsync(pulsar));
            Assert.Equal(1, captureCalls);

            var subscriptions = new TestSubscriptionSink();
            var pending = false;
            var subscriptionContext = new LocalChangeSubscriptionContext(subscriptions, _ => pending = true);
            subscriptionContext.Attach(pulsar.CaptureSlot);
            pulsar.Subscribe(subscriptionContext);

            subscriptions.Publish(new PulsarChangedMessage(PlayerData(CurrentHash, null, "older")));
            subscriptions.Publish(new PulsarChangedMessage(PlayerData(CurrentHash, null, "newer")));

            Assert.True(pending);
            Assert.True(pulsar.CaptureSlot.TryBegin(DateTimeOffset.MaxValue));
            var changed = await pulsar.CaptureSlot.CaptureActiveAsync(EmptyCaptureContext(), CancellationToken.None);
            pulsar.CaptureSlot.CompleteActive(DateTimeOffset.UtcNow);

            Assert.True(changed.Patch.TryGetString(PairChangeType.Pulsar, ObjectKind.Player, out var encoded));
            Assert.Equal("newer", Decode(encoded).Cursor);
            Assert.Equal(1, captureCalls);
            Assert.Single(transfer.IngestRequests);

            pending = false;
            subscriptions.Publish(new PulsarChangedMessage(null));
            Assert.True(pending);
            Assert.True(pulsar.CaptureSlot.TryBegin(DateTimeOffset.MaxValue));
            var stopped = await pulsar.CaptureSlot.CaptureActiveAsync(EmptyCaptureContext(), CancellationToken.None);
            pulsar.CaptureSlot.CompleteActive(DateTimeOffset.UtcNow);
            AssertStop(stopped);
            Assert.Equal(1, captureCalls);
        }

        [Theory]
        [InlineData(IpcConnectionState.MissingPlugin)]
        [InlineData(IpcConnectionState.PluginDisabled)]
        [InlineData(IpcConnectionState.VersionMismatch)]
        [InlineData(IpcConnectionState.Error)]
        public async Task Unavailable_capture_preserves_state_without_querying(IpcConnectionState state)
        {
            var captureCalls = 0;
            var pulsar = CreatePulsar(new ScriptedFileTransfer(), () =>
            {
                captureCalls++;
                return null;
            }, () => state);

            var exception =
                await Assert.ThrowsAsync<OptionalPluginUnavailableForCaptureException>(() => CaptureAsync(pulsar));

            Assert.Equal(state, exception.State);
            Assert.Equal(0, captureCalls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Prepared_apply_uses_managed_current_and_best_effort_prefetch(bool prefetchAvailable)
        {
            var transfer = new ScriptedFileTransfer();
            transfer.ManagedPaths[CurrentHash] = "/cache/current.opus";
            if (prefetchAvailable)
            {
                transfer.ManagedPaths[PrefetchHash] = "/cache/prefetch.opus";
            }

            var calls = new List<(nint Address, string Current, string? Prefetch, string Payload)>();
            var pulsar = CreatePulsar(transfer, apply: (address, current, prefetch, payload) =>
            {
                calls.Add((address, current, prefetch, payload));
                return true;
            });
            using var scenario = new CharacterIntegrationApplyScenario();

            var preparation = await pulsar.PrepareInboundPlayerAsync(CreateData(CurrentHash, PrefetchHash, Payload),
                "pair-uid", DownloadPriority.Normal, CancellationToken.None);
            var result = pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), preparation);

            Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition);
            Assert.Equal([
                (scenario.Target.Address, "/cache/current.opus", prefetchAvailable ? "/cache/prefetch.opus" : null, Payload)
            ], calls);
            Assert.True(scenario.Receipts.TryGet<PulsarEffectReceipt>(scenario.Target.Lease, out _));
        }

        [Fact]
        public async Task Inbound_preparation_resolves_paths_before_the_framework_apply()
        {
            var transfer = new ScriptedFileTransfer();
            transfer.ManagedPaths[CurrentHash] = "/cache/current.opus";
            transfer.ManagedPaths[PrefetchHash] = "/cache/prefetch.opus";
            var calls = new List<(string Current, string? Prefetch, string Payload)>();
            var pulsar = CreatePulsar(transfer, apply: (_, current, prefetch, payload) =>
            {
                calls.Add((current, prefetch, payload));
                return true;
            });
            var preparation = await pulsar.PrepareInboundPlayerAsync(CreateData(CurrentHash, PrefetchHash, Payload),
                "pair-uid", DownloadPriority.Normal, CancellationToken.None);
            transfer.ManagedPaths.Clear();

            using var scenario = new CharacterIntegrationApplyScenario();
            var result = pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), preparation);

            Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition);
            Assert.Equal([("/cache/current.opus", "/cache/prefetch.opus", Payload)], calls);
        }

        [Fact]
        public async Task Prepared_path_resolution_failure_clears_stale_playback_and_retries()
        {
            var transfer = new ScriptedFileTransfer
            {
                DownloadHandler = static (_, _, _, _) => Task.FromResult(FileTransferStatus.Ready)
            };
            transfer.ManagedPaths[CurrentHash] = "/cache/current.opus";
            var clears = 0;
            var pulsar = CreatePulsar(transfer, clear: _ =>
            {
                clears++;
                return true;
            });
            using var scenario = new CharacterIntegrationApplyScenario();
            var data = CreateData(CurrentHash, null, Payload);
            var ready = await pulsar.PrepareInboundPlayerAsync(data, "pair-uid", DownloadPriority.Normal,
                CancellationToken.None);
            Assert.False(pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), ready).RequiresRetry);

            transfer.ManagedPaths.Clear();
            var unavailable = await pulsar.PrepareInboundPlayerAsync(
                data, "pair-uid", DownloadPriority.Normal, CancellationToken.None);
            var result = pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), unavailable);

            Assert.True(result.RequiresRetry);
            Assert.Equal(1, clears);
            Assert.False(scenario.Receipts.TryGet<PulsarEffectReceipt>(scenario.Target.Lease, out _));
        }

        [Fact]
        public async Task Cleanup_and_explicit_stop_each_consume_one_playback_receipt()
        {
            var transfer = new ScriptedFileTransfer();
            transfer.ManagedPaths[CurrentHash] = "/cache/current.opus";
            var clears = 0;
            var pulsar = CreatePulsar(transfer, clear: _ =>
            {
                clears++;
                return true;
            });
            using var scenario = new CharacterIntegrationApplyScenario();
            var play = await pulsar.PrepareInboundPlayerAsync(CreateData(CurrentHash, null, Payload), "pair-uid",
                DownloadPriority.Normal, CancellationToken.None);

            pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), play);
            var cleanup = await pulsar.RestoreAsync(scenario.Cleanup(), CancellationToken.None);
            var duplicateCleanup = await pulsar.RestoreAsync(scenario.Cleanup(), CancellationToken.None);
            Assert.True(cleanup.EffectCompleted);
            Assert.False(duplicateCleanup.EffectCompleted);

            pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), play);
            Assert.False(pulsar.ApplyPreparedOnFrameworkThread(scenario.Apply("unused"), default).RequiresRetry);
            var afterStop = await pulsar.RestoreAsync(scenario.Cleanup(), CancellationToken.None);

            Assert.False(afterStop.EffectCompleted);
            Assert.Equal(2, clears);
            Assert.False(scenario.Receipts.TryGet<PulsarEffectReceipt>(scenario.Target.Lease, out _));
        }

        [Fact]
        public async Task Target_retirement_releases_playback_after_the_character_is_gone()
        {
            List<nint> clears = [];
            var pulsar = CreatePulsar(new ScriptedFileTransfer(), clear: address =>
            {
                clears.Add(address);
                return true;
            });
            using var authority = new TestTargetAuthority();
            var target = PlaybackTarget(authority, 0x1234);
            ApplyPlayback(pulsar, authority, target);
            authority.Retire(target.Lease);

            var result = await pulsar.ReleaseTargetAsync(authority.EffectReceipts, target.Lease);
            var duplicate = await pulsar.ReleaseTargetAsync(authority.EffectReceipts, target.Lease);

            Assert.True(result.IsSuccessful);
            Assert.False(duplicate.EffectCompleted);
            Assert.Equal([(nint)0x1234], clears);
            Assert.Empty(authority.EffectReceipts.Snapshot<PulsarEffectReceipt>());
        }

        [Fact]
        public async Task Handler_disposal_releases_retained_playback_without_a_current_target()
        {
            List<nint> clears = [];
            var pulsar = CreatePulsar(new ScriptedFileTransfer(), clear: address =>
            {
                clears.Add(address);
                return true;
            });
            using var authority = new TestTargetAuthority();
            var first = PlaybackTarget(authority, 0x1234);
            ApplyPlayback(pulsar, authority, first);
            authority.EffectReceipts.AbandonAddressScopedTarget(first.Lease);
            var second = PlaybackTarget(authority, 0x5678);
            ApplyPlayback(pulsar, authority, second);
            authority.Retire(second.Lease);
            var cleanup = new PairCleanupContext(Guid.NewGuid(), "runtime disposal",
                PairCleanupMode.RevertAndReleaseStructuralSources, null, TestTargetEffectAdmission.For(authority),
                authority.EffectReceipts, PairCleanupScope.Handler);

            var result = await pulsar.RestoreAsync(cleanup, CancellationToken.None);

            Assert.True(result.IsSuccessful);
            Assert.Equal([(nint)0x1234, (nint)0x5678], clears);
            Assert.Empty(authority.EffectReceipts.Snapshot<PulsarEffectReceipt>());
        }

        [Fact]
        public async Task Releasing_a_replaced_address_preserves_playback_at_the_new_address()
        {
            Dictionary<nint, string> playing = [];
            var pulsar = CreatePulsar(new ScriptedFileTransfer(), apply: (address, _, _, cursor) =>
            {
                playing[address] = cursor;
                return true;
            }, clear: address => { playing.Remove(address); return true; });
            using var authority = new TestTargetAuthority();
            var first = PlaybackTarget(authority, 0x1234);
            ApplyPlayback(pulsar, authority, first, "old");
            var second = PlaybackTarget(authority, 0x5678);
            ApplyPlayback(pulsar, authority, second, "new");

            await pulsar.ReleaseTargetAsync(authority.EffectReceipts, first.Lease);

            Assert.Single(playing);
            Assert.Equal("new", playing[(nint)0x5678]);
        }

        [Fact]
        public async Task Delayed_cleanup_cannot_clear_another_handlers_playback_at_a_reused_address()
        {
            List<string> calls = [];
            var releaseQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var executeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ipc = new TestPulsarCharacterIpc
            {
                Apply = (_, _, _, cursor) => { calls.Add(cursor); return true; },
                Clear = _ => { calls.Add("clear"); return true; },
                ReleaseOnFramework = async (release, token) =>
                {
                    releaseQueued.TrySetResult();
                    await executeRelease.Task.WaitAsync(token);
                    return release();
                }
            };
            var pulsar = new PulsarIntegration(ipc, new ScriptedFileTransfer());
            using var oldHandler = new TestTargetAuthority();
            var oldTarget = PlaybackTarget(oldHandler, 0x1234);
            ApplyPlayback(pulsar, oldHandler, oldTarget, "old");
            oldHandler.Retire(oldTarget.Lease);
            var cleanup = pulsar.ReleaseTargetAsync(oldHandler.EffectReceipts, oldTarget.Lease).AsTask();
            await releaseQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var newHandler = new TestTargetAuthority();
            var newTarget = PlaybackTarget(newHandler, 0x1234);
            ApplyPlayback(pulsar, newHandler, newTarget, "new");
            executeRelease.TrySetResult();
            Assert.True((await cleanup.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccessful);

            Assert.Equal(["old", "clear", "new"], calls);
            Assert.Empty(oldHandler.EffectReceipts.Snapshot<PulsarEffectReceipt>());
            Assert.Single(newHandler.EffectReceipts.Snapshot<PulsarEffectReceipt>());
        }

        [Fact]
        public async Task Failed_release_retains_ownership_and_blocks_reuse_until_clear_succeeds()
        {
            var allowClear = false;
            List<string> calls = [];
            var pulsar = CreatePulsar(new ScriptedFileTransfer(), apply: (_, _, _, cursor) =>
            {
                calls.Add(cursor);
                return true;
            }, clear: _ => allowClear);
            using var oldHandler = new TestTargetAuthority();
            var oldTarget = PlaybackTarget(oldHandler, 0x1234);
            ApplyPlayback(pulsar, oldHandler, oldTarget, "old");
            Assert.False((await pulsar.ReleaseTargetAsync(oldHandler.EffectReceipts, oldTarget.Lease)).IsSuccessful);
            Assert.Single(oldHandler.EffectReceipts.Snapshot<PulsarEffectReceipt>());

            using var newHandler = new TestTargetAuthority();
            var newTarget = PlaybackTarget(newHandler, 0x1234);
            Assert.True(ApplyPlayback(pulsar, newHandler, newTarget, "new").RequiresRetry);
            Assert.Equal(["old"], calls);
            allowClear = true;
            Assert.True((await pulsar.ReleaseTargetAsync(oldHandler.EffectReceipts, oldTarget.Lease)).IsSuccessful);
            Assert.False(ApplyPlayback(pulsar, newHandler, newTarget, "new").RequiresRetry);
            Assert.Equal(["old", "new"], calls);
        }

        [Fact]
        public async Task Updates_for_the_same_target_do_not_stop_playback_and_explicit_stop_consumes_ownership()
        {
            var clears = 0;
            var pulsar = CreatePulsar(new ScriptedFileTransfer(), clear: _ => { clears++; return true; });
            using var authority = new TestTargetAuthority();
            var target = PlaybackTarget(authority, 0x1234);
            ApplyPlayback(pulsar, authority, target, "first cursor");
            ApplyPlayback(pulsar, authority, target, "next cursor");
            Assert.Equal(0, clears);

            pulsar.ApplyPreparedOnFrameworkThread(new AdmittedPairApplyContext(Guid.NewGuid(), "", target, null,
                authority.EffectReceipts), default);
            await pulsar.ReleaseTargetAsync(authority.EffectReceipts, target.Lease);

            Assert.Equal(1, clears);
            Assert.Empty(authority.EffectReceipts.Snapshot<PulsarEffectReceipt>());
        }

        private static PairTarget PlaybackTarget(TestTargetAuthority authority, nint address)
        {
            return new PairTarget(ObjectKind.Player, address, 51, "pair",
                authority.BeginTarget(ObjectKind.Player));
        }

        private static IntegrationApplyResult ApplyPlayback(PulsarIntegration pulsar, TestTargetAuthority authority,
            PairTarget target, string cursor = "playing")
        {
            return pulsar.ApplyPreparedOnFrameworkThread(new AdmittedPairApplyContext(Guid.NewGuid(), "", target, null,
                authority.EffectReceipts), new PulsarPreparationResult(null,
                Playback: new PulsarPreparedPlayback("/cache/current.opus", null, cursor)));
        }

        [Theory]
        [InlineData((int)FileTransferStatus.Failed, true)]
        [InlineData((int)FileTransferStatus.Invalid, false)]
        [InlineData((int)FileTransferStatus.Missing, true)]
        [InlineData((int)FileTransferStatus.Forbidden, false)]
        [InlineData((int)FileTransferStatus.Oversized, false)]
        public async Task Required_transfer_status_is_preserved_in_both_directions(int statusValue, bool retryable)
        {
            var status = (FileTransferStatus)statusValue;
            var transfer = new ScriptedFileTransfer
            {
                UploadHandler = (_, _, _) => Task.FromResult(status),
                DownloadHandler = (_, _, _, _) => Task.FromResult(status)
            };
            var pulsar = CreatePulsar(transfer);
            var data = CreateData(CurrentHash, null, Payload);

            var outbound = await pulsar.PrepareOutboundAsync(data, [], CancellationToken.None);
            var inbound = await pulsar.PrepareInboundPlayerAsync(
                data, "pair-uid", DownloadPriority.Normal, CancellationToken.None);

            Assert.Equal(status, outbound.Status);
            Assert.Equal(status, inbound.Status);
            Assert.Equal(retryable, outbound.ShouldRetry);
            Assert.Equal(retryable, inbound.ShouldRetry);
            Assert.False(outbound.IsReady);
            Assert.False(inbound.IsReady);
            Assert.Single(transfer.UploadRequests);
            Assert.Single(transfer.DownloadRequests);
        }

        [Theory]
        [InlineData((int)FileTransferStatus.Ready, true)]
        [InlineData((int)FileTransferStatus.Missing, false)]
        [InlineData((int)FileTransferStatus.Failed, false)]
        public async Task Prefetch_transfer_is_best_effort_in_both_directions(int prefetchStatusValue, bool keepsPrefetch)
        {
            var prefetchStatus = (FileTransferStatus)prefetchStatusValue;

            FileTransferStatus Transfer(string hash)
            {
                return hash == CurrentHash ? FileTransferStatus.Ready : prefetchStatus;
            }

            var transfer = new ScriptedFileTransfer
            {
                UploadHandler = (hash, _, _) => Task.FromResult(Transfer(hash)),
                DownloadHandler = (hash, _, _, _) => Task.FromResult(Transfer(hash))
            };
            var pulsar = CreatePulsar(transfer);
            var data = CreateData(CurrentHash, PrefetchHash, Payload);

            var outbound = await pulsar.PrepareOutboundAsync(data, [], CancellationToken.None);
            var inbound = await pulsar.PrepareInboundPlayerAsync(
                data, "pair-uid", DownloadPriority.High, CancellationToken.None);

            Assert.True(outbound.IsReady);
            Assert.True(inbound.IsReady);
            Assert.Equal(keepsPrefetch ? PrefetchHash : null, PulsarIntegration.GetPrefetchHash(outbound.Projection));
            Assert.Equal([CurrentHash, PrefetchHash], transfer.UploadRequests.Select(request => request.Hash));
            Assert.Equal([CurrentHash, PrefetchHash], transfer.DownloadRequests.Select(request => request.Hash));
            Assert.All(transfer.DownloadRequests, request =>
            {
                Assert.Equal("pair-uid", request.OwnerUid);
                Assert.Equal(DownloadPriority.High, request.Priority);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Invalid_or_oversized_inbound_payload_is_rejected_without_transfer(bool nullPayload)
        {
            var data = CreateData(CurrentHash, null,
                nullPayload ? null! : new string('x', PulsarIntegration.MaxPayloadUtf8Bytes + 1));
            var transfer = new ScriptedFileTransfer();
            var result = await CreatePulsar(transfer)
                .PrepareInboundPlayerAsync(data, "pair-uid", DownloadPriority.Normal, CancellationToken.None);

            Assert.Equal(FileTransferStatus.Invalid, result.Status);
            Assert.False(result.ShouldRetry);
            Assert.Empty(transfer.DownloadRequests);
        }

        private static PulsarIntegration CreatePulsar(ScriptedFileTransfer transfer, Func<PulsarPlayerData?>? capture = null,
            Func<IpcConnectionState>? state = null, Func<nint, string, string?, string, bool>? apply = null,
            Func<nint, bool>? clear = null)
        {
            return new PulsarIntegration(
                new TestPulsarCharacterIpc
                {
                    Capture = capture ?? (() => null),
                    GetState = state ?? (() => IpcConnectionState.Available),
                    Apply = apply ?? ((_, _, _, _) => true),
                    Clear = clear ?? (_ => true)
                }, transfer);
        }

        private static PulsarPlayerData PlayerData(string currentHash, string? prefetchHash, string payload)
        {
            return new PulsarPlayerData(new PulsarSyncFile("/broadcast/current.opus", currentHash, CurrentSha1),
                prefetchHash is null ? null : new PulsarSyncFile("/broadcast/prefetch.opus", prefetchHash, PrefetchSha1),
                payload);
        }

        private static async Task<LocalCaptureResult> CaptureAsync(PulsarIntegration pulsar)
        {
            return await pulsar.CaptureSlot.CaptureFullAsync(ObjectKindSet.From(ObjectKind.Player), EmptyCaptureContext(),
                CancellationToken.None);
        }

        private static LocalCaptureContext EmptyCaptureContext()
        {
            return new LocalCaptureContext(CharacterSyncSnapshot.Empty, ImmutableDictionary<ObjectKind, nint>.Empty);
        }

        private static PulsarData Decode(string encoded)
        {
            Assert.True(PulsarIntegration.TryDecode(encoded, out var data));
            return Assert.IsType<PulsarData>(data);
        }

        private static PulsarData CreateData(string currentHash, string? prefetchHash, string payload)
        {
            return new PulsarData
            {
                CurrentHash = currentHash, PrefetchHash = prefetchHash ?? string.Empty, Cursor = payload
            };
        }

        private static void AssertStop(LocalCaptureResult result)
        {
            Assert.True(result.Patch.TryGetString(PairChangeType.Pulsar, ObjectKind.Player, out var value));
            Assert.Empty(value);
            Assert.Contains(new CharacterFieldKey(PairChangeType.Pulsar, ObjectKind.Player), result.Patch.Fields);
        }

        private sealed class ScriptedFileTransfer : IPulsarFileTransfer
        {
            public Dictionary<string, string> ManagedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<PulsarSyncFile> IngestRequests { get; } = [];
            public List<(string Hash, IReadOnlyList<UserData> Recipients)> UploadRequests { get; } = [];
            public List<(string Hash, string? OwnerUid, DownloadPriority Priority)> DownloadRequests { get; } = [];

            public Func<PulsarSyncFile, CancellationToken, Task<FileTransferStatus>>? IngestHandler { get; init; }

            public Func<string, IReadOnlyList<UserData>, CancellationToken, Task<FileTransferStatus>>? UploadHandler
            {
                get;
                init;
            }

            public Func<string, string?, DownloadPriority, CancellationToken, Task<FileTransferStatus>>? DownloadHandler
            {
                get;
                init;
            }

            public Task<FileTransferStatus> IngestAsync(PulsarSyncFile source, CancellationToken token)
            {
                IngestRequests.Add(source);
                return IngestHandler?.Invoke(source, token) ?? Task.FromResult(FileTransferStatus.Ready);
            }

            public Task<FileTransferStatus> EnsureUploadedAsync(string hash, IReadOnlyList<UserData> recipients,
                CancellationToken token)
            {
                UploadRequests.Add((hash, recipients.ToArray()));
                return UploadHandler?.Invoke(hash, recipients, token) ?? Task.FromResult(FileTransferStatus.Ready);
            }

            public Task<FileTransferStatus> DownloadAsync(string hash, string? ownerUid, DownloadPriority priority,
                CancellationToken token)
            {
                DownloadRequests.Add((hash, ownerUid, priority));
                return DownloadHandler?.Invoke(hash, ownerUid, priority, token) ??
                       Task.FromResult(
                           ManagedPaths.ContainsKey(hash) ? FileTransferStatus.Ready : FileTransferStatus.Missing);
            }

            public string? ResolveManagedPath(string hash)
            {
                return ManagedPaths.GetValueOrDefault(hash);
            }
        }

        private sealed class TestSubscriptionSink : ILocalMessageSubscriptionSink
        {
            private readonly Dictionary<Type, List<Delegate>> _handlers = [];

            public void Subscribe<TMessage>(Action<TMessage> handler) where TMessage : MessageBase
            {
                if (!_handlers.TryGetValue(typeof(TMessage), out var handlers))
                {
                    _handlers.Add(typeof(TMessage), handlers = []);
                }

                handlers.Add(handler);
            }

            public void Publish<TMessage>(TMessage message) where TMessage : MessageBase
            {
                if (_handlers.TryGetValue(typeof(TMessage), out var handlers))
                {
                    foreach (var handler in handlers.Cast<Action<TMessage>>())
                    {
                        handler(message);
                    }
                }
            }
        }
    }
}
