using LightlessSync.PlayerData.Pairs;

namespace LightlessSync.Tests
{
    public sealed class PapRebuildArtifactLifetimeScenarioTests
    {
        [Fact]
        public void Applied_rebuilt_pap_survives_lookup_expiry_and_policy_reset_until_owning_lifetime_releases_it()
        {
            var root = CreateTestRoot();
            var now = new DateTime(2026, 7, 24, 12, 0, 0, DateTimeKind.Utc);
            var store = new PairPapRebuildArtifactStore(root, "pair", TimeSpan.FromHours(4), getUtcNow: () => now);

            try
            {
                var appliedPath = store.AllocatePath("content-key");
                File.WriteAllText(appliedPath, "first realization");
                store.Store("content-key", appliedPath);

                Assert.True(store.TryGet("content-key", out var cachedPath));
                Assert.Equal(appliedPath, cachedPath);

                now += TimeSpan.FromHours(5);

                Assert.False(store.TryGet("content-key", out _));
                Assert.True(File.Exists(appliedPath));

                var replacementPath = store.AllocatePath("content-key");
                File.WriteAllText(replacementPath, "later realization");
                store.Store("content-key", replacementPath);
                store.ClearLookups();

                Assert.True(File.Exists(appliedPath));
                Assert.True(File.Exists(replacementPath));

                store.Dispose();

                Assert.False(File.Exists(appliedPath));
                Assert.False(File.Exists(replacementPath));
            }
            finally
            {
                store.Dispose();
                DeleteTestRoot(root);
            }
        }

        [Fact]
        public void Retiring_an_old_handler_cannot_delete_a_replacement_handlers_rebuilt_pap()
        {
            var root = CreateTestRoot();
            var oldHandler = new PairPapRebuildArtifactStore(root, "same-pair", TimeSpan.FromHours(4));
            var replacementHandler = new PairPapRebuildArtifactStore(root, "same-pair", TimeSpan.FromHours(4));

            try
            {
                var oldPath = oldHandler.AllocatePath("content-key");
                var replacementPath = replacementHandler.AllocatePath("content-key");
                File.WriteAllText(oldPath, "old handler");
                File.WriteAllText(replacementPath, "replacement handler");
                oldHandler.Store("content-key", oldPath);
                replacementHandler.Store("content-key", replacementPath);

                Assert.NotEqual(Path.GetDirectoryName(oldPath), Path.GetDirectoryName(replacementPath));

                oldHandler.Dispose();

                Assert.False(File.Exists(oldPath));
                Assert.True(File.Exists(replacementPath));

                replacementHandler.Dispose();

                Assert.False(File.Exists(replacementPath));
            }
            finally
            {
                oldHandler.Dispose();
                replacementHandler.Dispose();
                DeleteTestRoot(root);
            }
        }

        [Fact]
        public void Stopping_one_plugin_process_cannot_delete_another_processes_live_rebuilt_pap()
        {
            var root = CreateTestRoot();
            var firstProcess = new PapRebuildArtifactProcessScope(root);
            var secondProcess = new PapRebuildArtifactProcessScope(root);
            var firstHandler = firstProcess.CreateStore("same-pair", TimeSpan.FromHours(4));
            var secondHandler = secondProcess.CreateStore("same-pair", TimeSpan.FromHours(4));

            try
            {
                var firstPath = firstHandler.AllocatePath("content-key");
                var secondPath = secondHandler.AllocatePath("content-key");
                File.WriteAllText(firstPath, "first process");
                File.WriteAllText(secondPath, "second process");
                firstHandler.Store("content-key", firstPath);
                secondHandler.Store("content-key", secondPath);

                var firstProcessDirectory = Directory.GetParent(Path.GetDirectoryName(firstPath)!)!.FullName;
                var secondProcessDirectory = Directory.GetParent(Path.GetDirectoryName(secondPath)!)!.FullName;
                Assert.NotEqual(firstProcessDirectory, secondProcessDirectory);

                firstProcess.Dispose();

                Assert.False(File.Exists(firstPath));
                Assert.True(File.Exists(secondPath));

                secondProcess.Dispose();

                Assert.False(File.Exists(secondPath));
            }
            finally
            {
                firstHandler.Dispose();
                secondHandler.Dispose();
                firstProcess.Dispose();
                secondProcess.Dispose();
                DeleteTestRoot(root);
            }
        }

        private static string CreateTestRoot()
        {
            var root = Path.Combine(Path.GetTempPath(), "lightless-pap-artifact-lifetime-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static void DeleteTestRoot(string root)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }
}