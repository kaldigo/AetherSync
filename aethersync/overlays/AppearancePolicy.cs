namespace AetherSync.PlayerData.Pairs;

internal static class AppearancePolicy
{
    // Skin shader changes can be the only change in an appearance update.
    internal static bool RigOrShader(string game) =>
        game.Equals("shader/sm5/shpk/skin.shpk", StringComparison.OrdinalIgnoreCase)
        || game.EndsWith(".pbd", StringComparison.OrdinalIgnoreCase)
        || game.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase)
        || game.EndsWith(".phyb", StringComparison.OrdinalIgnoreCase);

    internal static bool Verify(string game) =>
        RigOrShader(game) || game.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);

    // Penumbra may legitimately omit unused paths or return several bindings.
    // Require an observed, unambiguous conflicting binding on two samples.
    internal static Dictionary<string,string> Conflicts(
        IReadOnlyDictionary<string,string> expected, Dictionary<string,HashSet<string>>? loaded)
    {
        var conflicts = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (loaded is null) return conflicts;
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, paths) in loaded)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            foreach (var path in paths)
            {
                var game = path.Replace('\\','/');
                if (!expected.TryGetValue(game, out var wanted)) continue;
                var actual = source.Replace('\\','/');
                if (string.Equals(actual, wanted.Replace('\\','/'), StringComparison.OrdinalIgnoreCase)
                    || !conflicts.TryAdd(game, actual))
                    ambiguous.Add(game);
            }
        }
        foreach (var game in ambiguous) conflicts.Remove(game);
        return conflicts;
    }

    internal static bool Confirmed(Dictionary<string,string> first, Dictionary<string,string> second) =>
        first.Any(pair => second.TryGetValue(pair.Key, out var next)
            && string.Equals(pair.Value, next, StringComparison.OrdinalIgnoreCase));

    internal static bool CanSkip(long baseline, long latest, bool exactActor) =>
        exactActor && latest > baseline;
}

// Read only on the framework thread. Missing or stalled AF must never permanently
// block conventional Penumbra capture. Zero denotes no participating provider.
internal sealed class AppearanceGate
{
    private long? _waitingSince;
    internal long Sample(long value, long now)
    {
        if (value >= 0)
        {
            _waitingSince = null;
            return value;
        }
        _waitingSince ??= now;
        return now - _waitingSince.Value >= 8000 ? 0 : -1;
    }

    internal static bool Retry(long before, long after) =>
        before < 0 || after < 0 || before != after;
}
