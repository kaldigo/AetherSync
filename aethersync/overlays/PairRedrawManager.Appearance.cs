using AetherSync.PlayerData.Handlers;
using AetherSync.PlayerData.Integrations;
using LightlessSync.API.Data.Enum;
using Microsoft.Extensions.Logging;

namespace AetherSync.PlayerData.Pairs;

internal sealed partial class PairRedrawManager
{
    private async Task VerifyAppearanceAsync(GameObjectHandler handler, PairApplyTargetContext context,
        Guid operation, CharacterSyncSnapshot snapshot,
        Dictionary<(string GamePath, string? Hash), string> mappings, CancellationToken token)
    {
        if (mappings.Count == 0) return;
        var expected = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in snapshot.GetFiles(PairChangeType.ModdedPaths, ObjectKind.Player))
        {
            if (replacement.FileSwapPath.Length != 0) continue;
            foreach (var game in replacement.GamePaths)
                if (AppearancePolicy.Verify(game) && mappings.TryGetValue((game, replacement.Hash), out var path)
                    && Path.IsPathFullyQualified(path))
                    expected[game] = path;
        }
        if (expected.Count == 0) return;

        async Task<Dictionary<string,string>> SampleAsync()
        {
            await dalamudUtil.WaitForFrameworkFramesAsync(2, token).ConfigureAwait(false);
            await ValidateAsync().ConfigureAwait(false);
            Dictionary<string,HashSet<string>>? loaded;
            try
            {
                loaded = await ipcManager.Penumbra.GetCharacterData(handler).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Penumbra resource verification unavailable");
                loaded = null;
            }
            await ValidateAsync().ConfigureAwait(false);
            var conflicts = AppearancePolicy.Conflicts(expected, loaded);
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("verify", () => new { operation, available = loaded != null,
                    conflicts = conflicts.Keys.Select(AppearanceTrace.Game).ToArray(),
                    missing = conflicts.Where(x => x.Value == "<missing>")
                        .Select(x => AppearanceTrace.Game(x.Key)).ToArray() });
            return conflicts;
        }

        Task ValidateAsync() => ExecutePlayerTargetEffectAsync(context,
            target => !dalamudUtil.IsZoning && target.Address == handler.Address
                && target.ObjectIndex == handler.ObjectIndex,
            "Actor changed during appearance verification", token);

        var first = await SampleAsync().ConfigureAwait(false);
        if (first.Count == 0) return;
        await Task.Delay(250, token).ConfigureAwait(false);
        if (!AppearancePolicy.Confirmed(first, await SampleAsync().ConfigureAwait(false)))
            return;

        // The planned redraw consumed the baseline. Re-enter only the guarded IPC
        // operation, never the verification loop or the application pipeline.
        AppearanceTrace.Record("corrective-redraw", () => new { operation });
        await ExecutePlayerRedrawAsync(handler, context, PairRedrawDecision.HardRedraw, operation, token)
            .ConfigureAwait(false);
        await Task.Delay(250, token).ConfigureAwait(false);
        var remaining = await SampleAsync().ConfigureAwait(false);
        if (remaining.Count > 0)
            logger.LogDebug("Appearance still has {Count} conflicting resources after one correction", remaining.Count);
    }
}
