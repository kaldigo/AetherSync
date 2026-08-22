using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.Tests
{
    public sealed class PairModAssetPreparationScenarioTests
    {
        private const string TextureHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        private const string TextureGamePath = "chara/common/texture/test.tex";

        [Fact]
        public async Task Optimize_before_apply_rebuilds_the_apply_ready_projection_after_texture_jobs_finish()
        {
            var (session, workItem, initialResolution) = CreateResolvedTextureSession("cache/original.tex");
            var scheduled = new PairAssetOptimizationScheduleResult(
                [new PairAssetOptimizationWork(TextureHash, 3)], [], 0, 0);
            var invalidated = new List<string>();
            var outputVersion = 3L;
            var realizeCalls = 0;

            var refreshed = await PairAwaitedTextureOptimization.RefreshAsync(session, initialResolution, scheduled,
                (_, _) =>
                {
                    outputVersion = 4;
                    return Task.CompletedTask;
                }, _ => outputVersion, invalidated.AddRange, (refreshSession, _) =>
                {
                    realizeCalls++;
                    Assert.Equal(PairAssetResolutionStatus.Missing, workItem.Status);
                    Assert.Empty(refreshSession.CreateResolvedModdedPathSnapshot());
                    refreshSession.SetWorkItemState(workItem, PairAssetResolutionStatus.Resolved, "cache/optimized.tex");
                    return Task.FromResult(CaptureResolution(refreshSession));
                }, CancellationToken.None);

            Assert.Equal([TextureHash], invalidated);
            Assert.Equal(1, realizeCalls);
            Assert.Equal("cache/optimized.tex", refreshed.ModdedDictionary[(TextureGamePath, TextureHash)]);
        }

        [Fact]
        public async Task Awaited_texture_job_without_new_output_preserves_the_existing_projection()
        {
            var (session, workItem, initialResolution) = CreateResolvedTextureSession("cache/original.tex");
            var scheduled = new PairAssetOptimizationScheduleResult(
                [new PairAssetOptimizationWork(TextureHash, 3)], [], 0, 0);
            var realizeCalls = 0;

            var refreshed = await PairAwaitedTextureOptimization.RefreshAsync(session, initialResolution, scheduled,
                static (_, _) => Task.CompletedTask, static _ => 3,
                static _ => throw new InvalidOperationException("Metrics should not be invalidated"), (_, _) =>
                {
                    realizeCalls++;
                    return Task.FromResult(initialResolution);
                }, CancellationToken.None);

            Assert.Equal(0, realizeCalls);
            Assert.Equal(PairAssetResolutionStatus.Resolved, workItem.Status);
            Assert.Equal("cache/original.tex", refreshed.ModdedDictionary[(TextureGamePath, TextureHash)]);
        }

        [Fact]
        public async Task New_output_refreshes_every_object_path_for_that_hash_without_disturbing_other_hashes()
        {
            var sharedHash = TextureHash;
            var unchangedHash = new string('B', 64);
            var player = WorkItem(1, ObjectKind.Player, "chara/player/shared.tex", sharedHash);
            var pet = WorkItem(2, ObjectKind.Pet, "chara/pet/shared.tex", sharedHash);
            var companion = WorkItem(3, ObjectKind.Companion, "chara/companion/unchanged.tex", unchangedHash);
            var session = new PairAssetResolutionSession(Guid.NewGuid(), [player, pet, companion], new HashSet<string>(),
                new HashSet<string>());
            session.SetWorkItemState(player, PairAssetResolutionStatus.Resolved, "cache/player-original.tex");
            session.SetWorkItemState(pet, PairAssetResolutionStatus.Resolved, "cache/pet-original.tex");
            session.SetWorkItemState(companion, PairAssetResolutionStatus.Resolved, "cache/companion-original.tex");
            var initial = CaptureResolution(session);
            var scheduled = new PairAssetOptimizationScheduleResult([
                new PairAssetOptimizationWork(sharedHash, 3),
                new PairAssetOptimizationWork(unchangedHash, 7)
            ], [], 0, 0);
            var invalidated = new List<string>();

            var refreshed = await PairAwaitedTextureOptimization.RefreshAsync(session, initial, scheduled, (hashes, _) =>
            {
                Assert.Equal([sharedHash, unchangedHash], hashes);
                return Task.CompletedTask;
            }, hash => hash == sharedHash ? 4 : 7, invalidated.AddRange, (refreshSession, _) =>
            {
                Assert.Equal(PairAssetResolutionStatus.Missing, player.Status);
                Assert.Equal(PairAssetResolutionStatus.Missing, pet.Status);
                Assert.Equal(PairAssetResolutionStatus.Resolved, companion.Status);
                var duringRefresh = refreshSession.CreateResolvedModdedPathSnapshot();
                Assert.DoesNotContain(duringRefresh, entry => entry.Key.Hash == sharedHash);
                Assert.Equal("cache/companion-original.tex", duringRefresh[(companion.GamePath, unchangedHash)]);

                refreshSession.SetWorkItemState(player, PairAssetResolutionStatus.Resolved, "cache/player-optimized.tex");
                refreshSession.SetWorkItemState(pet, PairAssetResolutionStatus.Resolved, "cache/pet-optimized.tex");
                return Task.FromResult(CaptureResolution(refreshSession));
            }, CancellationToken.None);

            Assert.Equal([sharedHash], invalidated);
            Assert.Equal("cache/player-optimized.tex", refreshed.ModdedDictionary[(player.GamePath, sharedHash)]);
            Assert.Equal("cache/pet-optimized.tex", refreshed.ModdedDictionary[(pet.GamePath, sharedHash)]);
            Assert.Equal("cache/companion-original.tex", refreshed.ModdedDictionary[(companion.GamePath, unchangedHash)]);
        }

        [Theory]
        [InlineData(true, 0)]
        [InlineData(false, 1)]
        public void Only_asynchronous_texture_work_is_returned_for_post_apply_follow_up(bool texturesWereAwaited,
            int expectedTextureCount)
        {
            var textureWork = new PairAssetOptimizationWork(TextureHash, 1);
            var modelWork = new PairAssetOptimizationWork(new string('B', 64), 2);
            var scheduled = new PairAssetOptimizationScheduleResult([textureWork], [modelWork], 0, 0);

            var followUp = PairPostApplyOptimization.From(scheduled, texturesWereAwaited);

            Assert.Equal(expectedTextureCount, followUp.TextureWork.Count);
            Assert.Equal([modelWork], followUp.ModelWork);
        }

        [Theory]
        [InlineData(0, 0, (int)PairRedrawDecision.None)]
        [InlineData(1, 0, (int)PairRedrawDecision.DeferredSoftReapply)]
        [InlineData(0, 1, (int)PairRedrawDecision.HardRedraw)]
        [InlineData(1, 1, (int)PairRedrawDecision.HardRedraw)]
        public void Post_apply_optimization_chooses_redraw_from_completed_output_kind(int completedTextures,
            int completedModels, int expectedDecision)
        {
            Assert.Equal((PairRedrawDecision)expectedDecision,
                PairPostApplyOptimization.GetReplayRedrawDecision(completedTextures, completedModels));
        }

        private static (PairAssetResolutionSession Session, PairAssetResolutionWorkItem WorkItem, PairAssetResolutionResult
            Resolution) CreateResolvedTextureSession(string resolvedPath)
        {
            var workItem = new PairAssetResolutionWorkItem(1, ObjectKind.Player, TextureGamePath, TextureHash, string.Empty,
                PairAssetResolutionStatus.Resolved);
            var session = new PairAssetResolutionSession(
                Guid.NewGuid(), [workItem], new HashSet<string>(), new HashSet<string>());
            session.SetWorkItemState(workItem, PairAssetResolutionStatus.Resolved, resolvedPath);
            return (session, workItem, CaptureResolution(session));
        }

        private static PairAssetResolutionWorkItem WorkItem(int sequence, ObjectKind kind, string gamePath, string hash)
        {
            return new PairAssetResolutionWorkItem(sequence, kind, gamePath, hash, string.Empty,
                PairAssetResolutionStatus.Pending);
        }

        private static PairAssetResolutionResult CaptureResolution(PairAssetResolutionSession session)
        {
            return new PairAssetResolutionResult(session.CreateMissingCriticalReplacementSnapshot(),
                session.CreateResolvedModdedPathSnapshot(), session.GetMissingCriticalModCount(), 0,
                session.GetMissingForbiddenModCount(), session.GetMissingInvalidModCount());
        }
    }
}