using AetherSync.PlayerData.Pairs;
using AetherSync.Utils;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

foreach (var path in new[] {"shader/sm5/shpk/SKIN.SHPK", "chara/xls/boneDeformer/human.pbd",
    "rig.sklb", "motion.PHYB", "hands.mdl", "chara/human/c0101/face/foo.tex"})
    Check(PairRedrawPathRules.IsFullRedrawPath(path), path);
foreach (var path in new[] {"skin.tex", "skin.mtrl", "other.shpk"})
    Check(!PairRedrawPathRules.IsFullRedrawPath(path), path);

Check(!AppearancePolicy.CanSkip(3, 3, true), "event before final mutation");
Check(!AppearancePolicy.CanSkip(3, 4, false), "index reuse");
Check(AppearancePolicy.CanSkip(3, 4, true), "duplicate request");

var gate = new AppearanceGate();
Check(gate.Sample(0, 100) == 0 && !AppearanceGate.Retry(0,0), "optional provider");
Check(gate.Sample(-1, 200) < 0 && gate.Sample(-1, 8199) < 0, "preparing");
Check(gate.Sample(-1, 8200) == 0 && gate.Sample(-1, 8700) == 0, "stalled provider");
Check(gate.Sample(2, 9000) == 2 && gate.Sample(-1, 9010) < 0, "recovery");
Check(ShapeChanged(), "publication changed mid-capture");
static bool ShapeChanged() => AppearanceGate.Retry(1,2) && AppearanceGate.Retry(1,-1)
    && !AppearanceGate.Retry(2,2);

var expected = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) { ["hand.mdl"] = @"C:\New.mdl" };
Dictionary<string,string> Observe(params string[] paths) => AppearancePolicy.Conflicts(expected,
    paths.ToDictionary(path => path, _ => new HashSet<string>{"HAND.MDL"}));
Check(Observe().Count == 0 && Observe("c:/new.mdl").Count == 0, "missing or matching");
Check(Observe("old", "other").Count == 0 && Observe("old", "C:/NEW.mdl").Count == 0, "ambiguous");
Check(!AppearancePolicy.Confirmed(Observe("old"), Observe("other")), "transient mismatch");
Check(AppearancePolicy.Confirmed(Observe("old"), Observe("OLD")), "persistent mismatch");
Console.WriteLine("Appearance capture, redraw and verification tests passed.");
ReuseTests.Run();
