using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    public sealed class CustomizationIntegrationReceiptScenarioTests
    {
        private static readonly nint PlayerAddress = (nint)0x7100;
        private static readonly nint PetAddress = (nint)0x7200;

        [Fact]
        public async Task Player_and_owned_targets_share_integration_executors_and_cleanup_drains_retired_receipts()
        {
            var playerProfile = Guid.NewGuid();
            var petProfile = Guid.NewGuid();
            var events = new List<string>();
            var glamourer = CreateGlamourer(reconcile: (index, value, _) =>
            {
                events.Add($"glamourer-apply:{index}:{value}");
                return true;
            }, revertByIndex: (index, _) =>
            {
                events.Add($"glamourer-index:{index}");
                return true;
            }, revertByName: (name, _) =>
            {
                events.Add($"glamourer-name:{name}");
                return ValueTask.FromResult(true);
            });
            var customize = CreateCustomize(reconcile: (objectIndex, value, current) =>
            {
                Assert.Null(current);
                events.Add($"customize-apply:{objectIndex}:{value}");
                return CustomizePlusMutationResult.Applied(objectIndex == 41 ? playerProfile : petProfile);
            }, revertById: profileId =>
            {
                events.Add($"customize-revert:{profileId}");
                return ValueTask.FromResult(true);
            });
            using var session = new TestTargetAuthority();
            var player = BeginTarget(session, ObjectKind.Player, PlayerAddress, 41, "player-ident");
            var pet = BeginTarget(session, ObjectKind.Pet, PetAddress, 42, "pet-ident");

            var playerGlamourer = Apply(glamourer,
                CreateApplyContext(session, player, Snapshot(ObjectKind.Player, "player-glamour"), PairChangeType.Glamourer,
                    "Player Name"));
            var playerCustomize = Apply(customize,
                CreateApplyContext(session, player, Snapshot(ObjectKind.Player, customize: "player-scale"),
                    PairChangeType.CustomizePlus));
            var petGlamourer = Apply(glamourer,
                CreateApplyContext(session, pet, Snapshot(ObjectKind.Pet, "pet-glamour"), PairChangeType.Glamourer,
                    "Pet Name"));
            var petCustomize = Apply(customize,
                CreateApplyContext(session, pet, Snapshot(ObjectKind.Pet, customize: "pet-scale"),
                    PairChangeType.CustomizePlus));

            Assert.All(new[] { playerGlamourer, playerCustomize, petGlamourer, petCustomize },
                static result => Assert.Equal(IntegrationApplyDisposition.Applied, result.Disposition));
            Assert.Equal(IntegrationRedrawIntent.SoftReapply, playerGlamourer.RedrawIntent);
            Assert.Equal(IntegrationRedrawIntent.SoftReapply, petGlamourer.RedrawIntent);

            Assert.True(TestTargetEffectAdmission.Retire(session, pet.Lease));
            var cleanupRunner = new PairIntegrationCleanupRunner(null, [glamourer, customize]);
            var run = cleanupRunner.CreateRun(CreateCleanupContext(session, player, PairCleanupScope.Handler,
                redrawBarrier: (_, _) =>
                {
                    events.Add("redraw-barrier");
                    return ValueTask.FromResult(PairCleanupStepResult.Completed());
                }));

            var report = await cleanupRunner.RunAsync(run);

            Assert.False(report.RequiresRetry);
            Assert.Contains("glamourer-index:41", events);
            Assert.DoesNotContain("glamourer-name:Pet Name", events);
            Assert.DoesNotContain("glamourer-index:42", events);
            Assert.Contains($"customize-revert:{playerProfile}", events);
            Assert.Contains($"customize-revert:{petProfile}", events);
            Assert.Equal("redraw-barrier", events[^1]);

            var duplicate = cleanupRunner.CreateRun(CreateCleanupContext(session, player, PairCleanupScope.Handler));
            var duplicateReport = await cleanupRunner.RunAsync(duplicate);
            Assert.False(duplicateReport.RequiresRetry);
        }

        [Fact]
        public async Task Customize_rejection_and_racing_unavailability_preserve_the_last_acknowledged_profile()
        {
            var acknowledgedProfile = Guid.NewGuid();
            var previousIds = new List<Guid?>();
            var mutation = 0;
            var reverted = new List<Guid>();
            var customize = CreateCustomize(reconcile: (_, _, current) =>
            {
                previousIds.Add(current);
                return mutation++ switch
                {
                    0 => CustomizePlusMutationResult.Applied(acknowledgedProfile),
                    1 => CustomizePlusMutationResult.Rejected(),
                    _ => CustomizePlusMutationResult.Unavailable(IpcConnectionState.MissingPlugin)
                };
            }, revertById: profileId =>
            {
                reverted.Add(profileId);
                return ValueTask.FromResult(true);
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Pet, PetAddress, 52, "pet-ident");

            var first = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Pet, customize: "scale-one"),
                    PairChangeType.CustomizePlus));
            var rejected = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Pet, customize: "scale-two"),
                    PairChangeType.CustomizePlus));
            var unavailable = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Pet, customize: "scale-three"),
                    PairChangeType.CustomizePlus));

            Assert.Equal(IntegrationApplyDisposition.Applied, first.Disposition);
            Assert.Equal(IntegrationApplyDisposition.RetryRealization, rejected.Disposition);
            Assert.Equal(IntegrationApplyDisposition.DeferredOptional, unavailable.Disposition);
            Assert.Equal([null, acknowledgedProfile, acknowledgedProfile], previousIds);

            var cleanup = await customize.RestoreAsync(CreateCleanupContext(session, target, PairCleanupScope.Target),
                CancellationToken.None);
            var duplicate = await customize.RestoreAsync(CreateCleanupContext(session, target, PairCleanupScope.Target),
                CancellationToken.None);

            Assert.True(cleanup is { IsSuccessful: true, EffectCompleted: true });
            Assert.True(duplicate is { IsSuccessful: true, EffectCompleted: false });
            Assert.Equal([acknowledgedProfile], reverted);
        }

        [Fact]
        public async Task Explicit_clears_remove_only_the_acknowledged_cleanup_obligations()
        {
            var profileId = Guid.NewGuid();
            var glamourerValues = new List<string>();
            var customizePrevious = new List<Guid?>();
            var glamourerCleanupCalls = 0;
            var customizeCleanupCalls = 0;
            var glamourer = CreateGlamourer(reconcile: (_, value, _) =>
            {
                glamourerValues.Add(value);
                return true;
            }, revertByIndex: (_, _) =>
            {
                glamourerCleanupCalls++;
                return true;
            }, revertByName: (_, _) =>
            {
                glamourerCleanupCalls++;
                return ValueTask.FromResult(true);
            });
            var customize = CreateCustomize(reconcile: (_, value, current) =>
            {
                customizePrevious.Add(current);
                return CustomizePlusMutationResult.Applied(string.IsNullOrEmpty(value) ? null : profileId);
            }, revertById: _ =>
            {
                customizeCleanupCalls++;
                return ValueTask.FromResult(true);
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Player, PlayerAddress, 61, "player-ident");

            _ = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, "glamour"), PairChangeType.Glamourer,
                    "Player Name"));
            _ = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, customize: "scale"),
                    PairChangeType.CustomizePlus));
            var clearedGlamourer = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, string.Empty), PairChangeType.Glamourer,
                    "Player Name"));
            var clearedCustomize = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, customize: string.Empty),
                    PairChangeType.CustomizePlus));

            Assert.Equal(IntegrationApplyDisposition.Applied, clearedGlamourer.Disposition);
            Assert.Equal(IntegrationRedrawIntent.SoftReapply, clearedGlamourer.RedrawIntent);
            Assert.Equal(IntegrationApplyDisposition.Applied, clearedCustomize.Disposition);
            Assert.Equal(["glamour", string.Empty], glamourerValues);
            Assert.Equal([null, profileId], customizePrevious);

            var context = CreateCleanupContext(session, target, PairCleanupScope.Target);
            var glamourerCleanup = await glamourer.RestoreAsync(context, CancellationToken.None);
            var customizeCleanup = await customize.RestoreAsync(context, CancellationToken.None);

            Assert.True(glamourerCleanup is { IsSuccessful: true, EffectCompleted: false });
            Assert.True(customizeCleanup is { IsSuccessful: true, EffectCompleted: false });
            Assert.Equal(0, glamourerCleanupCalls);
            Assert.Equal(0, customizeCleanupCalls);
        }

        [Fact]
        public async Task
            Player_clear_after_target_reincarnation_removes_the_last_acknowledged_profile_without_erasing_a_newer_apply()
        {
            var firstProfile = Guid.NewGuid();
            var newerProfile = Guid.NewGuid();
            var previousIds = new List<Guid?>();
            CustomizePlusIntegration customize = null!;
            PairTarget replacement = default;
            TestTargetAuthority session = null!;
            var nestedApply = default(IntegrationApplyResult);
            customize = CreateCustomize(reconcile: (_, value, previous) =>
            {
                previousIds.Add(previous);
                if (string.IsNullOrEmpty(value))
                {
                    nestedApply = Apply(customize,
                        CreateApplyContext(session, replacement, Snapshot(ObjectKind.Player, customize: "newer-scale"),
                            PairChangeType.CustomizePlus));
                    return CustomizePlusMutationResult.Applied(null);
                }

                return CustomizePlusMutationResult.Applied(value == "first-scale" ? firstProfile : newerProfile);
            });
            using (session = new TestTargetAuthority())
            {
                var original = BeginTarget(session, ObjectKind.Player, PlayerAddress, 62, "player-ident");
                var first = Apply(customize,
                    CreateApplyContext(session, original, Snapshot(ObjectKind.Player, customize: "first-scale"),
                        PairChangeType.CustomizePlus));
                replacement = BeginTarget(session, ObjectKind.Player, (nint)0x7300, 63, "player-ident");

                var cleared = Apply(customize,
                    CreateApplyContext(session, replacement, Snapshot(ObjectKind.Player, customize: string.Empty),
                        PairChangeType.CustomizePlus));

                Assert.Equal(IntegrationApplyDisposition.Applied, first.Disposition);
                Assert.Equal(IntegrationApplyDisposition.Applied, nestedApply.Disposition);
                Assert.Equal(IntegrationApplyDisposition.Applied, cleared.Disposition);
                Assert.Equal([null, firstProfile, null], previousIds);

                var reverted = new List<Guid>();
                var cleanupIntegration = CreateCustomize(revertById: profileId =>
                {
                    reverted.Add(profileId);
                    return ValueTask.FromResult(true);
                });
                // Both integration instances share the same receipt store. Cleanup
                // must therefore see only the newer receipt written by the nested apply.
                var cleanup = await cleanupIntegration.RestoreAsync(
                    CreateCleanupContext(session, replacement, PairCleanupScope.Handler), CancellationToken.None);

                Assert.True(cleanup is { IsSuccessful: true, EffectCompleted: true });
                Assert.Equal([newerProfile], reverted);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Live_player_Glamourer_cleanup_redraws_without_a_structural_source_and_retries_only_the_barrier(
            bool releaseStructuralSources)
        {
            var mode = releaseStructuralSources
                ? PairCleanupMode.RevertAndReleaseStructuralSources
                : PairCleanupMode.RevertAndRetainStructuralSources;
            var reverts = 0;
            var barrierAttempts = 0;
            var glamourer = CreateGlamourer(revertByIndex: (_, _) =>
            {
                reverts++;
                return true;
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Player, PlayerAddress, 64, "player-ident");
            var applied = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, "player-glamour"), PairChangeType.Glamourer,
                    "Player Name"));
            var runner = new PairIntegrationCleanupRunner(null, [glamourer]);
            var context = CreateCleanupContext(session, target, PairCleanupScope.Handler, mode, (_, _) =>
            {
                barrierAttempts++;
                return ValueTask.FromResult(barrierAttempts == 1
                    ? PairCleanupStepResult.Retry("actor still drawing")
                    : PairCleanupStepResult.Completed());
            });
            var run = runner.CreateRun(context);

            var first = await runner.RunAsync(run);
            var recovered = await runner.RunAsync(run);
            var duplicate = await runner.RunAsync(run);

            Assert.Equal(IntegrationApplyDisposition.Applied, applied.Disposition);
            Assert.True(first.RequiresRetry);
            Assert.False(recovered.RequiresRetry);
            Assert.False(duplicate.RequiresRetry);
            Assert.Equal(1, reverts);
            Assert.Equal(2, barrierAttempts);
        }

        [Fact]
        public async Task Owned_Glamourer_cleanup_does_not_request_the_player_redraw_barrier()
        {
            var reverts = 0;
            var barrierAttempts = 0;
            var glamourer = CreateGlamourer(revertByIndex: (_, _) =>
            {
                reverts++;
                return true;
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Pet, PetAddress, 65, "pet-ident");
            _ = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Pet, "pet-glamour"), PairChangeType.Glamourer,
                    "Pet Name"));
            var runner = new PairIntegrationCleanupRunner(null, [glamourer]);
            var run = runner.CreateRun(CreateCleanupContext(session, target, PairCleanupScope.Target,
                PairCleanupMode.RevertAndRetainStructuralSources, (_, _) =>
                {
                    barrierAttempts++;
                    return ValueTask.FromResult(PairCleanupStepResult.Completed());
                }));

            var report = await runner.RunAsync(run);

            Assert.False(report.RequiresRetry);
            Assert.Equal(1, reverts);
            Assert.Equal(0, barrierAttempts);
        }

        [Fact]
        public void Owned_Glamourer_apply_without_a_display_name_records_cleanup_obligation()
        {
            var appliedValues = new List<string>();
            var glamourer = CreateGlamourer(reconcile: (_, value, _) =>
            {
                appliedValues.Add(value);
                return true;
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Pet, PetAddress, 66, "pet-ident");

            var unnamed = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Pet, "pet-glamour"), PairChangeType.Glamourer));
            Assert.Equal(IntegrationApplyDisposition.Applied, unnamed.Disposition);
            Assert.Equal(["pet-glamour"], appliedValues);
            Assert.True(TestTargetEffectAdmission.Effects(session).TryGet<GlamourerEffectReceipt>(target.Lease, out _));
        }

        [Fact]
        public async Task Retired_owned_Glamourer_cleanup_never_uses_display_name_as_target_authority()
        {
            var indexReverts = 0;
            var nameReverts = 0;
            var glamourer = CreateGlamourer(revertByIndex: (_, _) =>
            {
                indexReverts++;
                return true;
            }, revertByName: (_, _) =>
            {
                nameReverts++;
                return ValueTask.FromResult(true);
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Pet, PetAddress, 67, "pet-ident");
            _ = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Pet, "pet-glamour"), PairChangeType.Glamourer,
                    "Pet Name"));
            Assert.True(TestTargetEffectAdmission.Retire(session, target.Lease));

            var cleanup = await glamourer.RestoreAsync(
                CreateCleanupContext(session, target, PairCleanupScope.Target,
                    PairCleanupMode.RevertAndRetainStructuralSources), CancellationToken.None);

            Assert.True(cleanup.IsSuccessful);
            Assert.Equal(0, indexReverts);
            Assert.Equal(0, nameReverts);
            Assert.False(TestTargetEffectAdmission.Effects(session).TryGet<GlamourerEffectReceipt>(target.Lease, out _));
        }

        [Fact]
        public async Task Retired_nameless_owned_Glamourer_receipt_is_abandoned_instead_of_retried()
        {
            var glamourer = CreateGlamourer();
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Pet, PetAddress, 68, "pet-ident");
            TestTargetEffectAdmission.Effects(session)
                .Set(target.Lease, new GlamourerEffectReceipt(target.ObjectIndex, null));
            Assert.True(TestTargetEffectAdmission.Retire(session, target.Lease));

            var cleanup = await glamourer.RestoreAsync(
                CreateCleanupContext(session, target, PairCleanupScope.Target,
                    PairCleanupMode.RevertAndRetainStructuralSources), CancellationToken.None);

            Assert.True(cleanup.IsSuccessful);
            Assert.False(TestTargetEffectAdmission.Effects(session).TryGet<GlamourerEffectReceipt>(target.Lease, out _));
        }

        [Fact]
        public async Task Transient_cleanup_unavailability_keeps_the_exact_profile_until_recovery()
        {
            var state = IpcConnectionState.Available;
            var profileId = Guid.NewGuid();
            var reverted = new List<Guid>();
            var customize = CreateCustomize(() => state, (_, _, _) => CustomizePlusMutationResult.Applied(profileId), id =>
            {
                reverted.Add(id);
                return ValueTask.FromResult(true);
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Player, PlayerAddress, 71, "player-ident");
            _ = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, customize: "scale"),
                    PairChangeType.CustomizePlus));
            var context = CreateCleanupContext(session, target, PairCleanupScope.Target);

            state = IpcConnectionState.NotReady;
            var deferred = await customize.RestoreAsync(context, CancellationToken.None);
            state = IpcConnectionState.Available;
            var recovered = await customize.RestoreAsync(context, CancellationToken.None);

            Assert.False(deferred.IsSuccessful);
            Assert.True(recovered is { IsSuccessful: true, EffectCompleted: true });
            Assert.Equal([profileId], reverted);
        }

        [Fact]
        public async Task Handler_cleanup_retries_only_the_exact_profile_that_failed()
        {
            var playerProfile = Guid.NewGuid();
            var petProfile = Guid.NewGuid();
            var attempts = new Dictionary<Guid, int>();
            var customize = CreateCustomize(
                reconcile: (objectIndex, _, _) =>
                    CustomizePlusMutationResult.Applied(objectIndex == 81 ? playerProfile : petProfile),
                revertById: profileId =>
                {
                    attempts.TryGetValue(profileId, out var count);
                    attempts[profileId] = count + 1;
                    return ValueTask.FromResult(profileId != playerProfile || count > 0);
                });
            using var session = new TestTargetAuthority();
            var player = BeginTarget(session, ObjectKind.Player, PlayerAddress, 81, "player-ident");
            var pet = BeginTarget(session, ObjectKind.Pet, PetAddress, 82, "pet-ident");
            _ = Apply(customize,
                CreateApplyContext(session, player, Snapshot(ObjectKind.Player, customize: "player-scale"),
                    PairChangeType.CustomizePlus));
            _ = Apply(customize,
                CreateApplyContext(session, pet, Snapshot(ObjectKind.Pet, customize: "pet-scale"),
                    PairChangeType.CustomizePlus));
            var context = CreateCleanupContext(session, player, PairCleanupScope.Handler);

            var first = await customize.RestoreAsync(context, CancellationToken.None);
            var retry = await customize.RestoreAsync(context, CancellationToken.None);

            Assert.False(first.IsSuccessful);
            Assert.True(retry is { IsSuccessful: true, EffectCompleted: true });
            Assert.Equal(2, attempts[playerProfile]);
            Assert.Equal(1, attempts[petProfile]);
        }

        [Fact]
        public async Task Customize_cleanup_canceled_after_profile_revert_does_not_repeat_the_external_effect()
        {
            using var cancellation = new CancellationTokenSource();
            var profileId = Guid.NewGuid();
            var revertCalls = 0;
            var customize = CreateCustomize(reconcile: (_, _, _) => CustomizePlusMutationResult.Applied(profileId),
                revertById: revertedProfile =>
                {
                    Assert.Equal(profileId, revertedProfile);
                    revertCalls++;
                    cancellation.Cancel();
                    return ValueTask.FromResult(true);
                });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Player, PlayerAddress, 83, "player-ident");
            _ = Apply(customize,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, customize: "scale"),
                    PairChangeType.CustomizePlus));
            var runner = new PairIntegrationCleanupRunner(null, [customize]);
            var run = runner.CreateRun(CreateCleanupContext(session, target, PairCleanupScope.Target));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(run, cancellation.Token));
            var recovered = await runner.RunAsync(run);

            Assert.False(recovered.RequiresRetry);
            Assert.Equal(1, revertCalls);
        }

        [Fact]
        public async Task Glamourer_index_cleanup_records_completion_before_cancellation_and_retries_only_the_barrier()
        {
            using var cancellation = new CancellationTokenSource();
            var revertCalls = 0;
            var barrierCalls = 0;
            var glamourer = CreateGlamourer(revertByIndex: (objectIndex, _) =>
            {
                Assert.Equal(84, objectIndex);
                revertCalls++;
                return true;
            });
            using var session = new TestTargetAuthority();
            var target = BeginTarget(session, ObjectKind.Player, PlayerAddress, 84, "player-ident");
            _ = Apply(glamourer,
                CreateApplyContext(session, target, Snapshot(ObjectKind.Player, "player-glamour"), PairChangeType.Glamourer,
                    "Player Name"));
            TestCleanupTargetExecutor cancelAfterEffect = (candidate, action, token) =>
            {
                token.ThrowIfCancellationRequested();
                action(candidate);
                cancellation.Cancel();
                return ValueTask.FromResult(true);
            };
            var runner = new PairIntegrationCleanupRunner(null, [glamourer]);
            var run = runner.CreateRun(CreateCleanupContext(session, target, PairCleanupScope.Target,
                redrawBarrier: (_, _) =>
                {
                    barrierCalls++;
                    return ValueTask.FromResult(PairCleanupStepResult.Completed());
                }, effectExecutor: cancelAfterEffect));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(run, cancellation.Token));
            var recovered = await runner.RunAsync(run);

            Assert.False(recovered.RequiresRetry);
            Assert.Equal(1, revertCalls);
            Assert.Equal(1, barrierCalls);
        }

        [Fact]
        public async Task Player_Glamourer_name_cleanup_canceled_after_revert_does_not_repeat_the_external_effect()
        {
            using var cancellation = new CancellationTokenSource();
            var indexReverts = 0;
            var nameReverts = 0;
            var glamourer = CreateGlamourer(revertByIndex: (_, _) =>
            {
                indexReverts++;
                return true;
            }, revertByName: (name, _) =>
            {
                Assert.Equal("Player Name", name);
                nameReverts++;
                cancellation.Cancel();
                return ValueTask.FromResult(true);
            });
            using var session = new TestTargetAuthority();
            var retired = BeginTarget(session, ObjectKind.Player, PlayerAddress, 85, "player-ident");
            _ = Apply(glamourer,
                CreateApplyContext(session, retired, Snapshot(ObjectKind.Player, "player-glamour"), PairChangeType.Glamourer,
                    "Player Name"));
            var replacement = BeginTarget(session, ObjectKind.Player, (nint)0x7300, 86, "player-ident");
            var runner = new PairIntegrationCleanupRunner(null, [glamourer]);
            var run = runner.CreateRun(CreateCleanupContext(session, replacement, PairCleanupScope.Handler));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(run, cancellation.Token));
            var recovered = await runner.RunAsync(run);

            Assert.False(recovered.RequiresRetry);
            Assert.Equal(0, indexReverts);
            Assert.Equal(1, nameReverts);
        }

        private static GlamourerIntegration CreateGlamourer(Func<IpcConnectionState>? getState = null,
            Func<int, string, Guid, bool>? reconcile = null, Func<int, Guid, bool>? revertByIndex = null,
            Func<string, Guid, ValueTask<bool>>? revertByName = null)
        {
            return new GlamourerIntegration(new TestGlamourerCharacterIpc
            {
                GetState = getState ?? (static () => IpcConnectionState.Available),
                Reconcile = reconcile ?? (static (_, _, _) => true),
                RevertByObjectIndex = revertByIndex ?? (static (_, _) => true),
                RevertByName = revertByName ?? (static (_, _) => ValueTask.FromResult(true))
            });
        }

        private static CustomizePlusIntegration CreateCustomize(Func<IpcConnectionState>? getState = null,
            Func<int, string, Guid?, CustomizePlusMutationResult>? reconcile = null,
            Func<Guid, ValueTask<bool>>? revertById = null)
        {
            return new CustomizePlusIntegration(new TestCustomizePlusCharacterIpc
            {
                GetState = getState ?? (static () => IpcConnectionState.Available),
                Reconcile =
                    reconcile ??
                    (static (_, value, _) =>
                        CustomizePlusMutationResult.Applied(string.IsNullOrEmpty(value) ? null : Guid.NewGuid())),
                RevertById = revertById ?? (static _ => ValueTask.FromResult(true))
            });
        }

        private static IntegrationApplyResult Apply(CharacterFieldIntegration integration, PairApplyTargetContext context)
        {
            return Assert.Single(new PairIntegrationApplyRunner(
                        integration is GlamourerIntegration
                            ? [(IFrameworkCharacterApplyStep)integration]
                            : [TestCharacterIntegrationComposition.CreateGlamourer()],
                        integration is GlamourerIntegration ? [] : [(IFrameworkCharacterApplyStep)integration],
                        PulsarScenarioFixture.CreateStoppedIntegration()).ExecuteAllOnFrameworkThread(context)
                    .Steps)
                .Result;
        }

        private static PairTarget BeginTarget(TestTargetAuthority session, ObjectKind objectKind, nint address,
            int objectIndex, string identity)
        {
            return new PairTarget(objectKind, address, objectIndex, identity,
                TestTargetEffectAdmission.BeginTarget(session, objectKind));
        }

        private static PairApplyTargetContext CreateApplyContext(TestTargetAuthority session, PairTarget target,
            CharacterSyncSnapshot desired, PairChangeType selected, string? targetDisplayName = null)
        {
            TestApplyTargetExecutor executor = (
                PairTarget candidate, Func<PairTarget, bool> action, CancellationToken token, out bool actionSucceeded) =>
            {
                token.ThrowIfCancellationRequested();
                if (!TestTargetEffectAdmission.IsCurrent(session, candidate.Lease) || candidate != target)
                {
                    actionSucceeded = false;
                    return false;
                }

                actionSucceeded = action(candidate);
                return true;
            };
            return new PairApplyTargetContext(Guid.NewGuid(), desired, selected, target, CancellationToken.None,
                TestTargetEffectAdmission.For(session,
                    candidate => TestTargetEffectAdmission.IsCurrent(session, candidate.Lease) && candidate == target,
                    executor), targetDisplayName: targetDisplayName,
                effectReceipts: TestTargetEffectAdmission.Effects(session),
                penumbraSession: TestTargetEffectAdmission.Penumbra(session));
        }

        private static PairCleanupContext CreateCleanupContext(TestTargetAuthority session, PairTarget target,
            PairCleanupScope scope, PairCleanupMode mode = PairCleanupMode.RevertAndReleaseStructuralSources,
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>>? redrawBarrier = null,
            TestCleanupTargetExecutor? effectExecutor = null)
        {
            var cleanupTarget = target;
            return new PairCleanupContext(Guid.NewGuid(), "customization integration scenario", mode, cleanupTarget,
                TestTargetEffectAdmission.For(session, isCleanupCurrent: (candidate, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(TestTargetEffectAdmission.IsCurrent(session, candidate.Lease) &&
                                                    candidate == cleanupTarget);
                    }, executeCleanup: effectExecutor ??
                                       ((candidate, action, token) =>
                                       {
                                           token.ThrowIfCancellationRequested();
                                           if (!TestTargetEffectAdmission.IsCurrent(session, candidate.Lease) ||
                                               candidate != cleanupTarget)
                                           {
                                               return ValueTask.FromResult(false);
                                           }

                                           action(candidate);
                                           return ValueTask.FromResult(true);
                                       }), redrawBarrier: redrawBarrier), scope: scope,
                effectReceipts: TestTargetEffectAdmission.Effects(session),
                penumbraSession: TestTargetEffectAdmission.Penumbra(session));
        }

        private static CharacterSyncSnapshot Snapshot(ObjectKind objectKind, string? glamourer = null,
            string? customize = null)
        {
            var builder = new CharacterSyncBuilder();
            if (glamourer is not null)
            {
                builder.SetString(PairChangeType.Glamourer, objectKind, glamourer);
            }

            if (customize is not null)
            {
                builder.SetString(PairChangeType.CustomizePlus, objectKind, customize);
            }

            return builder.Build();
        }
    }
}