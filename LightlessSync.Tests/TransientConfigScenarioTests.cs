using Dalamud.Game.ClientState.Objects.Enums;
using LightlessSync.LightlessConfiguration.Configurations;
using System.Text.Json;

namespace LightlessSync.Tests
{
    public sealed class TransientConfigScenarioTests
    {
        private static readonly TransientConfig.MinionOrMountIdentity Campfire = new((byte)ObjectKind.Companion, 3154);
        private static readonly TransientConfig.MinionOrMountIdentity OtherMinion = new((byte)ObjectKind.Companion, 3155);
        private static readonly TransientConfig.MinionOrMountIdentity Mount = new((byte)ObjectKind.Mount, 71);

        [Fact]
        public void Replacing_an_identity_clears_only_that_native_kind()
        {
            var config = new TransientConfig.TransientPlayerConfig();

            Assert.True(config.ReplaceMinionOrMountIdentity(Campfire));
            Assert.Equal(1,
                config.AddMinionOrMountPaths(Campfire, ["CHARA\\MONSTER\\M8373\\OBJ\\BODY\\B0001\\VFX\\EFF\\VM0001.AVFX"]));

            Assert.False(config.ReplaceMinionOrMountIdentity(Campfire));
            Assert.True(config.TryGetMinionOrMountPaths(Campfire, out var retained));
            Assert.Single(retained);

            Assert.True(config.ReplaceMinionOrMountIdentity(Mount));
            Assert.True(config.AddMinionOrMountPaths(Mount, ["chara/mount.avfx"]) > 0);
            Assert.True(config.TryGetMinionOrMountPaths(Campfire, out retained));
            Assert.Single(retained);

            Assert.True(config.ReplaceMinionOrMountIdentity(OtherMinion));
            Assert.False(config.TryGetMinionOrMountPaths(Campfire, out _));
            Assert.True(config.TryGetMinionOrMountPaths(OtherMinion, out var otherMinionPaths));
            Assert.Empty(otherMinionPaths);
            Assert.True(config.TryGetMinionOrMountPaths(Mount, out var mountPaths));
            Assert.Equal(["chara/mount.avfx"], mountPaths);
        }

        [Fact]
        public void Stale_identity_cannot_add_or_remove_current_paths()
        {
            var config = new TransientConfig.TransientPlayerConfig();
            config.ReplaceMinionOrMountIdentity(Campfire);
            config.AddMinionOrMountPaths(Campfire, ["chara/campfire.avfx"]);
            config.ReplaceMinionOrMountIdentity(OtherMinion);
            config.AddMinionOrMountPaths(OtherMinion, ["chara/other-minion.avfx"]);

            Assert.Equal(0, config.AddMinionOrMountPaths(Campfire, ["chara/late.avfx"]));
            Assert.Equal(0, config.RemoveMinionOrMountPaths(Campfire, ["chara/other-minion.avfx"]));
            Assert.True(config.TryGetMinionOrMountPaths(OtherMinion, out var paths));
            Assert.Equal(["chara/other-minion.avfx"], paths);
        }

        [Fact]
        public void Updating_paths_publishes_a_new_consistent_cache_value()
        {
            var config = new TransientConfig.TransientPlayerConfig();
            config.ReplaceMinionOrMountIdentity(Campfire);
            var empty = config.MinionOrMountCaches[Campfire.ObjectKind];

            config.AddMinionOrMountPaths(Campfire, ["chara/campfire.avfx"]);
            var populated = config.MinionOrMountCaches[Campfire.ObjectKind];

            Assert.NotSame(empty, populated);
            Assert.Empty(empty.GamePaths);
            Assert.Equal(["chara/campfire.avfx"], populated.GamePaths);

            config.RemoveMinionOrMountPaths(Campfire, ["chara/campfire.avfx"]);
            var removed = config.MinionOrMountCaches[Campfire.ObjectKind];

            Assert.NotSame(populated, removed);
            Assert.Equal(["chara/campfire.avfx"], populated.GamePaths);
            Assert.Empty(removed.GamePaths);
        }

        [Fact]
        public void Minion_or_mount_paths_are_normalized_and_deduplicated()
        {
            var config = new TransientConfig.TransientPlayerConfig
            {
                MinionOrMountCaches =
                {
                    [Campfire.ObjectKind] = new TransientConfig.MinionOrMountTransientCache
                    {
                        DataId = Campfire.DataId,
                        GamePaths =
                        [
                            "CHARA\\MONSTER\\CAMPFIRE.AVFX",
                            "chara/monster/campfire.avfx",
                            "",
                            "Chara/Monster/Other.AVFX"
                        ]
                    }
                }
            };

            Assert.True(config.NormalizePaths(out var removed));
            Assert.Equal(2, removed);
            Assert.True(config.TryGetMinionOrMountPaths(Campfire, out var paths));
            Assert.Equal(["chara/monster/campfire.avfx", "chara/monster/other.avfx"], paths);
        }

        [Fact]
        public void Existing_v3_config_loads_with_an_empty_additive_cache()
        {
            const string json = """
                                {
                                  "TransientConfigs": {
                                    "Alice_42": {
                                      "GlobalPersistentCache": [],
                                      "JobSpecificCache": {},
                                      "JobSpecificPetCache": {}
                                    }
                                  },
                                  "Version": 3
                                }
                                """;

            var config = JsonSerializer.Deserialize<TransientConfig>(json)!;
            var player = config.TransientConfigs["Alice_42"];

            Assert.NotNull(player.MinionOrMountCaches);
            Assert.Empty(player.MinionOrMountCaches);
        }

        [Fact]
        public void Identity_and_paths_survive_json_round_trip()
        {
            var original = new TransientConfig
            {
                TransientConfigs = { ["Alice_42"] = new TransientConfig.TransientPlayerConfig() }
            };
            var player = original.TransientConfigs["Alice_42"];
            player.ReplaceMinionOrMountIdentity(Campfire);
            player.AddMinionOrMountPaths(Campfire, ["chara/campfire.avfx"]);

            var roundTripped = JsonSerializer.Deserialize<TransientConfig>(JsonSerializer.Serialize(original))!;
            var restored = roundTripped.TransientConfigs["Alice_42"];

            Assert.True(restored.TryGetMinionOrMountPaths(Campfire, out var paths));
            Assert.Equal(["chara/campfire.avfx"], paths);
        }
    }
}