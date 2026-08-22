using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.Tests
{
    public sealed class PairRealizationLifetimeScenarioTests
    {
        [Fact]
        public void Mixed_multi_field_result_settles_success_without_settling_the_failed_field()
        {
            var honorific = Step(PairChangeType.Honorific, static _ => IntegrationApplyResult.Applied());
            var petNames = Step(PairChangeType.PetNames,
                static _ => IntegrationApplyResult.Retry("Pet Renamer rejected the update"));
            var runner = new PairIntegrationApplyRunner([], [honorific, petNames],
                PulsarScenarioFixture.CreateStoppedIntegration());
            using var authority = new TestTargetAuthority();
            var target = Target(authority);
            var desired = Snapshot("The Prepared", "Mochi");

            var report = runner.ExecuteAllOnFrameworkThread(Context(authority, target, desired,
                PairChangeType.Honorific | PairChangeType.PetNames));

            Assert.Collection(report.Steps, step =>
            {
                Assert.Equal(PairChangeType.Honorific, step.Types);
                Assert.Equal(IntegrationApplyDisposition.Applied, step.Result.Disposition);
            }, step =>
            {
                Assert.Equal(PairChangeType.PetNames, step.Types);
                Assert.Equal(IntegrationApplyDisposition.RetryRealization, step.Result.Disposition);
            });

            var appliedTypes = report.GetSettledTypes(true, true);
            Assert.Equal(PairChangeType.Honorific, appliedTypes);
        }

        [Fact]
        public async Task Replacing_the_target_while_apply_is_blocked_prevents_stale_mutation_and_allows_the_latest_apply()
        {
            using var authority = new TestTargetAuthority();
            var staleTarget = Target(authority);
            using var staleLifetime = new CancellationTokenSource();
            var admissionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAdmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var admissionAttempts = 0;
            TestApplyTargetExecutor admission = (
                PairTarget candidate, Func<PairTarget, bool> action, CancellationToken token, out bool actionSucceeded) =>
            {
                if (Interlocked.Increment(ref admissionAttempts) == 1)
                {
                    admissionEntered.TrySetResult();
                    releaseAdmission.Task.GetAwaiter().GetResult();
                }

                token.ThrowIfCancellationRequested();
                if (!TestTargetEffectAdmission.IsCurrent(authority, candidate.Lease))
                {
                    actionSucceeded = false;
                    return false;
                }

                actionSucceeded = action(candidate);
                return true;
            };
            var effectAdmission = TestTargetEffectAdmission.For(authority, executeApply: admission);
            var mutations = new List<(PairChangeType Type, string Value)>();
            var runner = new PairIntegrationApplyRunner([], [
                Step(PairChangeType.Honorific, context =>
                {
                    mutations.Add((PairChangeType.Honorific, context.DesiredValue));
                    return IntegrationApplyResult.Applied();
                }),
                Step(PairChangeType.PetNames, context =>
                {
                    mutations.Add((PairChangeType.PetNames, context.DesiredValue));
                    return IntegrationApplyResult.Applied();
                })
            ], PulsarScenarioFixture.CreateStoppedIntegration());
            var staleDesired = Snapshot("Stale Title", "Stale Name");
            var staleApply = Task.Run(() => runner.ExecuteAllOnFrameworkThread(Context(authority, staleTarget, staleDesired,
                PairChangeType.Honorific | PairChangeType.PetNames, staleLifetime.Token, effectAdmission)));

            await admissionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(TestTargetEffectAdmission.Retire(authority, staleTarget.Lease));
            staleLifetime.Cancel();
            releaseAdmission.TrySetResult();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staleApply);
            Assert.Empty(mutations);

            var replacement = Target(authority);
            var latestDesired = Snapshot("Latest Title", "Latest Name");
            var latestReport = runner.ExecuteAllOnFrameworkThread(Context(authority, replacement, latestDesired,
                PairChangeType.Honorific | PairChangeType.PetNames, effectAdmission: effectAdmission));

            Assert.All(latestReport.Steps,
                static step => Assert.Equal(IntegrationApplyDisposition.Applied, step.Result.Disposition));
            Assert.Equal([
                (PairChangeType.Honorific, "Latest Title"),
                (PairChangeType.PetNames, "Latest Name")
            ], mutations);
        }

        [Fact]
        public void Completing_one_apply_does_not_consume_a_newer_queued_redraw()
        {
            var redraws = new PairPlayerRedrawState();
            redraws.QueueNextApply(PairRedrawDecision.SoftReapply);
            redraws.BeginScope();
            Assert.Equal(PairRedrawDecision.SoftReapply, redraws.QueuePending(PairChangeType.Honorific));
            Assert.True(redraws.TryPrepareCompletion(true, out var firstDecision));

            redraws.QueueNextApply(PairRedrawDecision.HardRedraw);
            redraws.CommitCompletion();

            Assert.Equal(PairRedrawDecision.SoftReapply, firstDecision);
            redraws.BeginScope();
            Assert.Equal(PairRedrawDecision.HardRedraw, redraws.QueuePending(PairChangeType.Honorific));
            Assert.True(redraws.TryPrepareCompletion(true, out var secondDecision));
            Assert.Equal(PairRedrawDecision.HardRedraw, secondDecision);
            redraws.CommitCompletion();

            redraws.BeginScope();
            Assert.Equal(PairRedrawDecision.None, redraws.QueuePending(PairChangeType.Honorific));
            Assert.True(redraws.TryPrepareCompletion(false, out _));
        }

        [Theory]
        [InlineData(PairChangeType.ModdedPaths, (int)PairHardRedrawBaselinePhase.BeforePenumbra)]
        [InlineData(PairChangeType.Manipulation, (int)PairHardRedrawBaselinePhase.BeforeManipulation)]
        [InlineData(PairChangeType.Honorific, (int)PairHardRedrawBaselinePhase.BeforeCustomization)]
        [InlineData(PairChangeType.ModdedPaths | PairChangeType.Honorific,
            (int)PairHardRedrawBaselinePhase.BeforeCustomization)]
        public void Hard_redraw_baseline_is_taken_before_the_last_selected_stage_that_can_mutate_the_actor(
            PairChangeType changes, int expectedPhaseValue)
        {
            var redraws = new PairPlayerRedrawState();
            redraws.BeginScope();

            redraws.QueueModChange(PairRedrawDecision.HardRedraw, changes);

            var expectedPhase = (PairHardRedrawBaselinePhase)expectedPhaseValue;
            foreach (var phase in Enum.GetValues<PairHardRedrawBaselinePhase>()
                         .Where(static phase => phase != PairHardRedrawBaselinePhase.None))
            {
                Assert.Equal(phase == expectedPhase, redraws.ShouldCaptureBaseline(phase));
            }

            Assert.True(redraws.TryPrepareCompletion(false, out _));
        }

        private static PairApplyTargetContext Context(TestTargetAuthority authority, PairTarget target,
            CharacterSyncSnapshot desired, PairChangeType selectedTypes, CancellationToken cancellationToken = default,
            TestTargetEffectAdmission? effectAdmission = null)
        {
            return new PairApplyTargetContext(Guid.NewGuid(), desired, selectedTypes, target, cancellationToken,
                effectAdmission ?? TestTargetEffectAdmission.For(authority), TestTargetEffectAdmission.Effects(authority),
                penumbraSession: TestTargetEffectAdmission.Penumbra(authority));
        }

        private static PairTarget Target(TestTargetAuthority authority)
        {
            return new PairTarget(ObjectKind.Player, (nint)0x4200, 42, "realization-target",
                TestTargetEffectAdmission.BeginTarget(authority, ObjectKind.Player));
        }

        private static CharacterSyncSnapshot Snapshot(string honorific, string petNames)
        {
            var builder = new CharacterSyncBuilder();
            builder.SetString(PairChangeType.Honorific, ObjectKind.Player, honorific);
            builder.SetString(PairChangeType.PetNames, ObjectKind.Player, petNames);
            return builder.Build();
        }

        private static ScenarioApplyStep Step(PairChangeType type,
            Func<AdmittedPairApplyContext, IntegrationApplyResult> apply)
        {
            return new ScenarioApplyStep(type, apply);
        }

        private sealed class ScenarioApplyStep(
            PairChangeType type,
            Func<AdmittedPairApplyContext, IntegrationApplyResult> apply) : IFrameworkCharacterApplyStep
        {
            public CharacterFieldDefinition Field { get; } = type switch
            {
                PairChangeType.Honorific => new PlayerStringCharacterFieldDefinition(type, 0,
                    static data => data.HonorificData, static (data, value) => data.HonorificData = value),
                PairChangeType.PetNames => new PlayerStringCharacterFieldDefinition(type, 0,
                    static data => data.PetNamesData, static (data, value) => data.PetNamesData = value),
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };

            public string DisplayName => type.ToString();
            public IpcConnectionState IpcState => IpcConnectionState.Available;

            public IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context)
            {
                return apply(context);
            }
        }
    }
}