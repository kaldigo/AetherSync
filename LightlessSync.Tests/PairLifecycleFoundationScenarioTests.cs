using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    public sealed class PairLifecycleFoundationScenarioTests
    {
        [Fact]
        public void Address_scoped_receipt_survives_target_reincarnation_until_it_is_abandoned()
        {
            using var session = new TestTargetAuthority();
            var effects = TestTargetEffectAdmission.Effects(session);
            var firstTarget = TestTargetEffectAdmission.BeginTarget(session, ObjectKind.Player);
            effects.Set(firstTarget, new object());

            var secondTarget = TestTargetEffectAdmission.BeginTarget(session, ObjectKind.Player);

            Assert.True(effects.TryGet<object>(firstTarget, out _));
            effects.AbandonAddressScopedTarget(firstTarget);
            Assert.False(effects.TryGet<object>(firstTarget, out _));
            effects.Set(secondTarget, new object());
            Assert.True(effects.TryGet<object>(secondTarget, out _));
        }

        [Fact]
        public async Task Visible_release_quiesces_then_restores_then_redraws_before_releasing()
        {
            var events = new List<string>();
            var structural = new BarrierStructuralIntegration((_, _) =>
            {
                events.Add("empty assigned collection");
                return ValueTask.FromResult(Quiesced());
            }, (_, _) =>
            {
                events.Add("release collection");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var lateRestore = new RestoreIntegration("restore A", (_, _) =>
            {
                events.Add("restore order 20");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var earlyRestore = new RestoreIntegration("restore B", (_, _) =>
            {
                events.Add("restore order 10");
                return ValueTask.FromResult(PairCleanupStepResult.Completed(true));
            });
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndReleaseStructuralSources, (_, _) =>
            {
                events.Add("redraw and wait stable");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var runner = new PairIntegrationCleanupRunner(structural, [earlyRestore, lateRestore]);
            var run = runner.CreateRun(fixture.Context);

            var report = await runner.RunAsync(run);

            Assert.Equal([
                "empty assigned collection",
                "restore order 10",
                "restore order 20",
                "redraw and wait stable",
                "release collection"
            ], events);
            Assert.False(report.RequiresRetry);
        }

        [Fact]
        public async Task Failed_restore_does_not_suppress_independent_cleanup_and_retry_does_not_repeat_successes()
        {
            var events = new List<string>();
            var failFirstRestore = true;
            var structural = SuccessfulBarrierStructural(events);
            var firstRestore = new RestoreIntegration("restore A", (_, _) =>
            {
                events.Add("restore A");
                if (failFirstRestore)
                {
                    failFirstRestore = false;
                    throw new InvalidOperationException("temporary failure");
                }

                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var secondRestore = new RestoreIntegration("restore B", (_, _) =>
            {
                events.Add("restore B");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndReleaseStructuralSources, (_, _) =>
            {
                events.Add("barrier");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var runner = new PairIntegrationCleanupRunner(structural, [firstRestore, secondRestore]);
            var run = runner.CreateRun(fixture.Context);

            var first = await runner.RunAsync(run);
            var second = await runner.RunAsync(run);

            Assert.True(first.RequiresRetry);
            Assert.False(second.RequiresRetry);
            Assert.Equal(1, events.Count(static item => item == "quiesce"));
            Assert.Equal(2, events.Count(static item => item == "restore A"));
            Assert.Equal(1, events.Count(static item => item == "restore B"));
            Assert.Equal(1, events.Count(static item => item == "barrier"));
            Assert.Equal(1, events.Count(static item => item == "finalize"));
        }

        [Fact]
        public async Task Barrier_failure_blocks_structural_release_and_retry_finishes_without_repeating_quiesce()
        {
            var events = new List<string>();
            var barrierSucceeds = false;
            var guarded = new BarrierStructuralIntegration((_, _) =>
            {
                events.Add("guarded quiesce");
                return ValueTask.FromResult(Quiesced());
            }, (_, _) =>
            {
                events.Add("guarded finalize");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndReleaseStructuralSources, (_, _) =>
            {
                events.Add("barrier");
                return ValueTask.FromResult(barrierSucceeds
                    ? PairCleanupStepResult.Completed()
                    : PairCleanupStepResult.Retry("actor still drawing"));
            });
            var runner = new PairIntegrationCleanupRunner(guarded, []);
            var run = runner.CreateRun(fixture.Context);

            var first = await runner.RunAsync(run);
            Assert.DoesNotContain(events, static item => item.EndsWith("finalize", StringComparison.Ordinal));

            barrierSucceeds = true;
            var second = await runner.RunAsync(run);

            Assert.True(first.RequiresRetry);
            Assert.False(second.RequiresRetry);
            Assert.Equal(1, events.Count(static item => item == "guarded quiesce"));
            Assert.Equal(1, events.Count(static item => item == "guarded finalize"));
            Assert.Equal(2, events.Count(static item => item == "barrier"));
            Assert.True(events.LastIndexOf("barrier") < events.IndexOf("guarded finalize"));
        }

        [Fact]
        public async Task Retain_mode_redraws_quiesced_state_without_structural_release()
        {
            var events = new List<string>();
            var structural = SuccessfulBarrierStructural(events);
            var restore = new RestoreIntegration("restore A", (_, _) =>
            {
                events.Add("restore");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndRetainStructuralSources, (_, _) =>
            {
                events.Add("barrier");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var runner = new PairIntegrationCleanupRunner(structural, [restore]);
            var run = runner.CreateRun(fixture.Context);

            var report = await runner.RunAsync(run);

            Assert.Equal(["quiesce", "restore", "barrier"], events);
            Assert.False(report.RequiresRetry);
        }

        [Fact]
        public async Task Target_reincarnation_during_restore_skips_redraw_but_releases_the_old_structural_source()
        {
            var events = new List<string>();
            var structural = SuccessfulBarrierStructural(events);
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndReleaseStructuralSources, (_, _) =>
            {
                events.Add("barrier");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var restore = new RestoreIntegration("restore A", (context, _) =>
            {
                events.Add("restore");
                TestTargetEffectAdmission.BeginTarget(fixture.Authority, ObjectKind.Player);
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var runner = new PairIntegrationCleanupRunner(structural, [restore]);
            var run = runner.CreateRun(fixture.Context);

            var report = await runner.RunAsync(run);

            Assert.Equal(["quiesce", "restore", "finalize"], events);
            Assert.False(report.RequiresRetry);
            Assert.DoesNotContain("barrier", events);
        }

        [Fact]
        public async Task Quiesce_failure_still_restores_plugins_and_a_retry_resumes_at_the_failed_structural_step()
        {
            var events = new List<string>();
            var failQuiesce = true;
            var structural = new BarrierStructuralIntegration((_, _) =>
            {
                events.Add("quiesce");
                if (failQuiesce)
                {
                    failQuiesce = false;
                    throw new InvalidOperationException("could not empty collection");
                }

                return ValueTask.FromResult(Quiesced());
            }, (_, _) =>
            {
                events.Add("finalize");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var restore = new RestoreIntegration("restore A", (_, _) =>
            {
                events.Add("restore");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndReleaseStructuralSources, (_, _) =>
            {
                events.Add("barrier");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
            var runner = new PairIntegrationCleanupRunner(structural, [restore]);
            var run = runner.CreateRun(fixture.Context);

            var first = await runner.RunAsync(run);
            var second = await runner.RunAsync(run);

            Assert.True(first.RequiresRetry);
            Assert.False(second.RequiresRetry);
            Assert.Equal(2, events.Count(static item => item == "quiesce"));
            Assert.Equal(1, events.Count(static item => item == "restore"));
            Assert.Equal(1, events.Count(static item => item == "barrier"));
            Assert.Equal(1, events.Count(static item => item == "finalize"));
        }

        [Fact]
        public async Task Owner_cancellation_during_the_final_retry_attempt_propagates()
        {
            using var cancellation = new CancellationTokenSource();
            var attempts = 0;
            var restore = new RestoreIntegration("restore", (_, cancellationToken) =>
            {
                attempts++;
                if (attempts < 4)
                {
                    return ValueTask.FromResult(PairCleanupStepResult.Retry("try again"));
                }

                cancellation.Cancel();
                throw new OperationCanceledException(cancellationToken);
            });
            using var fixture = CreateCleanupFixture(PairCleanupMode.RevertAndRetainStructuralSources,
                static (_, _) => ValueTask.FromResult(PairCleanupStepResult.Completed()));
            var runner = new PairIntegrationCleanupRunner(null, [restore]);
            var run = runner.CreateRun(fixture.Context);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunWithRetriesAsync(run, cancellation.Token));
            Assert.Equal(4, attempts);
        }

        private static BarrierStructuralIntegration SuccessfulBarrierStructural(ICollection<string> events)
        {
            return new BarrierStructuralIntegration((_, _) =>
            {
                events.Add("quiesce");
                return ValueTask.FromResult(Quiesced());
            }, (_, _) =>
            {
                events.Add("finalize");
                return ValueTask.FromResult(PairCleanupStepResult.Completed());
            });
        }

        private static PairStructuralQuiesceResult Quiesced()
        {
            return PairStructuralQuiesceResult.Completed(true);
        }

        private static CleanupFixture CreateCleanupFixture(PairCleanupMode mode,
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>> redrawBarrier)
        {
            var session = new TestTargetAuthority();
            var targetLease = TestTargetEffectAdmission.BeginTarget(session, ObjectKind.Player);
            var target = new PairTarget(ObjectKind.Player, (nint)0x1234, 10, "pair identity", targetLease);
            var context = new PairCleanupContext(Guid.NewGuid(), "functional scenario", mode, target,
                TestTargetEffectAdmission.For(session, redrawBarrier: redrawBarrier),
                TestTargetEffectAdmission.Effects(session), penumbraSession: TestTargetEffectAdmission.Penumbra(session));
            return new CleanupFixture(session, context);
        }

        private sealed class BarrierStructuralIntegration(
            Func<PairCleanupContext, CancellationToken, ValueTask<PairStructuralQuiesceResult>> quiesce,
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>> finalize)
            : IStructuralSourceCleanup
        {
            public ValueTask<PairStructuralQuiesceResult> QuiesceAsync(PairCleanupContext context,
                CancellationToken cancellationToken)
            {
                return quiesce(context, cancellationToken);
            }

            public ValueTask<PairCleanupStepResult> FinalizeReleaseAsync(PairCleanupContext context,
                CancellationToken cancellationToken)
            {
                return finalize(context, cancellationToken);
            }
        }

        private sealed class RestoreIntegration(
            string displayName,
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>> restore) : IPluginStateCleanup
        {
            public string DisplayName => displayName;

            public ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
                CancellationToken cancellationToken)
            {
                return restore(context, cancellationToken);
            }
        }

        private sealed record CleanupFixture(TestTargetAuthority Authority, PairCleanupContext Context) : IDisposable
        {
            public void Dispose()
            {
                Authority.Dispose();
            }
        }
    }
}