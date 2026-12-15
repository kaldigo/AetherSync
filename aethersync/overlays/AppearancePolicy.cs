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
        RigOrShader(game) || game.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
        || SkinMaterial(game);

    private static bool SkinMaterial(string game) =>
        game.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)
        && (game.Contains("/obj/body/", StringComparison.OrdinalIgnoreCase)
            || game.Contains("/obj/face/", StringComparison.OrdinalIgnoreCase))
        && game.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

    // Penumbra may legitimately omit unused paths or return several bindings.
    // Require an observed, unambiguous conflicting binding on two samples.
    internal static Dictionary<string,string> Conflicts(
        IReadOnlyDictionary<string,string> expected, Dictionary<string,HashSet<string>>? loaded)
    {
        var conflicts = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (loaded is null) return conflicts;
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var materials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool reportsMaterials = false;
        foreach (var (source, paths) in loaded)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            foreach (var path in paths)
            {
                var game = path.Replace('\\','/');
                if (game.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
                {
                    reportsMaterials = true;
                    var part = game.IndexOf("/material/", StringComparison.OrdinalIgnoreCase);
                    if (part > 0) materials.Add(game[..part]);
                }
                if (!expected.TryGetValue(game, out var wanted)) continue;
                if (game.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                {
                    var part = game.IndexOf("/model/", StringComparison.OrdinalIgnoreCase);
                    if (part > 0) models.Add(game[..part]);
                }
                var actual = source.Replace('\\','/');
                if (string.Equals(actual, wanted.Replace('\\','/'), StringComparison.OrdinalIgnoreCase)
                    || !conflicts.TryAdd(game, actual))
                    ambiguous.Add(game);
            }
        }
        foreach (var game in ambiguous) conflicts.Remove(game);
        // Unused variants are normal. Only consider a missing skin binding
        // for a loaded model with NO material for its part, when Penumbra
        // actually reported materials elsewhere on this actor.
        if (reportsMaterials && models.Count != 0)
            foreach (var game in expected.Keys)
            {
                if (!SkinMaterial(game)) continue;
                var part = game.IndexOf("/material/", StringComparison.OrdinalIgnoreCase);
                if (part > 0 && models.Contains(game[..part]) && !materials.Contains(game[..part]))
                    conflicts.TryAdd(game, "<missing>");
            }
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

// Times are monotonic milliseconds. An unrelated patch joins a pending
// snapshot without moving its deadline.
internal sealed class AppearanceBatch(long started)
{
    private readonly long deadline = started + 1500;
    private long due = started;
    internal int Count { get; private set; }
    internal void Include(long now, bool appearance)
    {
        Count++;
        if (appearance) due = Math.Min(deadline, now + 750);
    }

    internal int Remaining(long now) => (int)Math.Max(0, due - now);
}
