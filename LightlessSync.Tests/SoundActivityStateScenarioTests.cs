using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Sound;

namespace LightlessSync.Tests
{
    public sealed class SoundActivityStateScenarioTests
    {
        private const string GamePath = "sound/example/shared.scd";
        private const string ResolvedPath = "z:/data/lightless/shared.scd";

        [Fact]
        public void Negative_snapshot_immediately_after_attributed_load_does_not_prevent_later_confirmation()
        {
            var state = CreateState();
            state.Register("Shu");
            var resolvedAt = new DateTime(2026, 8, 20, 22, 11, 55, DateTimeKind.Utc);

            Assert.True(state.ObserveLoad("Shu", ObjectKind.Player, GamePath, ResolvedPath, resolvedAt, out _));

            Assert.False(state.ApplyPlaybackSnapshot(new HashSet<string>(StringComparer.Ordinal),
                resolvedAt.AddMilliseconds(82)));
            var pending = Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Shu", resolvedAt.AddMilliseconds(82)));
            Assert.False(pending.IsCurrentlyPlaying);

            Assert.True(state.ApplyPlaybackSnapshot(new HashSet<string>([ResolvedPath], StringComparer.Ordinal),
                resolvedAt.AddMilliseconds(500)));
            Assert.True(Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Shu", resolvedAt.AddMilliseconds(500)))
                .IsCurrentlyPlaying);
        }

        [Fact]
        public void Another_pair_playing_the_same_resolved_file_does_not_resurrect_expired_activity()
        {
            var state = CreateState();
            state.Register("Ves");
            state.Register("Fal");

            var vesPlayedAt = new DateTime(2026, 8, 17, 19, 0, 0, DateTimeKind.Utc);
            for (var count = 0; count < 3; count++)
            {
                Assert.True(state.ObserveLoad("Ves", ObjectKind.Player, GamePath, ResolvedPath,
                    vesPlayedAt.AddMilliseconds(count * 100), out var observedCount));
                Assert.Equal(count + 1, observedCount);
            }

            Assert.True(state.ApplyPlaybackSnapshot(new HashSet<string>(StringComparer.Ordinal), vesPlayedAt.AddSeconds(2)));
            var falPlayedAt = vesPlayedAt.AddMinutes(1);
            Assert.Null(state.GetActivityFor("Ves", falPlayedAt));

            Assert.True(state.ObserveLoad("Fal", ObjectKind.Player, GamePath, ResolvedPath, falPlayedAt, out _));
            Assert.True(state.ApplyPlaybackSnapshot(new HashSet<string>([ResolvedPath], StringComparer.Ordinal),
                falPlayedAt.AddSeconds(1)));

            Assert.Null(state.GetActivityFor("Ves", falPlayedAt));
            var falActivity = Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Fal", falPlayedAt));
            Assert.True(falActivity.IsCurrentlyPlaying);
            Assert.Equal(falPlayedAt, falActivity.LastObservedAtUtc);
            Assert.Equal(1, falActivity.ObservedLoadCount);
        }

        [Fact]
        public void Allocated_native_entry_that_is_not_playing_does_not_keep_activity_current()
        {
            var state = CreateState();
            state.Register("Fal");
            var playedAt = new DateTime(2026, 8, 17, 19, 0, 0, DateTimeKind.Utc);
            Assert.True(state.ObserveLoad("Fal", ObjectKind.Player, GamePath, ResolvedPath, playedAt, out _));

            var activePaths = new HashSet<string>(StringComparer.Ordinal);
            Assert.True(SoundPlaybackPathSet.AddIfPlaying(activePaths, @"Z:\Data\Lightless\shared.scd", true));
            Assert.Contains(ResolvedPath, activePaths);

            var playingPaths = new HashSet<string>(StringComparer.Ordinal);
            Assert.False(SoundPlaybackPathSet.AddIfPlaying(playingPaths, @"Z:\Data\Lightless\shared.scd", false));
            var stoppedAt = playedAt.AddMinutes(2);
            Assert.True(state.ApplyPlaybackSnapshot(playingPaths, stoppedAt));

            var activity = Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Fal", stoppedAt.AddSeconds(29)));
            Assert.False(activity.IsCurrentlyPlaying);
            Assert.Equal(playedAt, activity.LastObservedAtUtc);
            Assert.Null(state.GetActivityFor("Fal", stoppedAt.AddSeconds(31)));
        }

        [Fact]
        public void Confirmed_playback_becomes_recent_when_absent_and_process_wide_evidence_cannot_resurrect_it()
        {
            var state = CreateState();
            state.Register("Fal");
            var resolvedAt = new DateTime(2026, 8, 20, 22, 11, 55, DateTimeKind.Utc);
            var matchingSnapshot = new HashSet<string>([ResolvedPath], StringComparer.Ordinal);

            Assert.True(state.ObserveLoad("Fal", ObjectKind.Player, GamePath, ResolvedPath, resolvedAt, out _));
            Assert.True(state.ApplyPlaybackSnapshot(matchingSnapshot, resolvedAt.AddMilliseconds(500)));
            Assert.True(Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Fal", resolvedAt.AddMilliseconds(500)))
                .IsCurrentlyPlaying);

            var stoppedAt = resolvedAt.AddSeconds(2);
            Assert.True(state.ApplyPlaybackSnapshot(new HashSet<string>(StringComparer.Ordinal), stoppedAt));
            Assert.False(Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Fal", stoppedAt)).IsCurrentlyPlaying);

            Assert.False(state.ApplyPlaybackSnapshot(matchingSnapshot, stoppedAt.AddSeconds(1)));
            Assert.False(Assert.IsType<PairSoundActivityInfo>(state.GetActivityFor("Fal", stoppedAt.AddSeconds(1)))
                .IsCurrentlyPlaying);
            Assert.Null(state.GetActivityFor("Fal", stoppedAt.AddSeconds(31)));
        }

        private static SoundActivityState<string> CreateState()
        {
            return new SoundActivityState<string>(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1500));
        }
    }
}