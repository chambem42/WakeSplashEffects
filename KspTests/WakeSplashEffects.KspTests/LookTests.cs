using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using KspTest;
using UnityEngine;

namespace WakeSplashEffects.KspTests
{
    /// <summary>
    /// How the splash and the wake look, as numbers checked against a baseline, and as pictures for a person to compare
    /// between builds (tools/look-compare.py puts two runs side by side). The numbers come from what the mod draws, not
    /// from the screen: its particles (how many of each kind, how high and how far they go) and the textures it draws on
    /// the sea (the wave sim's height and foam, and with Scatterer the foam map painted on its ocean), so they hold
    /// across GPUs and particle seeds where a screenshot diff would not. But one, the splash's foam on screen
    /// (ScreenFoam), with a wider band: a drawing gone wrong with the particles right shows only there.
    /// </summary>
    public static class LookTests
    {
        // Each metric's expected value by setup (Setup: the ocean, and whether drawn -batchmode, which draws no frames but
        // the screenshots), from look-baseline.txt, built into the assembly. Its particles differ by setup (the painted
        // foam lives longer), so a setup not there is recorded, not checked. Tolerance: Tol. record=N remakes a setup's
        // section: the mean of N passes.
        private const string BaselineFile = "look-baseline.txt";

        /// <summary>The baseline file's sections: setup -> metric -> value.</summary>
        private static Dictionary<string, Dictionary<string, double>> ParseBaseline(string text)
        {
            var all = new Dictionary<string, Dictionary<string, double>>();
            Dictionary<string, double> cur = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                    continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    all[line.Substring(1, line.Length - 2)] = cur = new Dictionary<string, double>();
                    continue;
                }
                int eq = line.LastIndexOf('=');
                if (cur == null || eq < 0 || !double.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    throw new FormatException($"{BaselineFile}: not a [setup] or a metric = value: {line}");
                cur[line.Substring(0, eq).Trim()] = value;
            }
            return all;
        }

        private static string BuiltInBaseline()
        {
            using (Stream s = typeof(LookTests).Assembly.GetManifestResourceStream(BaselineFile))
            {
                if (s == null)
                    throw new FileNotFoundException($"{BaselineFile} not built into the test assembly");
                using (var r = new StreamReader(s))
                    return r.ReadToEnd();
            }
        }

        // the source tree's look-baseline.txt, which record writes (its path baked in at build)
        private static string SourceBaselinePath() =>
            typeof(LookTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "LookBaseline")?.Value;

        /// <summary>The text with setup's section (its [setup] line up to the next section) replaced by section, or section added at the end.</summary>
        private static string WithSection(string text, string setup, IList<string> section)
        {
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            List<string> lines = text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
            int start = lines.FindIndex(l => l.Trim() == "[" + setup + "]");
            if (start < 0)
            {
                lines.Add("");
                lines.AddRange(section);
            }
            else
            {
                int end = lines.FindIndex(start + 1, l => l.Trim().StartsWith("["));
                if (end < 0)
                    end = lines.Count;
                while (end > start + 1 && lines[end - 1].Trim().Length == 0)   // (the blank line before the next one kept)
                    end--;
                lines.RemoveRange(start, end - start);
                lines.InsertRange(start, section);
            }
            return string.Join(nl, lines) + nl;
        }

        /// <summary>Replaces setup's section of the file at path (locked while it does: setups may be recorded side by side).</summary>
        private static void WriteSection(string path, string setup, IList<string> section)
        {
            for (int tries = 0; ; tries++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        string text;
                        using (var r = new StreamReader(fs, new UTF8Encoding(false), true, 4096, leaveOpen: true))
                            text = r.ReadToEnd();
                        byte[] bytes = new UTF8Encoding(false).GetBytes(WithSection(text, setup, section));
                        fs.SetLength(0);
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    return;
                }
                catch (IOException) when (tries < 50 && File.Exists(path))
                {
                    System.Threading.Thread.Sleep(200);
                }
            }
        }

        // a kind's height and reach measured only when this many of it are alive (a few dozen stragglers' extremes vary
        // too much from run to run)
        private const int MinAlive = 100;

        // how far a metric may stray from its baseline b: 35% of it (heights 75% and the splash's sheet 50%: windowed, about one
        // splash in three throws a sheet a third bigger and half again as high), and at least a floor
        // in its own units (particles 30, metres 1, sim metres 0.005, shares 0.02), so small values do not fail on noise; the
        // heights 3 s after the splash 2 m (by then its cloud has settled on the water: a late plume's top, a metre either way)
        // recorded, not checked: the wave sim's single highest cell (a slam of the hull or the capsule puts one cell at 2-3 times
        // its usual: the wake's 0.6 to 1.9 m in CI on one runner); its rms holds the waves' size
        // and how a craft moved (" motion ": FAR's water model's, not this mod's)
        private static bool Unchecked(string name) => name.Contains(" sim peak ") || name.Contains(" motion ");

        private static double Tol(string name, double b)
        {
            // (on screen: the drawing's, which differs by GPU)
            double rel = name.EndsWith(" top m") ? 0.75 : name.EndsWith(" on screen") || name.StartsWith("splash") && name.Contains(" sheet ") ? 0.5 : 0.35;
            double floor = name.StartsWith("splash 3s") && name.EndsWith(" top m") ? 2
                : name.EndsWith(" alive") || name.EndsWith(" made") ? 30
                : name.Contains(" sim ") && name.EndsWith(" m") ? 0.005
                : name.EndsWith(" m") ? 1
                : 0.02;
            return Math.Max(rel * Math.Abs(b), floor);
        }

        private static string Setup()
        {
            Assembly sc = AssemblyLoader.loadedAssemblies.FirstOrDefault(a => a.name == "Scatterer")?.assembly;
            return (sc == null ? "stock" : "Scatterer " + sc.GetName().Version.ToString(2)) + (Application.isBatchMode ? ", batchmode" : ", windowed");
        }

        // ---- the tests. Each a pass (record=N: N passes, back at its start between them) whose metrics are checked against
        // its section of look-baseline.txt, "[test: setup]"; written to Look/look-FILE.csv (every metric, its band and
        // whether it is in it), its pictures to Look/ and its clips to Look/clip-NAME/ (the first pass's), named after it.
        // The frame rate held at fps (default 50) game frames a game second, as the particles' emission depends on it.
        // With Scatterer, run them windowed: -batchmode draws the cameras only for the screenshots and clips, so nothing
        // is painted on its sea. record=N (after a change meant to alter the look): the mean of N passes written as the
        // test's section of look-baseline.txt in the source tree (and to Look/look-baseline-FILE.txt); then it fails only
        // on nothing drawn.

        /// <summary>
        /// An Apollo-size capsule (crafts/Splash Apollo Pod.craft; 4 t: mass param) dropped from 20 m (dropHeight) onto the
        /// sea at noon, hanging as under its parachutes (capsuleTilt, capsuleTiltAzimuth, capsuleCoM: Splash_ApolloPodDrops'),
        /// watched from 30 m off, 8 deg down: its particles at 0.5, 1 and 3 s after it reaches the water, the wave sim and
        /// foam map round the spot at 3 s, a screenshot at each; the foam on the sea round it at 3 and 6 s (SeaFoam);
        /// clip-splash. Its motion replayed, motions/apollo.motion (LookMotion)
        /// </summary>
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Splash Apollo Pod", CraftDir = "VAB", LaunchSite = "LaunchPad", TimeoutSec = 1800)]
        public static IEnumerator Look_ApolloPodSplash(TestContext ctx) =>
            Run(ctx, nameof(Look_ApolloPodSplash), "apollo", ApolloPodPass,
                (pc, which) => Assert.True(Over(pc.Metrics, "splash spray made", 0), "the splash made spray" + which));

        /// <summary>
        /// A small boat's hull (crafts/NACA 11-A.craft, a flying boat's, 5 t: hullMass, hullCgFwd, hullCgHeight) put on the
        /// water and pushed ahead at 6 m/s (driveSpeed) for 20 s (driveSec), its heading held, free to heave, trim and roll:
        /// its particles and the sea behind it (foam trail, the sim's waves), shot from high behind it and low beside it;
        /// clip-wake (from high behind) and clip-wake-side (its spray from low beside).
        /// </summary>
        // (CI's Linux runner: over 10 min, its frames pinned at 50 a game second and the 1080 px clip)
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = HullCraft, CraftDir = "SPH", LaunchSite = "Runway", TimeoutSec = 2400)]
        public static IEnumerator Look_Naca11AHull(TestContext ctx) =>
            Run(ctx, nameof(Look_Naca11AHull), "naca11a", NacaPass, (pc, which) =>
            {
                Assert.True(Over(pc.Metrics, "wake foam trail m", 5), "the wake left a foam trail" + which);
                Assert.True(Over(pc.Metrics, "wake sim rms behind m", 0), "the wave sim made waves behind it" + which);
                if (pc.Painted)
                    Assert.True(pc.FoamMapSeen, "with Scatterer: the wake's foam painted on its ocean (a foam map drawn)" + which);
            });

        /// <summary>
        /// A submarine's emergency surfacing, as Splash_SubmarineSurfacing's default (crafts/Splash Submarine.craft, DARPA
        /// SUBOFF's hull, 85.8 m long: neutral 40 m down at 8 m/s, its main ballast blown, the bow out first), watched abeam from
        /// 160 m: its particles 1, 3 and 6 s after its bow breaks the surface, round the point it was aimed at, the wave sim
        /// there at 6 s; how it came up recorded (FAR's), checked only for a breach (20 deg nose up or more); clip-sub from
        /// just before the bow breaks the surface. Its motion replayed, motions/sub.motion (LookMotion)
        /// </summary>
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Splash Submarine", CraftDir = "VAB", LaunchSite = "LaunchPad", TimeoutSec = 2400)]
        public static IEnumerator Look_SubmarineSurfacing(TestContext ctx) =>
            Run(ctx, nameof(Look_SubmarineSurfacing), "sub", SubPass,
                (pc, which) =>
                {
                    Assert.True(Over(pc.Metrics, "sub motion pitch max deg", 20), "it came up bow first, 20 deg or more nose up (else no breach to look at)" + which);
                    Assert.True(Over(pc.Metrics, "sub spray made", 0), "the surfacing made spray" + which);
                });

        /// <summary>
        /// The stock Stearwing A300 airliner ditching as FAR's Ditch_GearAndEnginesDrag does, a pilot's ditch: 10 deg nose up,
        /// flaps 3, gear down, engines idle, 10% of its fuel, 28 t (its dry mass x0.6: the stock Stearwing cannot hold itself
        /// up below ~80 m/s), its lowest point 0.3 m over the water at 65 m/s, sinking 1.5 m/s (a300Speed, a300Pitch, a300Sink,
        /// a300Height, a300Fuel, a300Mass, a300Flaps, a300Gear=up). It runs about 4 fuselage lengths, as FAR's own (132 m at
        /// 5.6 g, 2026-12-27) and NASA TM X-2445's trimmed transport (3-6 lengths, about 3 g). Dropped from 3 m at 55 m/s, 6 deg
        /// and its full 54 t, gear up, it pitched over as it fell, its nacelles in first at 9 m/s down, their bottoms failed
        /// (FAR's bottom failure, since c4b53604): 1 length at 10-14 g. The camera following it 70 m off (a300CamDistance). Its particles 0.5 and 1 s after it touches the water, the
        /// wave sim round it 8 s after, stopped (a300SimAt; where the sim reaches), its foam trail after 20 s (a300Watch); how it ran recorded (not checked: FAR's): touchdown, how far it ran on, its
        /// pitch and how fast its nose went down, its bounces, the parts it lost and its fastest part; clip-a300. Checked: it
        /// stays whole, no part faster than 1.5 x its speed (a kraken: FAR 0.17.0.4's wet wings flung the Concorde's apart). Its motion
        /// replayed, motions/a300.motion (LookMotion; motion=physics: FAR's, live)
        /// </summary>
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Stearwing A300", CraftDir = "SPH", LaunchSite = "Runway", TimeoutSec = 2400)]
        public static IEnumerator Look_A300Ditching(TestContext ctx) =>
            Run(ctx, nameof(Look_A300Ditching), "a300", pc => DitchPass(pc, A300),
                (pc, which) => Assert.True(Over(pc.Metrics, "a300 motion touch s", -1), "it touched the water" + which));

        /// <summary>
        /// A delta: FAR's real-aircraft Concorde (crafts/Concorde.craft: B9 Procedural Wings, a Procedural Parts spine
        /// fuselage and nacelles, AJE Olympus engines, Kerbal Foundries gear), gear up, 10% of its fuel, 95 t in all (its dry mass scaled),
        /// ditching nose high at 78 m/s, 11 deg nose up, sinking 1.5 m/s, its lowest point (its tail) 3 m over the water
        /// (concordeSpeed, concordePitch, concordeFuel, concordeMass, ...): its tail in first, then its nose down into
        /// the water. As FAR's Ditch_GearAndEnginesDrag ditched it on Dec 6 2026 (gear up, flaps 0, no pilot), when it threw
        /// up tall spray. As Look_A300Ditching, the camera 120 m off; clip-concorde. Its motion replayed, motions/concorde.motion
        /// (LookMotion)
        /// </summary>
        [UITest(Kind = "Check", Mods = ConcordeMods, StartsAt = StartState.Flight, Craft = "Concorde", CraftDir = "SPH", LaunchSite = "Runway", TimeoutSec = 2400)]
        public static IEnumerator Look_ConcordeDitching(TestContext ctx) =>
            Run(ctx, nameof(Look_ConcordeDitching), "concorde", pc => DitchPass(pc, Concorde),
                (pc, which) => Assert.True(Over(pc.Metrics, "concorde motion touch s", -1), "it touched the water" + which));

        // ---- a part of a craft going into open water after another part has gone in: its own splash, not the first's (the
        // mod cuts a later part's to a third, thrown the first's way, where the first has parted the water for it: a pod
        // after its heat shield)

        /// <summary>
        /// Look_A300Ditching banked 45 deg (a300tipBank), the wing toward the camera down: that wingtip in first, then the
        /// rest of the plane (a wing's length off) as it slews round; the camera 90 m off; its particles 0.5, 1 and 2 s
        /// after it touches the water. When its parts went in: "parts in". clip-a300tip. Its motion replayed,
        /// motions/a300tip.motion (LookMotion)
        /// </summary>
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Stearwing A300", CraftDir = "SPH", LaunchSite = "Runway", TimeoutSec = 2400)]
        public static IEnumerator Look_A300WingtipDitching(TestContext ctx) =>
            Run(ctx, nameof(Look_A300WingtipDitching), "a300tip", pc => DitchPass(pc, A300Tip),
                (pc, which) => Assert.True(Over(pc.Metrics, "a300tip motion touch s", -1), "it touched the water" + which));

        /// <summary>
        /// The stock Gull, a seaplane on two floats, landing as a pilot would set one down: 30 m/s, 6 deg nose up, sinking
        /// 1 m/s, flaps 2, half its fuel, banked 4 deg (gull...), so one float touches a moment before the other; the
        /// camera 40 m off. Its particles 0.5, 1 and 2 s after it touches the water. clip-gull. Its motion
        /// replayed, motions/gull.motion (LookMotion)
        /// </summary>
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Gull", CraftDir = "SPH", LaunchSite = "Runway", TimeoutSec = 2400)]
        public static IEnumerator Look_GullFloatLanding(TestContext ctx) =>
            Run(ctx, nameof(Look_GullFloatLanding), "gull", pc => DitchPass(pc, Gull),
                (pc, which) => Assert.True(Over(pc.Metrics, "gull motion touch s", -1), "it touched the water" + which));

        /// <summary>
        /// A spent first stage (crafts/Splash Booster.craft: four 10 m tanks, 40 m long, 3.7 m across; 25 t, 35% of it in
        /// its bottom tank, as engines) falling tail first, 45 deg off the vertical, 12 m/s down, 4 m/s along, and tipping
        /// on at 0.5 rad/s (booster...): its tail in, then its tanks slapping down one after another along 40 m within a
        /// second; the camera 130 m off. Its particles 0.5, 1 and 2 s after it touches the water. clip-booster. Its motion
        /// replayed, motions/booster.motion (LookMotion)
        /// </summary>
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Splash Booster", CraftDir = "VAB", LaunchSite = "LaunchPad", TimeoutSec = 2400)]
        public static IEnumerator Look_BoosterTopple(TestContext ctx) =>
            Run(ctx, nameof(Look_BoosterTopple), "booster", pc => DitchPass(pc, Booster),
                (pc, which) => Assert.True(Over(pc.Metrics, "booster motion touch s", -1), "it touched the water" + which));

        // the Concorde's mods: its wings B9 Procedural Wings, its engines AJE, its gear Kerbal Foundries (its fuselage
        // CustomProceduralParts; its parts as FAR's tests make them, mods/WakeSplashEffectsTests/Concorde.cfg)
        internal const string ConcordeMods = SplashTests.Mods + ";B9-PWings-Fork;AdvancedJetEngine;KerbalFoundriesContinued";

        /// <summary>One pass's state: its metrics (M adds one), where it writes, whether it is the first.</summary>
        private sealed class PassCtx
        {
            public TestContext Ctx;
            public string OutDir, Shot;
            public bool First, Painted, FoamMapSeen;
            public int Pass;
            public readonly List<(string name, double value)> Metrics = new List<(string name, double value)>();
            // heights and reaches not measured as too few were alive (under MinAlive, or in under half the looks)
            public readonly HashSet<string> Thin = new HashSet<string>();
            public void M(string name, double value) => Metrics.Add((name, value));
            public void Skip(string tag, string kind)
            {
                Thin.Add($"{tag} {kind} top m");
                Thin.Add($"{tag} {kind} reach m");
            }
        }

        private static IEnumerator PassAndCheck(PassCtx pc, Func<PassCtx, IEnumerator> pass, Action<PassCtx, string> check, string which)
        {
            yield return pass(pc);
            check(pc, which);
        }

        // e run as the test runner runs it (what it yields that is itself an IEnumerator run in turn), a throw anywhere in it
        // caught and handed to fail, the rest of it dropped
        private static IEnumerator Guarded(IEnumerator e, Action<Exception> fail)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(e);
            while (stack.Count > 0)
            {
                IEnumerator top = stack.Peek();
                bool moved;
                try
                {
                    moved = top.MoveNext();
                }
                catch (Exception x)
                {
                    while (stack.Count > 0)
                        try { (stack.Pop() as IDisposable)?.Dispose(); } catch { }
                    fail(x is TargetInvocationException && x.InnerException != null ? x.InnerException : x);
                    yield break;
                }
                if (!moved)
                {
                    stack.Pop();
                    continue;
                }
                if (top.Current is IEnumerator nested)
                    stack.Push(nested);
                else
                    yield return top.Current;
            }
        }

        private static bool Over(List<(string name, double value)> m, string name, double x) => m.Any(e => e.name == name && e.value > x);

        /// <summary>A look test: its passes, then their metrics against its baseline section (recording: the new one).</summary>
        private static IEnumerator Run(TestContext ctx, string test, string file, Func<PassCtx, IEnumerator> pass, Action<PassCtx, string> check)
        {
            string outDir = Path.Combine(ctx.ResultsDir, "Look");
            Directory.CreateDirectory(outDir);
            int passes = (int)ctx.ParamDouble("record", 0);
            bool record = passes > 0;
            passes = Math.Max(1, passes);
            bool scatterer = AssemblyLoader.loadedAssemblies.Any(a => a.name == "Scatterer");
            // (the foam map is painted only as Scatterer draws its sea, and -batchmode draws the cameras only for screenshots:
            // with Scatterer, run it windowed)
            bool painted = scatterer && !Application.isBatchMode;
            ctx.Record("setup", !scatterer ? "KSP's ocean (no foam map)" : painted ? "Scatterer's ocean" : "Scatterer's ocean, -batchmode: the foam map not checked (run windowed)");
            string setup = test + ": " + Setup();

            var runs = new List<List<(string name, double value)>>();
            HashSet<string> thin = null;
            Exception failed = null;
            for (int p = 1; p <= passes && failed == null; p++)
            {
                if (p > 1)
                    yield return Nav.Restart(ctx);
                var pc = new PassCtx { Ctx = ctx, OutDir = outDir, Shot = p > 1 ? $"pass {p} " : "", First = p == 1, Pass = p, Painted = painted };
                yield return Guarded(PassAndCheck(pc, pass, check, passes > 1 ? $" (pass {p})" : ""), e => failed = e);
                if (failed == null)
                {
                    runs.Add(pc.Metrics);
                    thin ??= pc.Thin;
                }
            }
            // (back to its launch, a pass failed or not: left as a pass ends, KSP's save on the way to the next test's craft
            // threw in Vessel.OnSaveFlightState - after the A300, then after the capsule, every vessel saving alone without
            // fault - and every later test in the session stuck; left from its launch it saves)
            yield return Nav.Restart(ctx);
            if (failed != null)
                ExceptionDispatchInfo.Capture(failed).Throw();

            // the metrics (recording: their mean over the passes, those measured in every pass), each against its setup's
            // baseline (recording: the new one)
            List<(string name, double value)> measured;
            Dictionary<string, double> expected;
            if (record)
            {
                double Value(List<(string name, double value)> run, string name) => run.First(m => m.name == name).value;
                measured = runs[0].Select(m => m.name).Where(n => runs.All(r => r.Any(m => m.name == n)))
                                  .Select(n => (n, runs.Average(r => Value(r, n)))).ToList();
                expected = measured.Where(m => !Unchecked(m.name)).ToDictionary(m => m.name, m => double.Parse(Fmt(m.value), CultureInfo.InvariantCulture));
                IEnumerable<string> widest = measured.Where(m => !Unchecked(m.name)).Select(m => (m.name, w: runs.Max(r => Math.Abs(Value(r, m.name) - m.value)) / Tol(m.name, m.value)))
                                                     .OrderByDescending(x => x.w).Take(3).Select(x => $"{x.name} {x.w:F2}");
                var section = new List<string>
                {
                    $"[{setup}]",
                    $"# the mean of {passes} passes (record={passes}), {DateTime.Now:yyyy-MM-dd}; the widest pass against its tolerance: {string.Join(", ", widest)}",
                };
                section.AddRange(measured.Where(m => !Unchecked(m.name)).Select(m => $"{m.name} = {Fmt(m.value)}"));
                string copy = Path.Combine(outDir, $"look-baseline-{file}.txt"), src = SourceBaselinePath();
                File.WriteAllText(copy, WithSection(BuiltInBaseline(), setup, section));
                if (src != null && File.Exists(src))
                {
                    WriteSection(src, setup, section);
                    ctx.Record("baseline", $"{setup}: {measured.Count} metrics recorded, the mean of {passes} passes, to {src}");
                }
                else
                    ctx.Record("baseline", $"{setup}: {measured.Count} metrics recorded, the mean of {passes} passes, to {copy} (no source tree here: copy its section into {BaselineFile})");
                ctx.Record("baseline spread", string.Join(", ", widest));
                // (the widest three's value in each pass)
                ctx.Record("baseline spread passes", string.Join("; ", widest.Select(w => w.Substring(0, w.LastIndexOf(' '))).Select(n => $"{n}: {string.Join(" / ", runs.Select(r => Fmt(Value(r, n))))}")));
            }
            else
            {
                measured = runs[0];
                ParseBaseline(BuiltInBaseline()).TryGetValue(setup, out expected);
                expected?.Keys.Where(Unchecked).ToList().ForEach(k => expected.Remove(k));
                ctx.Record("baseline", expected != null ? $"{setup}: {expected.Count} metrics checked" : $"{setup}: no baseline, recorded only");
            }
            var csv = new StringBuilder("metric,value,low,high,ok\n");
            var off = new List<string>();
            foreach ((string name, double value) in measured)
            {
                string lo = "", hi = "", ok = "";
                if (expected != null && expected.TryGetValue(name, out double b))
                {
                    double t = Tol(name, b);
                    (double l, double h) = (b - t, b + t);
                    lo = l.ToString("G4", CultureInfo.InvariantCulture);
                    hi = h.ToString("G4", CultureInfo.InvariantCulture);
                    bool good = value >= l && value <= h;
                    ok = good ? "yes" : "NO";
                    if (!good)
                        off.Add($"{name} {value:G4} (expected {l:G4} to {h:G4})");
                }
                csv.Append(name).Append(',').Append(value.ToString("G6", CultureInfo.InvariantCulture)).Append(',').Append(lo).Append(',').Append(hi).Append(',').Append(ok).Append('\n');
            }
            if (expected != null)
                foreach (KeyValuePair<string, double> kv in expected)
                    if (!measured.Any(m => m.name == kv.Key) && !thin.Contains(kv.Key))
                        off.Add($"{kv.Key} not measured (expected about {kv.Value:G4})");
            File.WriteAllText(Path.Combine(outDir, $"look-{file}.csv"), csv.ToString());
            ctx.Record("metrics", string.Join("; ", measured.Select(m => $"{m.name} {m.value:G4}")));
            if (!record)
                Assert.True(off.Count == 0, $"off their baseline: {string.Join("; ", off)}");
        }

        // a baseline value as written: 4 significant figures
        private static string Fmt(double v) => v.ToString("G4", CultureInfo.InvariantCulture).ToLowerInvariant();

        // the hull (crafts/NACA 11-A.craft, from FAR's KspTests: NACA TN 470's Model 11-A flying-boat hull at a 2 m beam,
        // 11.3 m long; one CustomProceduralParts Spine, bow the part's +y, its main step at its middle, its keel there
        // HullKeelAtStep m below the Spine's axis)
        private const string HullCraft = "NACA 11-A";
        private const double HullKeelAtStep = 14.0 * 2 / 17;

        // the crafts the look tests launch (each launch leaves the one before in the world: a capsule floating where the next
        // lands, a pass's plane where the next ditches)
        private static readonly string[] LookCrafts = { "Splash Apollo Pod", HullCraft, "Splash Submarine", "Stearwing A300", "Concorde", "Gull", "Splash Booster" };

        /// <summary>
        /// Every craft a look test launched but the active one, loaded near it, taken out of the world, then a few frames.
        /// (Not the unloaded: one killed so, an earlier test's left on the runway, broke KSP's next save in
        /// Vessel.OnSaveFlightState, every later test in the session stuck)
        /// </summary>
        private static IEnumerator ClearOthers()
        {
            Vessel keep = FlightGlobals.ActiveVessel;
            foreach (Vessel o in FlightGlobals.Vessels.ToList())
                if (o != null && o != keep && o.loaded && LookCrafts.Contains(o.vesselName))
                    o.Die();
            yield return Wait.Frames(5);
        }

        /// <summary>
        /// Which of the part's +-x and +-z its keel points along: the side where its collider's farthest points close to an
        /// edge (FAR's PlaningVideoTests.KeelAxis).
        /// </summary>
        private static Vector3 KeelAxis(Part p)
        {
            MeshCollider mc = p.GetComponentsInChildren<MeshCollider>().FirstOrDefault(c => c.sharedMesh != null);
            Assert.True(mc != null, "the hull has a mesh collider");
            Vector3[] verts = mc.sharedMesh.vertices.Select(w => p.transform.InverseTransformPoint(mc.transform.TransformPoint(w))).ToArray();
            Vector3 best = Vector3.forward;
            float bestSpread = float.MaxValue;
            foreach (Vector3 d in new[] { Vector3.forward, Vector3.back, Vector3.right, Vector3.left })
            {
                float max = verts.Max(w => Vector3.Dot(w, d));
                Vector3 across = Mathf.Abs(d.z) > 0.5f ? Vector3.right : Vector3.forward;
                float[] near = verts.Where(w => Vector3.Dot(w, d) > max - 0.02f).Select(w => Vector3.Dot(w, across)).ToArray();
                float spread = near.Max() - near.Min();
                if (spread < bestSpread)
                {
                    bestSpread = spread;
                    best = d;
                }
            }
            return best;
        }

        /// <summary>
        /// A pass's setting and its undoing: crash damage and joint breaking off, KspTest's status box off the screen (out
        /// of the clips, windowed), the frame rate held (Pin); on Dispose all put back, its objects destroyed, the UI shown.
        /// </summary>
        private sealed class Scope : IDisposable
        {
            private readonly bool crashWas = CheatOptions.NoCrashDamage, jointsWas = CheatOptions.UnbreakableJoints, overlayWas = TestRunner.HideOverlay;
            private readonly int captureWas = Time.captureFramerate;
            private readonly List<GameObject> objects = new List<GameObject>();
            private readonly List<Action> undo = new List<Action>();

            public Scope()
            {
                CheatOptions.NoCrashDamage = true;
                CheatOptions.UnbreakableJoints = true;
                TestRunner.HideOverlay = true;
            }

            public T Add<T>(T c) where T : Component
            {
                objects.Add(c.gameObject);
                return c;
            }

            /// <summary>Done when the scope ends, last added first.</summary>
            public void Undo(Action a) => undo.Add(a);

            public void Pin(TestContext ctx)
            {
                int fps = (int)ctx.ParamDouble("fps", 50);   // (0: as fast as it runs)
                if (fps > 0)
                    Time.captureFramerate = fps;
            }

            public void Dispose()
            {
                for (int i = undo.Count - 1; i >= 0; i--)
                    undo[i]();
                Time.captureFramerate = captureWas;
                CheatOptions.NoCrashDamage = crashWas;
                CheatOptions.UnbreakableJoints = jointsWas;
                foreach (GameObject go in objects)
                    if (go != null)
                        UnityEngine.Object.Destroy(go);
                TestRunner.HideOverlay = overlayWas;
                GameEvents.onShowUI.Fire();
            }
        }

        /// <summary>A pass's start: the others launched before gone, noon (noon=false: as it is), 3 s, the UI hidden (hideUI=false: shown).</summary>
        private static IEnumerator Prologue(TestContext ctx)
        {
            yield return ClearOthers();
            if (ctx.Param("noon") != "false")
                yield return TestTools.Noon(ctx);
            yield return Wait.Seconds(3);
        }

        private static void HideUI(TestContext ctx)
        {
            if (ctx.Param("hideUI") != "false")
                GameEvents.onHideUI.Fire();
        }

        /// <summary>A camera anchor at a point on the sea (Alt m over it), and the free camera aimed at it dist m off, pitch deg down.</summary>
        private static TestTools.SurfaceAnchor Anchor(Scope s, CelestialBody body, double lat, double lon, double alt, float dist, float pitch, float hdg = 0)
        {
            var anchor = s.Add(new GameObject("LookCameraAnchor").AddComponent<TestTools.SurfaceAnchor>());
            anchor.Body = body;
            anchor.Lat = lat;
            anchor.Lon = lon;
            anchor.Alt = alt;
            anchor.Update0();
            FlightCamera cam = FlightCamera.fetch;
            cam.setModeImmediate(FlightCamera.Modes.FREE);
            cam.minPitch = -0.5f;
            cam.SetTargetTransform(anchor.transform);
            cam.SetDistanceImmediate(dist);
            cam.camPitch = pitch * Mathf.Deg2Rad;
            cam.camHdg = hdg * Mathf.Deg2Rad;
            return anchor;
        }

        /// <summary>The particles of kinds in frame f: each kind's count, its height and reach (95th percentile) where MinAlive of it are alive.</summary>
        private static Dictionary<string, List<Vector3>> Sample(PassCtx pc, string tag, Frame f, IEnumerable<string> kinds)
        {
            Dictionary<string, List<Vector3>> ps = Particles(f);
            foreach (string kind in kinds)
            {
                List<Vector3> pts = ps.TryGetValue(kind, out var l) ? l : new List<Vector3>();
                pc.M($"{tag} {kind} alive", pts.Count);
                if (pts.Count >= MinAlive && !kind.Contains("foam"))
                {
                    pc.M($"{tag} {kind} top m", Pct(pts.Select(p => p.y), 0.95));
                    pc.M($"{tag} {kind} reach m", Pct(pts.Select(p => new Vector2(p.x, p.z).magnitude), 0.95));
                }
                else
                    pc.Skip(tag, kind);
            }
            return ps;
        }

        /// <summary>A kind's counts, heights and reaches over several looks, each metric their mean (its height and reach where
        /// MinAlive of it were alive in most of the looks).</summary>
        private sealed class Window
        {
            private readonly Dictionary<string, List<double>> alive = new Dictionary<string, List<double>>(), top = new Dictionary<string, List<double>>(),
                reach = new Dictionary<string, List<double>>();
            private int n;

            private static void Put(Dictionary<string, List<double>> d, string k, double x)
            {
                if (!d.TryGetValue(k, out List<double> l))
                    d[k] = l = new List<double>();
                l.Add(x);
            }

            public void Add(Dictionary<string, List<Vector3>> ps, IEnumerable<string> kinds)
            {
                n++;
                foreach (string kind in kinds)
                {
                    List<Vector3> pts = ps.TryGetValue(kind, out var l) ? l : new List<Vector3>();
                    Put(alive, kind, pts.Count);
                    if (pts.Count >= MinAlive && !kind.Contains("foam"))
                    {
                        Put(top, kind, Pct(pts.Select(p => p.y), 0.95));
                        Put(reach, kind, Pct(pts.Select(p => new Vector2(p.x, p.z).magnitude), 0.95));
                    }
                }
            }

            public void Emit(PassCtx pc, string tag, IEnumerable<string> kinds)
            {
                foreach (string kind in kinds)
                {
                    pc.M($"{tag} {kind} alive", alive.TryGetValue(kind, out var a) ? a.Average() : 0);
                    if (top.TryGetValue(kind, out var tp) && tp.Count * 2 > n)
                    {
                        pc.M($"{tag} {kind} top m", tp.Average());
                        pc.M($"{tag} {kind} reach m", reach[kind].Average());
                    }
                    else
                        pc.Skip(tag, kind);
                }
            }
        }

        private static void Made(PassCtx pc, string tag, Dictionary<string, long> counts0, IEnumerable<string> kinds)
        {
            Dictionary<string, long> made = WakeCounts.Delta(counts0, WakeCounts.Snapshot());
            foreach (string kind in kinds)
                pc.M($"{tag} {kind} made", WakeCounts.Get(made, kind));
        }

        // ---- Look_ApolloPodSplash
        private static IEnumerator ApolloPodPass(PassCtx pc)
        {
            TestContext ctx = pc.Ctx;
            double mass = ctx.ParamDouble("mass", 4), dropHeight = ctx.ParamDouble("dropHeight", 20);
            using (var s = new Scope())
            {
                GameObject clipGo = null;
                yield return Prologue(ctx);
                s.Pin(ctx);
                string said = null;
                yield return TestTools.PutOnWater(x => said = x);
                ctx.Record("water", said);
                Vessel v = FlightGlobals.ActiveVessel;
                CelestialBody body = v.mainBody;
                double lat = v.latitude, lon = v.longitude;
                // the capsule: its pod's ore makes its mass, ballasted low as Splash_ApolloPodDrops has it (its CoM
                // capsuleCoM m above the heat shield's lowest point)
                Part pod = v.rootPart;
                PartResource ore = pod.Resources.Get("Ore");
                Assert.True(ore != null, "the capsule's pod holds ore");
                pod.crashTolerance = 1000;
                double dry = v.parts.Sum(p => p.mass);
                ore.amount = Math.Max(0, Math.Min(ore.maxAmount, (mass - dry) / ore.info.density));
                var podCoM = new Vector3(0, (float)(ctx.ParamDouble("capsuleCoM", 0.5) - SplashTests.ApolloPodLow), 0);
                void Ballast()
                {
                    pod.CoMOffset = podCoM;
                    if (pod.rb != null)
                        pod.rb.centerOfMass = podCoM;
                }
                Ballast();
                yield return Wait.Frames(2);
                Vector3 localUp = pod.transform.InverseTransformDirection(v.upAxis);
                double tilt = ctx.ParamDouble("capsuleTilt", 27.5), azimuth = ctx.ParamDouble("capsuleTiltAzimuth", 40);
                HideUI(ctx);

                // watched from a fixed point 4 m over the spot
                Anchor(s, body, lat, lon, 4, 30, 8);
                FlightCamera cam = FlightCamera.fetch;
                var fixedWait = new WaitForFixedUpdate();
                double t0 = Planetarium.GetUniversalTime();
                while (Planetarium.GetUniversalTime() - t0 < 1.5)
                {
                    Vector3 up = (body.GetWorldSurfacePosition(lat, lon, 0) - body.position).normalized;
                    // hanging as under its parachutes: tilt deg off upright, its top leaning azimuth deg from the camera's
                    // right toward the camera (Splash_ApolloPodDrops: Apollo 15's footage)
                    Vector3 los = Vector3.ProjectOnPlane(cam.mainCamera.transform.forward, up).normalized;
                    Vector3 right = Vector3.Cross(up, los).normalized;
                    float az = (float)(azimuth * Math.PI / 180);
                    Vector3 lean = right * Mathf.Cos(az) - los * Mathf.Sin(az);
                    Vector3 aim = Quaternion.AngleAxis((float)tilt, Vector3.Cross(up, lean)) * up;
                    v.SetRotation(Quaternion.FromToRotation(pod.transform.TransformDirection(localUp), aim) * v.transform.rotation);
                    Ballast();
                    Vector3d at = body.GetWorldSurfacePosition(lat, lon, 0);
                    Vector3d rel = at - (Vector3d)v.vesselTransform.position;
                    double low = TestTools.LowestAltitude(v, body);
                    v.SetPosition(v.vesselTransform.position + rel - (Vector3d)up * Vector3d.Dot(rel, up) + (Vector3d)up * (dropHeight - low));
                    TestTools.Still(v);
                    yield return fixedWait;
                }
                // (the sea's brightness round the spot on screen, nothing on it yet: what its foam on screen is measured
                // against. Still before the next physics step)
                yield return new WaitForEndOfFrame();
                float seaLuma = SeaOnScreen(Spot(), SeaFoamR);
                ctx.Record("sea on screen", seaLuma.ToString("0.###", CultureInfo.InvariantCulture));
                // (from here its motion as recorded: LookMotion; motion=record records it, motion=physics leaves it to FAR,
                // whose drop strayed from machine to machine: CI's splash cloud 2439 - 3452 against 2508 here)
                LookMotion motion = LookMotion.Start(ctx, "apollo", v, () => body.GetWorldSurfacePosition(lat, lon, 0), pc.OutDir);
                s.Undo(motion.Dispose);
                // (the mod's random draws seeded: the same splash each run)
                SeedSpray(ctx.Param("seed") != null ? (int)ctx.ParamDouble("seed", 1) : 1);
                Dictionary<string, long> counts0 = WakeCounts.Snapshot();
                double fall = Math.Sqrt(2 * dropHeight / 9.81);
                // (a clip of it, the first pass's: from its release to 6 s after it reaches the water, cropped to the falling
                // capsule and the splash round the spot)
                if (pc.First)
                    clipGo = Clip.Begin(Path.Combine(pc.OutDir, "clip-splash"), () => body.GetWorldSurfacePosition(lat, lon, 0),
                                        new Vector2(0.5f, 0.68f), 640, 400);
                t0 = Planetarium.GetUniversalTime();
                // (the game seconds bound it; the real seconds only a backstop: frames pinned at fps a game second, a slow
                // renderer takes far longer than the fall - CI's Linux runner over 30 s)
                yield return Wait.Until(() => TestTools.LowestAltitude(FlightGlobals.ActiveVessel, body) <= 0 || Planetarium.GetUniversalTime() - t0 > fall + 3,
                                        600, "the capsule reaches the water", shot: false);
                double tHit = Planetarium.GetUniversalTime();
                Assert.True(tHit - t0 < fall + 3, "the capsule reached the water");
                Frame Spot() => Frame.At(body, body.GetWorldSurfacePosition(lat, lon, 0), (Vector3)(body.GetWorldSurfacePosition(lat + 1e-4, lon, 0) - body.GetWorldSurfacePosition(lat, lon, 0)));
                foreach (double at in new[] { 0.5, 1, 3 })
                {
                    while (Planetarium.GetUniversalTime() - tHit < at)
                        yield return null;
                    string tag = $"splash {at:0.#}s";
                    Frame f = Spot();
                    Dictionary<string, List<Vector3>> ps = Sample(pc, tag, f, new[] { "skirt", "sheet", "spray", "splash cloud", "splash foam", "mist" });
                    SavePng(Path.Combine(pc.OutDir, $"splash-{at:0.#}s-side.png"), DrawParticles(ps, -25, 25, -2, 20, 12, side: true));
                    if (at >= 3)
                    {
                        Dictionary<string, Grid> sea = Sea(f, -30, 30, -30, 30, 0.5f);
                        if (sea.TryGetValue("sim height", out Grid hgt))
                        {
                            // (outside 8 m: the capsule, 3.9 m across, drifts a few metres once down; its own bobbing kept out)
                            pc.M($"{tag} sim rms m", hgt.Rms((x, z) => new Vector2(x, z).magnitude > 8));
                            pc.M($"{tag} sim peak m", hgt.MaxAbs((x, z) => new Vector2(x, z).magnitude > 8));
                            SavePng(Path.Combine(pc.OutDir, "splash-3s-sim-height.png"), hgt.Draw(diverging: true, px: 4));
                        }
                        if (sea.TryGetValue("foam", out Grid fm))
                        {
                            pc.M($"{tag} foam map cover", fm.Share(0.1f));
                            SavePng(Path.Combine(pc.OutDir, "splash-3s-foam-map.png"), fm.Draw(diverging: false, px: 4));
                        }
                        yield return SeaFoam(pc, tag, f, seaLuma);
                    }
                    yield return Snap.Shot(ctx, pc.Shot + tag);
                }
                Made(pc, "splash", counts0, new[] { "skirt", "sheet", "spray", "splash cloud", "mist", "splash foam" });
                while (Planetarium.GetUniversalTime() - tHit < 6)
                    yield return fixedWait;
                // (the foam left on the sea at the clip's end: CI's Windows reference once drew it a faint ring, its
                // particles as every other run's)
                yield return SeaFoam(pc, "splash 6s", Spot(), seaLuma);
                Clip.End(ref clipGo);
                motion.Dispose();
                ctx.Record("motion", motion.Said);
            }
        }

        // ---- Look_Naca11AHull
        private static IEnumerator NacaPass(PassCtx pc)
        {
            TestContext ctx = pc.Ctx;
            double speed = ctx.ParamDouble("driveSpeed", 6), driveSec = ctx.ParamDouble("driveSec", 20);
            using (var s = new Scope())
            {
                GameObject clipGo = null;
                yield return Prologue(ctx);
                s.Pin(ctx);
                HideUI(ctx);
                Vessel v = FlightGlobals.ActiveVessel;
                CelestialBody body = v.mainBody;
                FlightCamera cam = FlightCamera.fetch;
                var fixedWait = new WaitForFixedUpdate();
                Part hull = v.rootPart;
                hull.crashTolerance = 1000;
                // its mass in its fuel (hullMass t, default 5: C_Delta0 0.6), its CG hullCgFwd m ahead of the step (0.727: TN 470's
                // centre of moments, as FAR's Tow_Naca11A) and hullCgHeight m above the keel there (0.6: low, a boat's, so it
                // floats upright free to roll; the flying boat's, over its deck with its wing, would turn it over)
                {
                    for (int i = 0; i < hull.Resources.Count; i++)
                        hull.Resources[i].amount = 0;
                    yield return Wait.Frames(2);
                    PartResource lf = hull.Resources.Get("LiquidFuel");
                    Assert.True(lf != null, "the hull holds liquid fuel");
                    double hullMass = ctx.ParamDouble("hullMass", 5), hullDry = v.parts.Sum(p => p.mass);
                    lf.amount = Math.Max(0, Math.Min(lf.maxAmount, (hullMass - hullDry) / lf.info.density));
                }
                Vector3 keel = KeelAxis(hull);
                Vector3 hullCoM = new Vector3(0, (float)ctx.ParamDouble("hullCgFwd", 0.727), 0) +
                                  keel * (float)(HullKeelAtStep - ctx.ParamDouble("hullCgHeight", 0.6));
                void HullBallast()
                {
                    hull.CoMOffset = hullCoM;
                    if (hull.rb != null)
                        hull.rb.centerOfMass = hullCoM;
                }
                HullBallast();
                string said = null;
                yield return TestTools.PutOnWater(x => said = x);
                v = FlightGlobals.ActiveVessel;
                {
                    // bow (the part's +y) east, keel down. PutOnWater leaves it as Place points a craft, its control point's
                    // belly (the part's +z) down, which puts this hull's keel up: turned over where it is, its keel at the surface
                    Quaternion partRot = Quaternion.LookRotation((Vector3)v.east, v.upAxis) * Quaternion.Inverse(Quaternion.LookRotation(Vector3.up, -keel));
                    v.SetRotation(partRot * Quaternion.Inverse(hull.transform.rotation) * v.transform.rotation);
                    TestTools.Still(v);
                    yield return fixedWait;
                    double low = TestTools.LowestAltitude(v, body);
                    v.SetPosition(v.vesselTransform.position - (Vector3d)v.upAxis * low);
                    TestTools.Still(v);
                }
                ctx.Record("hull", $"{said}; turned keel down; {v.GetTotalMass():F2} t, keel part-local {keel}");
                HullBallast();
                cam.setModeImmediate(FlightCamera.Modes.FREE);
                cam.minPitch = -0.5f;
                cam.SetTargetVessel(v);
                Vector3 heading = Vector3.ProjectOnPlane(hull.transform.up, v.upAxis).normalized;
                var driver = s.Add(new GameObject("LookDriver").AddComponent<TestTools.Driver>());
                driver.Vessel = v;
                driver.Heading = heading;
                // free to trim and roll as a boat does, its heading held; let settle 5 s (down to its draft from its keel at the
                // surface), then pushed
                for (double ts = Planetarium.GetUniversalTime(); Planetarium.GetUniversalTime() - ts < 5;)
                    yield return fixedWait;
                driver.Speed = (float)speed;
                SeedSpray(ctx.Param("seed") != null ? (int)ctx.ParamDouble("seed", 1) + 1 : 2);
                Dictionary<string, long> counts1 = WakeCounts.Snapshot();
                var work1 = (Dictionary<string, long>)StatsMethod(ref work, "Work").Invoke(null, null);
                int frame1 = Time.frameCount;
                double t0 = Planetarium.GetUniversalTime();
                // (a clip of its last 6 s, the first pass's, from high behind it (32 deg down: steeper looks into the sun's
                // glitter at noon) at a point 15 m behind it, so its trail fills the frame below it: taken 1080 px high,
                // cropped to the craft and its trail alone, from just ahead of its bow to where the sun's glitter starts. Each
                // pass's camera there then, alike)
                while (Planetarium.GetUniversalTime() - t0 < driveSec - 6)
                    yield return null;
                Follow follow = s.Add(new GameObject("LookFollow").AddComponent<Follow>());
                follow.Vessel = v;
                follow.Offset = -heading * 15;
                follow.LateUpdate();
                cam.SetTargetTransform(follow.transform);
                yield return Aim(cam, heading, v.upAxis, 32, 70);
                Vessel driven = v;
                if (pc.First)
                    clipGo = Clip.Begin(Path.Combine(pc.OutDir, "clip-wake"), () => driven.CoM, new Vector2(0.5f, 0.137f), 340, 510, 1080);
                // (its particles counted and their heights taken 7 times over the drive's last 3 s, each metric their mean: a
                // boat's spray flickers, one moment's count straying by a third)
                string[] wakeKinds = { "foam", "skirt", "spray", "sheet", "upwell", "mist" };
                var alive = new Dictionary<string, List<double>>();
                var tops = new Dictionary<string, List<double>>();
                void Add(Dictionary<string, List<double>> d, string key, double x)
                {
                    if (!d.TryGetValue(key, out List<double> l))
                        d[key] = l = new List<double>();
                    l.Add(x);
                }
                for (int k = 0; k <= 6; k++)
                {
                    while (Planetarium.GetUniversalTime() - t0 < driveSec - 3 + 0.5 * k)
                        yield return null;
                    Dictionary<string, List<Vector3>> now = Particles(Frame.At(body, v.CoM, heading));
                    foreach (string kind in wakeKinds)
                    {
                        List<Vector3> pts = now.TryGetValue(kind, out var l) ? l : new List<Vector3>();
                        Add(alive, kind, pts.Count);
                        if (pts.Count >= MinAlive && kind != "foam")
                            Add(tops, kind, Pct(pts.Select(p => p.y), 0.95));
                    }
                }
                Clip.End(ref clipGo);
                cam.SetTargetTransform(null);
                cam.SetTargetVessel(v);
                {
                    Frame f = Frame.At(body, v.CoM, heading);
                    Dictionary<string, List<Vector3>> ps = Particles(f);
                    foreach (string kind in wakeKinds)
                    {
                        pc.M($"wake {kind} alive", alive[kind].Average());
                        // (its height when enough of it were alive in most of the samples)
                        if (tops.TryGetValue(kind, out List<double> top) && top.Count * 2 > alive[kind].Count)
                            pc.M($"wake {kind} top m", top.Average());
                        else
                            pc.Skip("wake", kind);
                    }
                    if (ps.TryGetValue("foam", out List<Vector3> foam) && foam.Count > 0)
                    {
                        pc.M("wake foam trail m", Trail(foam.Where(p => Math.Abs(p.z) < 30).Select(p => -p.x), 5));
                        pc.M("wake foam width m", 2 * Pct(foam.Where(p => p.x < -10 && p.x > -40).Select(p => Math.Abs(p.z)), 0.9));
                    }
                    SavePng(Path.Combine(pc.OutDir, "wake-particles-top.png"), DrawParticles(ps, -150, 30, -50, 50, 3, side: false));
                    SavePng(Path.Combine(pc.OutDir, "wake-particles-side.png"), DrawParticles(ps, -40, 15, -2, 10, 12, side: true));
                    Dictionary<string, Grid> sea = Sea(f, -150, 30, -50, 50, 1);
                    if (sea.TryGetValue("sim height", out Grid hgt))
                    {
                        pc.M("wake sim rms behind m", hgt.Rms((x, z) => x < -5 && x > -60 && Math.Abs(z) < 10));
                        pc.M("wake sim rms beside m", hgt.Rms((x, z) => x < -5 && x > -60 && Math.Abs(z) > 15 && Math.Abs(z) < 40));
                        pc.M("wake sim peak m", hgt.MaxAbs((x, z) => x < 10));
                        SavePng(Path.Combine(pc.OutDir, "wake-sim-height.png"), hgt.Draw(diverging: true, px: 3));
                    }
                    if (sea.TryGetValue("sim foam", out Grid sf))
                        pc.M("wake sim foam cover", sf.Share(0.1f, (x, z) => x < 0 && x > -60 && Math.Abs(z) < 20));
                    if (sea.TryGetValue("foam", out Grid fm))
                    {
                        pc.M("wake foam map cover", fm.Share(0.1f, (x, z) => x < 0 && x > -60 && Math.Abs(z) < 20));
                        pc.M("wake foam map trail m", fm.Trail(0.1f, 5));
                        SavePng(Path.Combine(pc.OutDir, "wake-foam-map.png"), fm.Draw(diverging: false, px: 3));
                    }
                    pc.FoamMapSeen = sea.ContainsKey("foam");
                }
                // shots: from high behind it, then low beside it (the camera's heading found by trying it: FREE mode's
                // heading is not the world's)
                yield return Aim(cam, heading, v.upAxis, 30, 60);
                yield return Snap.Shot(ctx, pc.Shot + "wake high behind");
                yield return Aim(cam, Vector3.Cross(v.upAxis, heading), v.upAxis, 6, 35);
                yield return Snap.Shot(ctx, pc.Shot + "wake low beside");
                {
                    var work2 = (Dictionary<string, long>)StatsMethod(ref work, "Work").Invoke(null, null);
                    double frames = Math.Max(1, Time.frameCount - frame1);
                    long Dw(string k) => (work2.TryGetValue(k, out long b) ? b : 0) - (work1.TryGetValue(k, out long a) ? a : 0);
                    ctx.Record("wake work", string.Join(", ", work2.Keys.Where(k => k != "cpu us").Select(k => $"{k} {Dw(k)}")) + $" over {frames} frames");
                    pc.M("wake sim frames share", Dw("sim frames") / frames);
                    if (pc.Painted)
                        pc.M("wake paint frames share", Dw("paint frames") / frames);
                }
                Made(pc, "wake", counts1, new[] { "foam", "skirt", "spray", "sheet", "upwell" });
                ctx.Record("wake speed", $"{Vector3.ProjectOnPlane(v.srf_velocity, v.upAxis).magnitude:F2} m/s after {driveSec:F0} s");
                // (and 3 s of it from low beside it, the first pass's, after the counts: its spray's height and its bow wave,
                // taken 1080 px high, cropped to a strip from above its spray to the water, its trail behind it to the right)
                if (pc.First)
                {
                    clipGo = Clip.Begin(Path.Combine(pc.OutDir, "clip-wake-side"), () => driven.CoM, new Vector2(0.29f, 0.79f), 660, 120, 1080);
                    for (double ts = Planetarium.GetUniversalTime(); Planetarium.GetUniversalTime() - ts < 3;)
                        yield return null;
                    Clip.End(ref clipGo);
                }
            }
        }

        // ---- Look_SubmarineSurfacing
        private static readonly string[] SubKinds = { "skirt", "sheet", "spray", "slam spray", "splash cloud", "mist", "foam", "upwell" };

        private static IEnumerator SubPass(PassCtx pc)
        {
            TestContext ctx = pc.Ctx;
            // Splash_SubmarineSurfacing's emergency blow: neutral subDepth m down (40) at subSpeed m/s (8), its main ballast
            // fore and aft (subTankArm m either side of its buoyancy, 26) together subReserve of its displacement (0.12), the
            // forward tanks blown over subForeTime s (6), the after ones from subAftStart s (20: after the bow is out) over
            // subAftTime s (10); started subBreachAhead m (135) short of the aim point, so it breaks the surface and falls back there
            double depth = ctx.ParamDouble("subDepth", 40), speed = ctx.ParamDouble("subSpeed", 8), watch = ctx.ParamDouble("subWatch", 30);
            double reserve = ctx.ParamDouble("subReserve", 0.12), arm = ctx.ParamDouble("subTankArm", 26), ahead = ctx.ParamDouble("subBreachAhead", 135);
            double foreTime = ctx.ParamDouble("subForeTime", 6), aftStart = ctx.ParamDouble("subAftStart", 20), aftTime = ctx.ParamDouble("subAftTime", 10);
            double comFwd = ctx.ParamDouble("subCoMForward", 3.33), comBelow = ctx.ParamDouble("subCoMBelow", 0.5);
            using (var s = new Scope())
            {
                GameObject clipGo = null;
                yield return Prologue(ctx);
                s.Pin(ctx);
                string said = null;
                yield return TestTools.PutOnWater(x => said = x);
                Vessel v = FlightGlobals.ActiveVessel;
                CelestialBody body = v.mainBody;
                double lat = v.latitude, lon = v.longitude;
                Part hull = v.rootPart;
                Vector3 localNose = Vector3.up;     // (the Spine's axis, tail to nose)
                PartResource ore = hull.Resources.Get("Ore");
                Assert.True(ore != null, "the submarine holds ore");
                hull.crashTolerance = 1000;
                double disp = ore.maxAmount / SplashTests.OreUnitsPerM3 * body.oceanDensity, dry = hull.mass;
                double tankFull = reserve * disp / 2, boat = disp - 2 * tankFull;
                ctx.Record("water", $"{said}; {disp:F0} t, its tanks {tankFull:F0} t each");
                HideUI(ctx);

                // the camera abeam of the point it is to break the surface; it crosses the view left to right
                Anchor(s, body, lat, lon, ctx.ParamDouble("subCamAim", 10), (float)ctx.ParamDouble("subCamDistance", 160), (float)ctx.ParamDouble("subCamPitch", 3));
                FlightCamera cam = FlightCamera.fetch;
                yield return Wait.Frames(10);
                Vector3 up0 = (body.GetWorldSurfacePosition(lat, lon, 0) - body.position).normalized;
                Vector3 heading = Vector3.Cross(up0, Vector3.ProjectOnPlane(cam.mainCamera.transform.forward, up0).normalized).normalized;

                Vector3 belowL = -Vector3.forward;
                double fore = tankFull, aft = tankFull;
                void Trim()
                {
                    double tot = boat + fore + aft;
                    Vector3 c = (localNose * (float)comFwd + belowL * (float)comBelow) * (float)boat + localNose * (float)((comFwd + arm) * fore + (comFwd - arm) * aft);
                    hull.CoMOffset = c / (float)tot;
                    if (hull.rb != null)
                        hull.rb.centerOfMass = hull.CoMOffset;
                    ore.amount = Math.Max(0, Math.Min(ore.maxAmount, (tot - dry) / ore.info.density));
                }
                var fixedWait = new WaitForFixedUpdate();
                // set there level, held a second
                double t0 = Planetarium.GetUniversalTime();
                while (Planetarium.GetUniversalTime() - t0 < 1)
                {
                    Vector3d site0 = body.GetWorldSurfacePosition(lat, lon, 0);
                    v.SetRotation(Quaternion.FromToRotation(hull.transform.TransformDirection(localNose), heading) * v.transform.rotation);
                    v.SetPosition(v.vesselTransform.position + (site0 - (Vector3d)heading * ahead - (Vector3d)up0 * depth - (Vector3d)hull.transform.position));
                    Vector3 upL = hull.transform.InverseTransformDirection(up0);
                    belowL = -(upL - localNose * Vector3.Dot(upL, localNose)).normalized;
                    Trim();
                    foreach (Part p in v.parts)
                        if (p.Rigidbody != null)
                        {
                            p.Rigidbody.velocity = heading * (float)speed - (Vector3)Krakensbane.GetFrameVelocity();
                            p.Rigidbody.angularVelocity = Vector3.zero;
                        }
                    yield return fixedWait;
                }

                // (from here its motion as recorded: LookMotion; motion=record records it, motion=physics leaves it to FAR)
                LookMotion motion = LookMotion.Start(ctx, "sub", v, () => body.GetWorldSurfacePosition(lat, lon, 0), pc.OutDir);
                s.Undo(motion.Dispose);
                // let go, blown: its bow's height over the water each step; the particles 1, 3 and 6 s after it breaks the
                // surface, round the aim point
                RestartSpray();
                SeedSpray(ctx.Param("seed") != null ? (int)ctx.ParamDouble("seed", 1) : 1);
                Dictionary<string, long> counts0 = WakeCounts.Snapshot();
                Vector3d site = body.GetWorldSurfacePosition(lat, lon, 0);
                Frame f = Frame.At(body, site, heading);
                double tBreach = -1, topMax = double.MinValue, pitchMax = double.MinValue;
                var samples = new Queue<double>(new[] { 1.0, 3, 6 });
                t0 = Planetarium.GetUniversalTime();
                while (Planetarium.GetUniversalTime() - t0 < watch)
                {
                    yield return fixedWait;
                    Assert.True(hull != null && hull.vessel != null && hull.vessel == FlightGlobals.ActiveVessel, "the hull still whole");
                    double t = Planetarium.GetUniversalTime() - t0;
                    fore = tankFull * Math.Max(0, 1 - t / foreTime);
                    aft = tankFull * Math.Max(0, Math.Min(1, 1 - (t - aftStart) / aftTime));
                    Trim();
                    Vector3 nose = hull.transform.TransformDirection(localNose).normalized;
                    double bow = body.GetAltitude((Vector3d)hull.transform.position + (Vector3d)nose * SplashTests.SubHalfLength);
                    double pitch = Math.Asin(Mathf.Clamp(Vector3.Dot(nose, up0), -1, 1)) * 180 / Math.PI;
                    pitchMax = Math.Max(pitchMax, pitch);
                    topMax = Math.Max(topMax, body.GetAltitude(hull.transform.position) + Math.Abs(Vector3.Dot(nose, up0)) * SplashTests.SubHalfLength + 5);
                    // (a clip of it, the first pass's: from its bow 10 m under to 10 s after it breaks the surface, kept on its middle)
                    if (pc.First && clipGo == null && tBreach < 0 && bow > -10)
                        clipGo = Clip.Begin(Path.Combine(pc.OutDir, "clip-sub"), () => hull.transform.position, new Vector2(0.45f, 0.6f), 1400, 500, 1080);
                    if (tBreach < 0 && bow > 0)
                        tBreach = t;
                    if (tBreach >= 0 && samples.Count > 0 && t - tBreach >= samples.Peek())
                    {
                        double at = samples.Dequeue();
                        string tag = $"sub {at:0.#}s";
                        Dictionary<string, List<Vector3>> ps = Sample(pc, tag, f, SubKinds);
                        SavePng(Path.Combine(pc.OutDir, $"sub-{at:0.#}s-side.png"), DrawParticles(ps, -80, 80, -2, 30, 6, side: true));
                        if (at >= 6)
                        {
                            Dictionary<string, Grid> sea = Sea(f, -80, 80, -80, 80, 1);
                            if (sea.TryGetValue("sim height", out Grid hgt))
                            {
                                pc.M($"{tag} sim rms m", hgt.Rms((x, z) => new Vector2(x, z).magnitude < 60));
                                pc.M($"{tag} sim peak m", hgt.MaxAbs((x, z) => new Vector2(x, z).magnitude < 60));
                                SavePng(Path.Combine(pc.OutDir, "sub-6s-sim-height.png"), hgt.Draw(diverging: true, px: 3));
                            }
                            if (sea.TryGetValue("foam", out Grid fm))
                            {
                                pc.M($"{tag} foam map cover", fm.Share(0.1f, (x, z) => new Vector2(x, z).magnitude < 60));
                                SavePng(Path.Combine(pc.OutDir, "sub-6s-foam-map.png"), fm.Draw(diverging: false, px: 3));
                            }
                        }
                    }
                    if (tBreach >= 0 && t - tBreach > 10)
                        Clip.End(ref clipGo);
                }
                Clip.End(ref clipGo);
                motion.Dispose();
                ctx.Record("motion", motion.Said);
                Assert.True(tBreach >= 0, $"its bow broke the surface within {watch:F0} s");
                Made(pc, "sub", counts0, SubKinds);
                pc.M("sub motion breach s", tBreach);
                pc.M("sub motion highest m", topMax);
                pc.M("sub motion pitch max deg", pitchMax);
                ctx.Record("surfacing", $"its bow broke the surface {tBreach:F1} s after it was let go; its highest point {topMax:F1} m over the water; pitched up to {pitchMax:F1} deg");
                yield return Snap.Shot(ctx, pc.Shot + "sub after");
            }
        }

        // ---- Look_A300Ditching, Look_ConcordeDitching
        /// <summary>A ditching: how the plane comes in (each a parameter Prefix + its name), the camera, the clip's crop.</summary>
        private sealed class Ditch
        {
            public string Prefix;
            public double Speed, Pitch, Sink, Height, CamDistance, CamPitch, Watch;
            // (its fuel's share, NaN: as the craft has it; its dry mass scaled to Mass tonnes in all, NaN: as it is)
            public double Fuel = double.NaN, Mass = double.NaN;
            // (its flaps at this setting, 0-3, and its gear down, as FAR's Ditch_GearAndEnginesDrag ditches)
            public int Flaps;
            public bool GearDown;
            public int CropW, CropH;
            // (the wave sim's look, s after it touches the water: stopped, before it drifts (PSimAt))
            public double SimAt = 8;
            // (banked, deg: the wing toward the camera down, its tip the lowest point (P + "Bank"))
            public double Bank;
            // (tipping nose down as it is let go, rad/s: a stage toppling as it falls (P + "Spin"))
            public double Spin;
            // (the share of its mass in its aftmost part, as a stage's engines; 0: as the craft has it)
            public double TailShare;
            // (the particles' looks, s after it touches the water: each the mean of five 0.2 s apart round it)
            public double[] Looks = { 0.5, 1 };
        }

        private static readonly Ditch A300 = new Ditch { Prefix = "a300", Speed = 65, Pitch = 10, Sink = 1.5, Height = 0.3, Fuel = 0.1, Mass = 28, Flaps = 3, GearDown = true, CamDistance = 70, CamPitch = 10, Watch = 20, CropW = 1300, CropH = 420 };
        // (Concorde lands at about 160 kt, 10-11 deg nose up: its tail well under its main gear; FAR's Dec 6 ditching's
        // speed, pitch, fuel and mass)
        private static readonly Ditch Concorde = new Ditch { Prefix = "concorde", Speed = 78, Pitch = 11, Sink = 1.5, Height = 3, CamDistance = 120, CamPitch = 10, Watch = 20, CropW = 1500, CropH = 460, Fuel = 0.1, Mass = 95 };
        // (as A300, banked 45 deg: a wingtip in first, the rest of it after)
        private static readonly Ditch A300Tip = new Ditch { Prefix = "a300tip", Speed = 65, Pitch = 10, Sink = 1.5, Height = 0.3, Fuel = 0.1, Mass = 28, Flaps = 3, GearDown = true, Bank = 45, CamDistance = 90, CamPitch = 10, Watch = 20, CropW = 1500, CropH = 600, Looks = new[] { 0.5, 1, 2 } };
        // (the stock Gull: a float on each side, landing at about its slowest, banked a little: one float in before the other)
        private static readonly Ditch Gull = new Ditch { Prefix = "gull", Speed = 30, Pitch = 6, Sink = 1, Height = 0.3, Fuel = 0.5, Flaps = 2, Bank = 4, CamDistance = 40, CamPitch = 8, Watch = 15, CropW = 1200, CropH = 460, Looks = new[] { 0.5, 1, 2 } };
        // (a spent stage, 25 t, a third of it its engines, falling tail first 45 deg off the vertical and tipping on: its
        // tail in, then the rest of it slapping down within a second)
        private static readonly Ditch Booster = new Ditch { Prefix = "booster", Speed = 4, Pitch = 45, Sink = 12, Height = 0.3, Spin = 0.5, Fuel = 0, Mass = 25, TailShare = 0.35, CamDistance = 130, CamPitch = 8, Watch = 15, CropW = 1600, CropH = 700, Looks = new[] { 0.5, 1, 2 } };

        // a craft's length along its root part's up (a plane's nose): its colliders' world bounds' corners' extent (m)
        private static double Length(Vessel v)
        {
            Vector3 ax = v.rootPart.transform.up;
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (Part p in v.parts)
                foreach (Collider c in p.GetComponentsInChildren<Collider>())
                {
                    if (!c.enabled || c.isTrigger)
                        continue;
                    Bounds b = c.bounds;
                    for (int k = 0; k < 8; k++)
                    {
                        Vector3 corner = b.center + Vector3.Scale(b.extents, new Vector3((k & 1) == 0 ? -1 : 1, (k & 2) == 0 ? -1 : 1, (k & 4) == 0 ? -1 : 1));
                        float x = Vector3.Dot(corner, ax);
                        lo = Math.Min(lo, x);
                        hi = Math.Max(hi, x);
                    }
                }
            return hi > lo ? hi - lo : double.NaN;
        }

        // FAR's flaps at setting (1-3), as its ditch tests set them: the main wing's inboard flat control surfaces (within 8 m
        // of the centre of mass along the nose, 0.55 of the half span out) flaps, coming down in 0.5 s; put back after
        private static string FarFlaps(Scope s, Vessel v, int setting)
        {
            Type Find(string n) => AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType(n)).FirstOrDefault(t => t != null);
            Type csT = Find("ferram4.FARControllableSurface"), apiT = Find("FerramAerospaceResearch.FARAPI"), dataT = Find("FerramAerospaceResearch.Settings.FARAeroData");
            Assert.True(csT != null && apiT != null && dataT != null, "FAR's control surfaces, API and aero data found");
            FieldInfo isFlap = csT.GetField("isFlap"), isSpoiler = csT.GetField("isSpoiler"), tc = dataT.GetField("ControlSurfaceTimeConstantFlap");
            object tcWas = tc.GetValue(null);
            Vector3 nose = v.ReferenceTransform.up, right = v.ReferenceTransform.right;
            double span = v.parts.Max(q => Math.Abs(Vector3.Dot(q.transform.position - v.CoM, right)));
            var made = new List<PartModule>();
            foreach (Part q in v.parts)
                foreach (PartModule cs in q.Modules)
                {
                    if (!csT.IsInstanceOfType(cs))
                        continue;
                    Vector3 off = q.transform.position - v.CoM;
                    bool flat = Math.Abs(Vector3.Dot(q.partTransform.forward, v.ReferenceTransform.forward)) > 0.8;
                    if (flat && Math.Abs(Vector3.Dot(off, nose)) < 8 && Math.Abs(Vector3.Dot(off, right)) < 0.55 * span)
                    {
                        isSpoiler.SetValue(cs, false);
                        isFlap.SetValue(cs, true);
                        made.Add(cs);
                    }
                }
            MethodInfo inc = apiT.GetMethod("VesselIncreaseFlapDeflection", BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < setting; i++)
                inc.Invoke(null, new object[] { v });
            tc.SetValue(null, 0.5);
            s.Undo(() =>
            {
                tc.SetValue(null, tcWas);
                foreach (PartModule cs in made)
                    if (cs != null)
                        isFlap.SetValue(cs, false);
            });
            return $"setting {setting} on {made.Count}: {string.Join(", ", made.Select(m => m.part.partInfo.name))}";
        }

        private static string FarWaterSet(Scope s, string name, string value)
        {
            FieldInfo f = AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType("FerramAerospaceResearch.FARAeroComponents.PartHydrodynamics"))
                                        .FirstOrDefault(t => t != null)?.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            Assert.True(f != null, $"FAR's PartHydrodynamics.{name} found");
            object old = f.GetValue(null), v = Convert.ChangeType(value, f.FieldType, CultureInfo.InvariantCulture);
            f.SetValue(null, v);
            s.Undo(() => f.SetValue(null, old));
            return FormattableString.Invariant($"{old} -> {v}");
        }

        private static string FarFailuresOff(Scope s, Vessel v)
        {
            FieldInfo allow = AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType("FerramAerospaceResearch.FARDebugValues"))
                                            .FirstOrDefault(t => t != null)?.GetField("allowStructuralFailures", BindingFlags.Public | BindingFlags.Static);
            if (allow == null)
                return "FAR not found: left on";
            bool was = (bool)allow.GetValue(null);
            allow.SetValue(null, false);
            s.Undo(() => allow.SetValue(null, was));
            int n = 0;
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            foreach (Part p in v.parts)
                foreach (PartModule m in p.Modules)
                {
                    string[] names = m.GetType().Name == "FARWingAerodynamicModel" || m.GetType().Name == "FARControllableSurface" ? new[] { "YmaxForce", "XZmaxForce" }
                                   : m.GetType().Name == "FARAeroPartModule" ? new[] { "partForceMaxY", "partForceMaxXZ" } : null;
                    if (names == null)
                        continue;
                    foreach (string f in names)
                    {
                        FieldInfo fi = null;
                        for (Type t = m.GetType(); t != null && fi == null; t = t.BaseType)
                            fi = t.GetField(f, any | BindingFlags.DeclaredOnly);
                        if (fi != null && fi.FieldType == typeof(double))
                        {
                            fi.SetValue(m, double.MaxValue);
                            n++;
                        }
                    }
                }
            return $"off (was {(was ? "on" : "off")}), {n} force limits lifted";
        }

        private static readonly string[] DitchKinds = { "skirt", "sheet", "spray", "slam spray", "splash cloud", "mist", "foam", "upwell" };

        private static IEnumerator DitchPass(PassCtx pc, Ditch d)
        {
            TestContext ctx = pc.Ctx;
            string P = d.Prefix;
            double speed = ctx.ParamDouble(P + "Speed", d.Speed), pitch0 = ctx.ParamDouble(P + "Pitch", d.Pitch), sink = Math.Max(0.1, ctx.ParamDouble(P + "Sink", d.Sink));
            double h0 = ctx.ParamDouble(P + "Height", d.Height), watch = ctx.ParamDouble(P + "Watch", d.Watch), ahead = speed * h0 / sink;
            using (var s = new Scope())
            {
                GameObject clipGo = null;
                yield return Prologue(ctx);
                s.Pin(ctx);
                string said = null;
                yield return TestTools.PutOnWater(x => said = x);
                Vessel v = FlightGlobals.ActiveVessel;
                CelestialBody body = v.mainBody;
                double lat = v.latitude, lon = v.longitude;
                int parts0 = v.parts.Count;
                List<Part> parts0List = v.parts.ToList();
                // (its length along its nose, its colliders' extent: its run in lengths, as TM X-2445 gives a ditching's)
                double length = Length(v);
                // (gear up, the engines idle: a glide in. The gear's actions fired, as the group alone moved nothing: it was
                // false already, and the planes ditched gear down, the A300's legs and the Concorde's in the water first)
                // (gear=down: its gear let down instead, as FAR's Ditch_GearAndEnginesDrag ditches)
                if ((ctx.Param(P + "Gear") ?? (d.GearDown ? "down" : "up")) == "down")
                {
                    var down = new KSPActionParam(KSPActionGroup.Gear, KSPActionType.Activate);
                    foreach (Part p in v.parts)
                        foreach (PartModule pm in p.Modules)
                            foreach (BaseAction a in pm.Actions)
                                if ((a.actionGroup & KSPActionGroup.Gear) != 0 && a.active)
                                    a.Invoke(down);
                    v.ActionGroups.SetGroup(KSPActionGroup.Gear, true);
                }
                else
                    Ctrl.RetractGear();
                FlightInputHandler.state.mainThrottle = 0;
                foreach (Part p in v.parts)
                    p.crashTolerance = 1000;
                // (its fuel: P + "Fuel" of each tank's, else as the craft has it)
                double share = ctx.ParamDouble(P + "Fuel", d.Fuel);
                if (!double.IsNaN(share))
                    foreach (Part p in v.parts)
                        foreach (PartResource r in p.Resources)
                            if (r.resourceName == "LiquidFuel" || r.resourceName == "Oxidizer")
                                r.amount = r.maxAmount * share;
                // (P + "Mass" tonnes in all, as FAR's ditch tests' mass=T: lighter than the craft, its dry mass and its fuel both
                // scaled; heavier, its dry mass only. The dry mass is a module's mass on each part, as stock sets a part's mass
                // from its prefab's again)
                double mass = ctx.ParamDouble(P + "Mass", d.Mass), dry = v.parts.Sum(q => (double)q.mass), res = v.parts.Sum(q => (double)q.GetResourceMass());
                double massScale = 1, tailShare = ctx.ParamDouble(P + "TailShare", d.TailShare);
                if (!double.IsNaN(mass) && tailShare > 0)
                {
                    // (TailShare of it in its aftmost part, the rest shared as the others' masses are)
                    Part tail = v.parts.OrderBy(q => Vector3.Dot(q.transform.position, v.rootPart.transform.up)).First();
                    double others = v.parts.Where(q => q != tail).Sum(q => q.mass + (double)q.GetResourceMass());
                    foreach (Part p in v.parts)
                    {
                        double now = p.mass + p.GetResourceMass();
                        double want = p == tail ? tailShare * mass : (1 - tailShare) * mass * now / others;
                        var mod = (LookMassScale)p.AddModule(nameof(LookMassScale), true);
                        mod.Delta = (float)(want - now);
                        p.UpdateMass();
                    }
                }
                else if (!double.IsNaN(mass) && mass < dry + res)
                {
                    massScale = mass / (dry + res);
                    foreach (Part p in v.parts)
                        foreach (PartResource r in p.Resources)
                            r.amount *= massScale;
                }
                else if (!double.IsNaN(mass))
                    massScale = (mass - res) / dry;
                if (massScale != 1)
                    foreach (Part p in v.parts)
                    {
                        var mod = (LookMassScale)p.AddModule(nameof(LookMassScale), true);
                        mod.Delta = p.mass * ((float)massScale - 1);
                        p.UpdateMass();
                    }
                yield return Wait.Frames(2);
                // (aeroFailures=false: FAR's aero-structural failures off, as FAR's ditch tests can (they part a part past its
                // force limit whatever the joint cheat says), the limits FAR took at load lifted on each part)
                if (ctx.Param("aeroFailures") == "false")
                    ctx.Record("aero failures", FarFailuresOff(s, v));
                // (diagnostic, far.NAME=VALUE: FAR's water model's static NAME (PartHydrodynamics) set to VALUE for the run, put back after)
                foreach (KeyValuePair<string, string> kv in ctx.Config.Params.Where(kv => kv.Key.StartsWith("far.")).ToList())
                    ctx.Record(kv.Key, FarWaterSet(s, kv.Key.Substring(4), kv.Value));
                int flaps = (int)ctx.ParamDouble(P + "Flaps", d.Flaps);
                if (flaps > 0)
                    ctx.Record("flaps", FarFlaps(s, v, flaps));
                ctx.Record("plane", $"{said}; {v.vesselName}: {parts0} parts, {v.GetTotalMass():F1} t, its centre of mass {Vector3.Dot(v.CoM - v.rootPart.transform.position, v.rootPart.transform.up):F2} m ahead of its root part's origin");
                HideUI(ctx);

                // the camera following it, the view's angle fixed; it crosses the view left to right
                TestTools.SurfaceAnchor anchor = Anchor(s, body, lat, lon, 3, (float)ctx.ParamDouble(P + "CamDistance", d.CamDistance), (float)ctx.ParamDouble(P + "CamPitch", d.CamPitch));
                FlightCamera cam = FlightCamera.fetch;
                yield return Wait.Frames(10);
                Vector3 up0 = (body.GetWorldSurfacePosition(lat, lon, 0) - body.position).normalized;
                Vector3 heading = Vector3.Cross(up0, Vector3.ProjectOnPlane(cam.mainCamera.transform.forward, up0).normalized).normalized;
                ctx.Record("start", $"its lowest point {h0:F1} m over the water, {ahead:F0} m short of the aim point, {speed:F0} m/s, sinking {sink:F1} m/s, pitched {pitch0:F1} deg up");

                // set there, held a second: nose along its heading pitched up, belly down, flying along it and sinking
                Vector3 noseDir = (heading * (float)Math.Cos(pitch0 * Math.PI / 180) + up0 * (float)Math.Sin(pitch0 * Math.PI / 180)).normalized;
                Vector3 belly = -Vector3.ProjectOnPlane(up0, noseDir).normalized;
                // (banked: rolled about its nose, the wing toward the camera down)
                Quaternion attitude = Quaternion.LookRotation(belly, noseDir);
                double bank = ctx.ParamDouble(P + "Bank", d.Bank);
                if (bank != 0)
                {
                    Vector3 toCam = Vector3.ProjectOnPlane(cam.mainCamera.transform.position - v.CoM, up0);
                    Quaternion a = Quaternion.AngleAxis((float)bank, noseDir) * attitude, b = Quaternion.AngleAxis(-(float)bank, noseDir) * attitude;
                    Vector3 wing = a * Vector3.right;
                    float camWingUp = Vector3.Dot(Vector3.Dot(wing, toCam) > 0 ? wing : -wing, up0);
                    attitude = camWingUp < 0 ? a : b;
                }
                Vector3 vel = heading * (float)speed - up0 * (float)sink;
                var fixedWait = new WaitForFixedUpdate();
                double t0 = Planetarium.GetUniversalTime();
                // (held till its gear has moved too, 20 s at most; its flaps 3 s to come down)
                while (Planetarium.GetUniversalTime() - t0 < (flaps > 0 ? 3 : 1) || Planetarium.GetUniversalTime() - t0 < 20 && Ctrl.GearStates().IndexOf("ing", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Vector3d site = body.GetWorldSurfacePosition(lat, lon, 0);
                    // (a plane's craft: its root's y along the nose, z down through its belly)
                    v.SetRotation(attitude);
                    v.SetPosition(site - (Vector3d)heading * ahead + (Vector3d)up0 * h0);
                    double low = TestTools.LowestAltitude(v, body);
                    v.SetPosition(v.vesselTransform.position + up0 * (float)(h0 - low));
                    anchor.Lat = v.latitude;
                    anchor.Lon = v.longitude;
                    FlightInputHandler.state.mainThrottle = 0;
                    foreach (Part p in v.parts)
                        if (p.Rigidbody != null)
                        {
                            p.Rigidbody.velocity = vel - (Vector3)Krakensbane.GetFrameVelocity();
                            p.Rigidbody.angularVelocity = Vector3.zero;
                        }
                    yield return fixedWait;
                }
                ctx.Record("gear", Ctrl.GearStates());
                // (tipping: nose down at Spin rad/s about its centre of mass, each part moving with it)
                double spin = ctx.ParamDouble(P + "Spin", d.Spin), speed0 = 0;
                // (and what falling from its highest part's height adds: a toppling stage's top falls its length)
                double fall = Math.Sqrt(2 * 9.81 * Math.Max(0, v.parts.Max(p => body.GetAltitude(p.transform.position))));
                {
                    Vector3 w = Vector3.Cross(up0, noseDir).normalized * (float)spin, com = v.CoM;
                    foreach (Part p in v.parts)
                        if (p.Rigidbody != null)
                        {
                            if (spin != 0)
                            {
                                p.Rigidbody.angularVelocity = w;
                                p.Rigidbody.velocity += Vector3.Cross(w, p.Rigidbody.worldCenterOfMass - com);
                            }
                            speed0 = Math.Max(speed0, ((Vector3d)p.Rigidbody.velocity + Krakensbane.GetFrameVelocity()).magnitude);
                        }
                }
                // (from here its motion as recorded: LookMotion; motion=record records it, motion=physics leaves it to FAR)
                LookMotion motion = LookMotion.Start(ctx, P, v, () => body.GetWorldSurfacePosition(lat, lon, 0), pc.OutDir);
                s.Undo(motion.Dispose);

                // let go: followed every physics step; the particles round it 0.5 and 1 s after it touches the water (Looks; not
                // later: by 3 s how fast it has slowed varies, its skirt and splash cloud by a half or double)
                RestartSpray();
                SeedSpray(ctx.Param("seed") != null ? (int)ctx.ParamDouble("seed", 1) : 1);
                Dictionary<string, long> counts0 = WakeCounts.Snapshot();
                Vessel plane = v;
                // (a clip of it, the first pass's: from its letting go to 8 s after it touches the water, kept on it)
                if (pc.First)
                {
                    clipGo = Clip.Begin(Path.Combine(pc.OutDir, "clip-" + P), () => plane.CoM, new Vector2(0.5f, 0.55f), d.CropW, d.CropH, 1080);
                    // (diagnostic, clipInterval=S: a frame each S game seconds, as 0.02 for one each physics step)
                    if (ctx.Param("clipInterval") != null)
                        clipGo.GetComponent<Clip>().Interval = (float)ctx.ParamDouble("clipInterval", 1.0 / 3);
                }
                // (video=true, the first pass, windowed (the screen as drawn): Look/video-P.mp4 at 1080p (no sound), from its
                // letting go to videoSec (default 10) s after it touches the water, at the pinned frame rate; ffmpeg=PATH)
                GameObject videoGo = null;
                double videoSec = ctx.ParamDouble("videoSec", 10);
                if (pc.First && ctx.Param("video") == "true")
                {
                    videoGo = new GameObject("LookVideo");
                    var rec = videoGo.AddComponent<TestTools.Recorder>();
                    rec.Dir = pc.OutDir;
                    rec.Video = Path.Combine(pc.OutDir, $"video-{P}.mp4");
                    rec.Fps = Time.captureFramerate > 0 ? Time.captureFramerate : 50;
                    rec.Height = 1080;
                    rec.Crf = 20;
                    if (!string.IsNullOrEmpty(ctx.Param("ffmpeg")))
                        rec.Ffmpeg = ctx.Param("ffmpeg");
                    GameObject vg = videoGo;
                    s.Undo(() => Clip.End(ref vg));
                }
                // (diagnostic, partLog=true: every part each physics step -> Look/parts-P.csv, its joints' breaks and its
                // parts' deaths -> Look/events-P.txt)
                PartLog partLog = ctx.Param("partLog") == "true" ? new PartLog(pc.OutDir, pc.First ? P : $"{P}-pass{pc.Pass}", v) : null;
                // (diagnostic, countLog=true: each physics step the particles alive and made of each kind, the random state and
                // where the plane is -> Look/counts-P-passN.csv, to find the step where passes over the same motion part)
                StreamWriter countLog = null;
                if (ctx.Param("countLog") == "true")
                {
                    Directory.CreateDirectory(pc.OutDir);
                    countLog = new StreamWriter(Path.Combine(pc.OutDir, $"counts-{P}-pass{pc.Pass}.csv"));
                    countLog.WriteLine("t,frame,dt,rand,alt,speed,posMiss,velMiss," + string.Join(",", WakeCounts.Kinds.Select(k => k.Replace(' ', '_') + "_alive")) + "," +
                        string.Join(",", WakeCounts.Kinds.Select(k => k.Replace(' ', '_') + "_made")));
                    StreamWriter cl = countLog;
                    s.Undo(cl.Dispose);
                }
                // (diagnostic, splashDebug=true: the mod logs each part's splash decision near its bar to KSP.log, WakeFx.SplashDebug)
                FieldInfo splashDebug = ctx.Param("splashDebug") == "true" ? FxType()?.GetField("SplashDebug", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
                if (splashDebug != null)
                {
                    splashDebug.SetValue(null, true);
                    s.Undo(() => splashDebug.SetValue(null, false));
                    Debug.Log($"[LookTests] {P} pass {pc.Pass} let go at frame {Time.frameCount}");
                }
                double partSpeedMax = 0;
                // (its deceleration along its heading, its parts' momentum over their mass, held over 0.1 s as FAR's ditch tests
                // take it: the load the airframe feels; TM X-2445's trimmed transport about 3 g)
                double held = 0, heldMax = 0;
                Vector3d vPrev = Vector3d.zero;
                bool hasPrev = false;
                string fastest = "-";
                double tTouch = -1, pitchMin = double.MaxValue, noseDownRate = 0, prevPitch = double.NaN, prevT = 0, airSince = -1;
                int bounces = 0;
                Vector3d touchAt = Vector3d.zero;
                // (each part's first time in the water, s after the first part's)
                var partIn = new Dictionary<Part, double>();
                // (each sample over a window: 5 looks 0.2 s apart round it, each metric their mean, as the ditching is chaotic and
                // one moment's spray strays far; the wave sim round it once, PSimAt s after it touches the water (Ditch.SimAt):
                // stopped, as the sim makes a craft's waves only under 3 m/s (the analytic Kelvin wake faster), before it
                // drifts on in waves of its own)
                var schedule = d.Looks.SelectMany(c => new[] { -0.4, -0.2, 0, 0.2, 0.4 }.Select(o => (t: c + o, c, o))).OrderBy(x => x.t).ToList();
                var windows = new Dictionary<double, Window>();
                int next = 0;
                double simAt = ctx.ParamDouble(P + "SimAt", d.SimAt);
                bool simDone = false;
                t0 = Planetarium.GetUniversalTime();
                while (Planetarium.GetUniversalTime() - t0 < watch)
                {
                    yield return fixedWait;
                    v = FlightGlobals.ActiveVessel;
                    if (v == null)
                        break;
                    plane = v;
                    anchor.Lat = v.latitude;
                    anchor.Lon = v.longitude;
                    FlightInputHandler.state.mainThrottle = 0;
                    double t = Planetarium.GetUniversalTime() - t0;
                    partLog?.Step(t, body);
                    countLog?.WriteLine(CountRow(t, Time.frameCount, v, body, motion.Drift()));
                    {
                        Vector3d mom = Vector3d.zero;
                        double mm = 0;
                        foreach (Part p in v.parts)
                            if (p.Rigidbody != null)
                            {
                                mom += ((Vector3d)p.Rigidbody.velocity + Krakensbane.GetFrameVelocity()) * p.Rigidbody.mass;
                                mm += p.Rigidbody.mass;
                            }
                        Vector3d vNow = mm > 0 ? mom / mm : Vector3d.zero;
                        double dtStep = TimeWarp.fixedDeltaTime;
                        if (hasPrev && dtStep > 0)
                        {
                            double dc = -Vector3d.Dot(vNow - vPrev, (Vector3d)heading) / dtStep / 9.81;
                            held += (dc - held) * Math.Min(1, dtStep / 0.1);
                            if (tTouch >= 0)
                                heldMax = Math.Max(heldMax, held);
                        }
                        vPrev = vNow;
                        hasPrev = true;
                    }
                    // (its parts' fastest, kept after they part: a kraken flings them at many times its speed)
                    Vector3d frameVel = Krakensbane.GetFrameVelocity();
                    foreach (Part p in parts0List)
                        if (p != null && p.Rigidbody != null)
                        {
                            double ps = ((Vector3d)p.Rigidbody.velocity + frameVel).magnitude;
                            if (ps > partSpeedMax)
                            {
                                partSpeedMax = ps;
                                fastest = $"{p.partInfo?.title} at {t:F2} s";
                            }
                        }
                    int wet = v.parts.Count(p => p.WaterContact);
                    Vector3 nz = v.ReferenceTransform != null ? v.ReferenceTransform.up : v.transform.up;
                    double pt = Math.Asin(Mathf.Clamp(Vector3.Dot(nz, up0), -1, 1)) * 180 / Math.PI;
                    if (tTouch < 0 && wet > 0)
                    {
                        tTouch = t;
                        touchAt = v.CoMD;
                    }
                    foreach (Part p in v.parts)
                        if (p.WaterContact && !partIn.ContainsKey(p))
                            partIn[p] = t - tTouch;
                    if (tTouch >= 0)
                    {
                        pitchMin = Math.Min(pitchMin, pt);
                        if (!double.IsNaN(prevPitch) && t > prevT)
                            noseDownRate = Math.Max(noseDownRate, (prevPitch - pt) / (t - prevT));
                        // (a bounce: out of the water a quarter of a second or more, then back in)
                        if (wet == 0 && airSince < 0)
                            airSince = t;
                        else if (wet > 0 && airSince >= 0)
                        {
                            if (t - airSince >= 0.25)
                                bounces++;
                            airSince = -1;
                        }
                    }
                    prevPitch = pt;
                    prevT = t;
                    while (tTouch >= 0 && next < schedule.Count && t - tTouch >= schedule[next].t)
                    {
                        (double _, double c, double o) = schedule[next++];
                        if (!windows.TryGetValue(c, out Window w))
                            windows[c] = w = new Window();
                        Dictionary<string, List<Vector3>> ps = Particles(Frame.At(body, v.CoM, heading));
                        w.Add(ps, DitchKinds);
                        if (o == 0)
                            SavePng(Path.Combine(pc.OutDir, $"{P}-{c:0.#}s-side.png"), DrawParticles(ps, -80, 40, -2, 25, 6, side: true));
                        if (o > 0.3)
                            w.Emit(pc, $"{P} {c:0.#}s", DitchKinds);
                    }
                    if (tTouch >= 0 && !simDone && t - tTouch >= simAt)
                    {
                        simDone = true;
                        // (framed on it, 60 m fore and aft, 45 m abeam; the picture cropped to where the sim reaches: its square
                        // is on the active vessel while it makes waves, so should reach all of it)
                        if (Sea(Frame.At(body, v.CoM, heading), -60, 60, -45, 45, 1).TryGetValue("sim height", out Grid g))
                        {
                            pc.M($"{P} sim rms m", g.Rms((x, z) => new Vector2(x, z).magnitude < 40));
                            pc.M($"{P} sim peak m", g.MaxAbs((x, z) => new Vector2(x, z).magnitude < 40));
                            SavePng(Path.Combine(pc.OutDir, $"{P}-sim-height.png"), g.Draw(diverging: true, px: 3, crop: true));
                        }
                    }
                    if (tTouch >= 0 && t - tTouch > 8)
                        Clip.End(ref clipGo);
                    if (tTouch >= 0 && t - tTouch > videoSec)
                        Clip.End(ref videoGo);
                }
                Clip.End(ref videoGo);
                partLog?.Dispose();
                motion.Dispose();
                ctx.Record("motion", motion.Said);
                Clip.End(ref clipGo);
                Assert.True(tTouch >= 0, $"it touched the water within {watch:F0} s");
                v = FlightGlobals.ActiveVessel;
                Assert.True(v != null, "it stayed whole: no craft is left active (it broke up or was destroyed)");
                {
                    Frame f = Frame.At(body, v.CoM, heading);
                    Dictionary<string, List<Vector3>> ps = Particles(f);
                    if (ps.TryGetValue("foam", out List<Vector3> foam) && foam.Count > 0)
                        pc.M($"{P} foam trail m", Trail(foam.Where(p => Math.Abs(p.z) < 40).Select(p => -p.x), 8));
                    SavePng(Path.Combine(pc.OutDir, $"{P}-particles-top.png"), DrawParticles(ps, -250, 40, -60, 60, 2, side: false));
                    Dictionary<string, Grid> sea = Sea(f, -200, 40, -60, 60, 1);
                    if (sea.TryGetValue("foam", out Grid fm))
                    {
                        pc.M($"{P} foam map cover", fm.Share(0.1f, (x, z) => x < 0 && x > -150 && Math.Abs(z) < 30));
                        SavePng(Path.Combine(pc.OutDir, $"{P}-foam-map.png"), fm.Draw(diverging: false, px: 2));
                    }
                }
                Made(pc, P, counts0, DitchKinds);
                // how it went (recorded, not checked: FAR's water model's, not this mod's)
                double run = Vector3d.Dot(v.CoMD - touchAt, (Vector3d)heading);
                pc.M($"{P} motion touch s", tTouch);
                pc.M($"{P} motion run m", run);
                pc.M($"{P} motion pitch min deg", pitchMin);
                pc.M($"{P} motion nose down max deg/s", noseDownRate);
                pc.M($"{P} motion bounces", bounces);
                pc.M($"{P} motion parts lost", parts0 - v.parts.Count);
                pc.M($"{P} motion part speed max m/s", partSpeedMax);
                pc.M($"{P} motion run lengths", run / length);
                pc.M($"{P} motion decel held max g", heldMax);
                // (when its parts went in, after the first: one in within a second, near where the first went in, is a later part, its splash cut)
                ctx.Record("parts in", partIn.Count == 0 ? "none" : $"{partIn.Count} of {parts0} parts; " + string.Join(", ", partIn.GroupBy(kv => kv.Key.partInfo?.title ?? "?")
                    .Select(g => $"{g.Key} {string.Join("/", g.Select(kv => kv.Value.ToString("F2", CultureInfo.InvariantCulture)))} s")));
                ctx.Record("ditching", $"touched the water at {tTouch:F1} s; ran on {run:F0} m ({run / length:F1} lengths of {length:F1} m), {heldMax:F1} g at most held 0.1 s; pitch down to {pitchMin:F1} deg, its nose going down at up to {noseDownRate:F0} deg/s; " +
                                       $"{bounces} bounces; {v.parts.Count} of {parts0} parts still on it; {v.GetSrfVelocity().magnitude:F1} m/s after {watch:F0} s");
                yield return Aim(cam, Vector3.Cross(up0, heading), up0, 12, (float)ctx.ParamDouble(P + "CamDistance", d.CamDistance));
                yield return Snap.Shot(ctx, pc.Shot + P + " after");
                // (FAR's water model's, but a plane torn apart or flung shows nothing of a ditching's spray: as FAR 0.17.0.4's wet
                // wings, their lift overshooting each step, spun the Concorde up to 18 rad/s in 0.1 s and threw its parts at
                // hundreds of m/s, its splashes thousands)
                // (its speed: its fastest part's as let go, a tipping stage's top's, and a fall from its highest part's height)
                speed0 = Math.Max(speed, speed0) + fall;
                Assert.True(partSpeedMax <= 1.5 * speed0, $"no part faster than 1.5 x its {speed0:F0} m/s: {partSpeedMax:F0} m/s, {fastest} (a kraken)");
                Assert.True(v.parts.Count == parts0, $"it stayed whole: {v.parts.Count} of {parts0} parts still on it");
            }
        }

        /// <summary>
        /// A short clip at a low frame rate, for a person to see the splash and the wake move: every Interval game seconds
        /// (3 a second) the screen at Height pixels high (its width as its shape gives), cropped to CropW x CropH round
        /// Target (a world point, where Anchor puts it in the crop: 0..1 from its left and top; the crop kept in the frame),
        /// into Dir as 000.jpg, 001.jpg, ... and the interval in clip.txt (tools/look-compare.py animates them), until
        /// ended (GrabScreen).
        /// </summary>
        internal class Clip : MonoBehaviour
        {
            public string Dir;
            public Func<Vector3d> Target;
            public Vector2 Anchor = new Vector2(0.5f, 0.5f);
            public int CropW = 640, CropH = 400, Height = 540;
            public float Interval = 1f / 3;
            private int n;
            private float next;

            public static GameObject Begin(string dir, Func<Vector3d> target, Vector2 anchor, int cropW, int cropH, int height = 540)
            {
                var go = new GameObject("LookClip");
                Clip c = go.AddComponent<Clip>();
                c.Dir = dir;
                c.Target = target;
                c.Anchor = anchor;
                c.CropW = cropW;
                c.CropH = cropH;
                c.Height = height;
                return go;
            }

            public static void End(ref GameObject go)
            {
                if (go != null)
                    Destroy(go);
                go = null;
            }

            private IEnumerator Start()
            {
                Directory.CreateDirectory(Dir);
                // (the frame interval, for the animation's timing)
                File.WriteAllText(Path.Combine(Dir, "clip.txt"), FormattableString.Invariant($"interval = {Interval:G4}\n"));
                next = Time.time;
                var end = new WaitForEndOfFrame();
                while (true)
                {
                    yield return end;
                    if (Time.time + 1e-4f < next)
                        continue;
                    next = Math.Max(next + Interval, Time.time);
                    try
                    {
                        Grab();
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[LookTests] clip {Dir}: frame {n} failed, the clip ended: {e.Message}");
                        yield break;
                    }
                }
            }

            private void Grab()
            {
                Texture2D tex = null, crop = null;
                try
                {
                    tex = GrabScreen(Height);
                    int w = tex.width, h = tex.height;

                    // the crop round the target (pixel rows from the bottom, as the texture's)
                    int cw = Math.Min(CropW, w), ch = Math.Min(CropH, h);
                    Vector3 vp = FlightCamera.fetch.mainCamera.WorldToViewportPoint((Vector3)Target());
                    float px = vp.z > 0 ? vp.x * w : w / 2f, py = vp.z > 0 ? vp.y * h : h / 2f;
                    int x0 = Mathf.Clamp(Mathf.RoundToInt(px - Anchor.x * cw), 0, w - cw);
                    int y0 = Mathf.Clamp(Mathf.RoundToInt(py - (1 - Anchor.y) * ch), 0, h - ch);
                    crop = new Texture2D(cw, ch, TextureFormat.RGB24, false);
                    crop.SetPixels(tex.GetPixels(x0, y0, cw, ch));
                    crop.Apply(false);
                    File.WriteAllBytes(Path.Combine(Dir, $"{n++:D3}.jpg"), crop.EncodeToJPG(90));
                }
                finally
                {
                    if (tex != null)
                        Destroy(tex);
                    if (crop != null)
                        Destroy(crop);
                }
            }
        }

        /// <summary>The camera's target: Offset from Vessel's centre of mass, moved with it each frame.</summary>
        internal class Follow : MonoBehaviour
        {
            public Vessel Vessel;
            public Vector3 Offset;

            internal void LateUpdate()
            {
                if (Vessel != null)
                    transform.position = Vessel.CoM + Offset;
            }
        }

        // ---- frames, particles, the sea's textures

        /// <summary>A frame on the sea: origin at sea level under a point, x along a heading, y up, z = x cross y.</summary>
        private struct Frame
        {
            public Vector3 O, X, Y, Z;

            public static Frame At(CelestialBody body, Vector3d point, Vector3 heading)
            {
                Vector3 up = ((Vector3)(point - body.position)).normalized;
                Vector3 o = (Vector3)(point - (Vector3d)up * body.GetAltitude(point));
                Vector3 x = Vector3.ProjectOnPlane(heading, up).normalized;
                return new Frame { O = o, X = x, Y = up, Z = Vector3.Cross(x, up) };
            }

            public Vector3 Local(Vector3 w)
            {
                Vector3 d = w - O;
                return new Vector3(Vector3.Dot(d, X), Vector3.Dot(d, Y), Vector3.Dot(d, Z));
            }

            public Vector3 World(float x, float z) => O + X * x + Z * z;
        }

        private static MethodInfo systems, surfaces, work;

        private static MethodInfo StatsMethod(ref MethodInfo cache, string name)
        {
            if (cache == null)
            {
                Type t = AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType("WakeSplashEffects.WakeStats")).FirstOrDefault(x => x != null);
                cache = t?.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
                Assert.True(cache != null, $"WakeStats.{name} found");
            }
            return cache;
        }

        // every live particle of the mod's, by kind, in the frame
        private static Type fxType;

        private static Type FxType() => fxType ?? (fxType = AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType("WakeSplashEffects.WakeFx")).FirstOrDefault(x => x != null));

        // the spray's random sequence restarted at seed: the mod's own (WakeFx.Seed: KSP's draws on Unity's shared one, at
        // moments that differ from pass to pass, shifted it), and Unity's shared one as well, for a build without it
        internal static void SeedSpray(int seed)
        {
            UnityEngine.Random.InitState(seed);
            FxType()?.GetMethod("Seed", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, new object[] { seed });
        }

        // a replayed pass's letting go: the effects started afresh (WakeFx.Restart), so nothing they carried from the hold on
        // live physics before it (its length and flex differ from pass to pass) reaches the replay
        private static void RestartSpray() => FxType()?.GetMethod("Restart", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);

        // the spray's random state, hashed (its four private words): the mod's own if it has one, else Unity's shared one
        private static int RandHash()
        {
            object fx = FxType()?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            object st = fx != null ? FxType().GetField("rng", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(fx) ?? UnityEngine.Random.state : UnityEngine.Random.state;
            int h = 17;
            foreach (FieldInfo fi in typeof(UnityEngine.Random.State).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                h = h * 31 + fi.GetValue(st).GetHashCode();
            return h;
        }

        // a countLog row: t, the frame, its dt, the random state's hash, the plane's altitude and speed, each kind's alive and made
        private static string CountRow(double t, int frame, Vessel v, CelestialBody body, string drift)
        {
            var alive = new Dictionary<string, int>();
            foreach (KeyValuePair<ParticleSystem, string> kv in (Dictionary<ParticleSystem, string>)StatsMethod(ref systems, "Systems").Invoke(null, null))
                if (kv.Key != null)
                    alive[kv.Value] = (alive.TryGetValue(kv.Value, out int a) ? a : 0) + kv.Key.particleCount;
            Dictionary<string, long> made = WakeCounts.Snapshot();
            return FormattableString.Invariant($"{t:F3},{frame},{Time.deltaTime:G5},{RandHash():X8},{v.altitude:F4},{v.srfSpeed:F4},{drift},") +
                string.Join(",", WakeCounts.Kinds.Select(k => alive.TryGetValue(k, out int a) ? a : 0)) + "," +
                string.Join(",", WakeCounts.Kinds.Select(k => made.TryGetValue(k, out long m) ? m : 0));
        }

        private static Dictionary<string, List<Vector3>> Particles(Frame f)
        {
            var d = new Dictionary<string, List<Vector3>>();
            var all = (Dictionary<ParticleSystem, string>)StatsMethod(ref systems, "Systems").Invoke(null, null);
            foreach (KeyValuePair<ParticleSystem, string> kv in all)
            {
                ParticleSystem ps = kv.Key;
                var buf = new ParticleSystem.Particle[ps.particleCount];
                int n = ps.GetParticles(buf);
                ParticleSystem.MainModule main = ps.main;
                Transform space = main.simulationSpace == ParticleSystemSimulationSpace.Local ? ps.transform
                    : main.simulationSpace == ParticleSystemSimulationSpace.Custom ? main.customSimulationSpace : null;
                if (!d.TryGetValue(kv.Value, out List<Vector3> l))
                    d[kv.Value] = l = new List<Vector3>();
                for (int i = 0; i < n; i++)
                    l.Add(f.Local(space != null ? space.TransformPoint(buf[i].position) : buf[i].position));
            }
            return d;
        }

        private static double Pct(IEnumerable<double> values, double q)
        {
            List<double> l = values.OrderBy(x => x).ToList();
            return l.Count == 0 ? 0 : l[Math.Min(l.Count - 1, (int)(q * l.Count))];
        }

        private static double Pct(IEnumerable<float> values, double q) => Pct(values.Select(x => (double)x), q);

        // how far back a trail goes: 1 m bins of distances behind, from 0, until a gap of more than gap m
        private static double Trail(IEnumerable<float> behind, int gap)
        {
            var bins = new HashSet<int>(behind.Where(b => b >= 0).Select(b => (int)b));
            int last = 0, empty = 0;
            for (int i = 0; i < 2000 && empty <= gap; i++)
            {
                if (bins.Contains(i))
                {
                    last = i + 1;
                    empty = 0;
                }
                else
                    empty++;
            }
            return last;
        }

        /// <summary>Samples of a texture on the sea in a frame: x from x0 to x1, z from z0 to z1, every cell m.</summary>
        private sealed class Grid
        {
            public float X0, Z0, Cell;
            public int Nx, Nz;
            public float[] V;      // NaN where the texture does not reach

            public float At(int i, int k) => V[k * Nx + i];
            private float X(int i) => X0 + i * Cell;
            private float Z(int k) => Z0 + k * Cell;

            private IEnumerable<float> Where(Func<float, float, bool> inside)
            {
                for (int k = 0; k < Nz; k++)
                    for (int i = 0; i < Nx; i++)
                        if (!float.IsNaN(At(i, k)) && (inside == null || inside(X(i), Z(k))))
                            yield return At(i, k);
            }

            public double Rms(Func<float, float, bool> inside)
            {
                List<float> l = Where(inside).ToList();
                return l.Count == 0 ? 0 : Math.Sqrt(l.Sum(x => (double)x * x) / l.Count);
            }

            public double MaxAbs(Func<float, float, bool> inside) => Where(inside).Select(x => Math.Abs((double)x)).DefaultIfEmpty(0).Max();

            public double Share(float over, Func<float, float, bool> inside = null)
            {
                List<float> l = Where(inside).ToList();
                return l.Count == 0 ? 0 : l.Count(x => x > over) / (double)l.Count;
            }

            // the trail behind x = 0 (|z| < 20): rows back from 0 with any cell over, until a gap of gap m
            public double Trail(float over, int gap)
            {
                var behind = new List<float>();
                for (int i = 0; i < Nx; i++)
                    if (X(i) <= 0)
                        for (int k = 0; k < Nz; k++)
                            if (Math.Abs(Z(k)) < 20 && At(i, k) > over)
                            {
                                behind.Add(-X(i));
                                break;
                            }
                return LookTests.Trail(behind, gap);
            }

            // x across, z up the picture (x forward to the right), px pixels a cell; heights red up, blue down, white at
            // 0, full colour at HeightScale m and past it (one scale for every run, so a change in size shows)
            public const float HeightScale = 0.15f;

            // (crop: only the box the texture reaches, when it reaches any of it)
            public Texture2D Draw(bool diverging, int px, bool crop = false)
            {
                int i0 = 0, i1 = Nx - 1, k0 = 0, k1 = Nz - 1;
                if (crop && V.Any(x => !float.IsNaN(x)))
                {
                    i0 = Nx; i1 = -1; k0 = Nz; k1 = -1;
                    for (int k = 0; k < Nz; k++)
                        for (int i = 0; i < Nx; i++)
                            if (!float.IsNaN(At(i, k)))
                            {
                                i0 = Math.Min(i0, i); i1 = Math.Max(i1, i); k0 = Math.Min(k0, k); k1 = Math.Max(k1, k);
                            }
                }
                int w = i1 - i0 + 1, h = k1 - k0 + 1;
                var img = new Color32[w * h];
                for (int k = 0; k < h; k++)
                    for (int i = 0; i < w; i++)
                    {
                        float a = At(i0 + i, k0 + k);
                        Color c;
                        if (float.IsNaN(a))
                            c = new Color(0.25f, 0.25f, 0.25f);
                        else if (diverging)
                        {
                            float s = Mathf.Clamp(a / HeightScale, -1, 1);
                            c = s >= 0 ? Color.Lerp(Color.white, new Color(0.8f, 0.1f, 0.1f), s) : Color.Lerp(Color.white, new Color(0.1f, 0.2f, 0.8f), -s);
                        }
                        else
                            c = Color.Lerp(new Color(0.02f, 0.1f, 0.2f), Color.white, Mathf.Clamp01(a));
                        img[k * w + i] = c;
                    }
                return Scaled(img, w, h, px);
            }
        }

        // the sea's textures sampled in the frame: "sim height", "sim foam", and "foam" (the near foam map where it
        // reaches, else the far one; only with Scatterer)
        private static Dictionary<string, Grid> Sea(Frame f, float x0, float x1, float z0, float z1, float cell)
        {
            var d = new Dictionary<string, Grid>();
            var all = (Dictionary<string, KeyValuePair<Texture, Matrix4x4>>)StatsMethod(ref surfaces, "Surfaces").Invoke(null, null);
            var read = new Dictionary<string, (Texture2D tex, Matrix4x4 m)>();
            try
            {
                foreach (KeyValuePair<string, KeyValuePair<Texture, Matrix4x4>> kv in all)
                    read[kv.Key] = (Read(kv.Value.Key, 1024), kv.Value.Value);
                Grid Make(params string[] names)
                {
                    var g = new Grid { X0 = x0, Z0 = z0, Cell = cell, Nx = (int)((x1 - x0) / cell) + 1, Nz = (int)((z1 - z0) / cell) + 1 };
                    g.V = new float[g.Nx * g.Nz];
                    for (int k = 0; k < g.Nz; k++)
                        for (int i = 0; i < g.Nx; i++)
                        {
                            Vector3 w = f.World(x0 + i * cell, z0 + k * cell);
                            float val = float.NaN;
                            foreach (string n in names)
                            {
                                if (!read.TryGetValue(n, out var r))
                                    continue;
                                Vector4 p = new Vector4(w.x, w.y, w.z, 1);
                                float u = Vector4.Dot(r.m.GetRow(0), p), vv = Vector4.Dot(r.m.GetRow(1), p);
                                if (u < 0.01f || u > 0.99f || vv < 0.01f || vv > 0.99f)
                                    continue;
                                val = r.tex.GetPixelBilinear(u, vv).r;
                                break;
                            }
                            g.V[k * g.Nx + i] = val;
                        }
                    return g;
                }
                if (read.ContainsKey("sim height"))
                    d["sim height"] = Make("sim height");
                if (read.ContainsKey("sim foam"))
                    d["sim foam"] = Make("sim foam");
                if (read.ContainsKey("foam map") || read.ContainsKey("near foam map"))
                    d["foam"] = Make("near foam map", "foam map");
            }
            finally
            {
                foreach (var r in read.Values)
                    UnityEngine.Object.Destroy(r.tex);
            }
            return d;
        }

        // the foam on the sea within SeaFoamR m of the frame's origin, now: "TAG foam cover" (its particles') and, at the
        // frame's end, "TAG foam on screen" (as drawn: against sea, the sea's brightness there before, SeaOnScreen's)
        private const float SeaFoamR = 15;

        private static IEnumerator SeaFoam(PassCtx pc, string tag, Frame f, float sea)
        {
            pc.M($"{tag} foam cover", FoamCover(f, SeaFoamR));
            yield return new WaitForEndOfFrame();
            pc.M($"{tag} foam on screen", ScreenFoam(f, SeaFoamR, sea));
        }

        // the share of the sea within r m of the frame's origin that the surface foam's particles cover (foam, splash
        // foam, upwell, on the water): each a disc as big as its streak (the area of its size), as opaque as its colour's
        // alpha (their fade), laid over cells 0.5 m (each cell: 1 - the product of what each lets through), averaged over
        // the cells. What the particles would cover, not what is drawn: the same on every GPU (ScreenFoam sees the drawing)
        private static double FoamCover(Frame f, float r)
        {
            const float cell = 0.5f;
            int n = Mathf.CeilToInt(r / cell), side = 2 * n + 1;
            var through = new float[side * side];
            for (int i = 0; i < through.Length; i++)
                through[i] = 1;
            var all = (Dictionary<ParticleSystem, string>)StatsMethod(ref systems, "Systems").Invoke(null, null);
            foreach (KeyValuePair<ParticleSystem, string> kv in all)
            {
                ParticleSystem ps = kv.Key;
                if (ps == null || !(kv.Value.Contains("foam") || kv.Value == "upwell"))
                    continue;
                var buf = new ParticleSystem.Particle[ps.particleCount];
                int cnt = ps.GetParticles(buf);
                ParticleSystem.MainModule main = ps.main;
                Transform space = main.simulationSpace == ParticleSystemSimulationSpace.Local ? ps.transform
                    : main.simulationSpace == ParticleSystemSimulationSpace.Custom ? main.customSimulationSpace : null;
                for (int p = 0; p < cnt; p++)
                {
                    Vector3 at = f.Local(space != null ? space.TransformPoint(buf[p].position) : buf[p].position);
                    float a = buf[p].GetCurrentColor(ps).a / 255f;
                    if (Math.Abs(at.y) > 1 || a <= 0)
                        continue;
                    Vector3 s3 = buf[p].GetCurrentSize3D(ps);
                    float rad = 0.5f * Mathf.Sqrt(Mathf.Abs(s3.x * s3.y));
                    int ci = Mathf.RoundToInt(at.x / cell) + n, ck = Mathf.RoundToInt(at.z / cell) + n;
                    if (rad < 0.6f * cell)
                    {
                        // (smaller than a cell: its share of the nearest)
                        if (ci >= 0 && ci < side && ck >= 0 && ck < side)
                            through[ck * side + ci] *= 1 - a * Mathf.Min(1, Mathf.PI * rad * rad / (cell * cell));
                        continue;
                    }
                    int reach = Mathf.CeilToInt(rad / cell);
                    for (int k = Math.Max(0, ck - reach); k <= Math.Min(side - 1, ck + reach); k++)
                        for (int i = Math.Max(0, ci - reach); i <= Math.Min(side - 1, ci + reach); i++)
                        {
                            float dx = (i - n) * cell - at.x, dz = (k - n) * cell - at.z;
                            if (dx * dx + dz * dz <= rad * rad)
                                through[k * side + i] *= 1 - a;
                        }
                }
            }
            double sum = 0;
            int cells = 0;
            for (int k = 0; k < side; k++)
                for (int i = 0; i < side; i++)
                {
                    float x = (i - n) * cell, z = (k - n) * cell;
                    if (x * x + z * z <= r * r)
                    {
                        sum += 1 - through[k * side + i];
                        cells++;
                    }
                }
            return sum / cells;
        }

        // the share of the sea within r m of the frame's origin drawn as foam on the screen now: over 0.3 brighter than
        // the sea there before the splash (sea: SeaOnScreen's; KSP's sea about 0.35, Scatterer's 0.2, whose painted foam is
        // a pale blue-grey under a fixed cut. Not the open sea round it then: the splash's haze over that raised it).
        // Called at the frame's end. As drawn (particles or the painted foam map), so it differs by GPU and setup; but it
        // alone saw CI's Windows splash foam drawn as a faint ring (6 s on: under 4% of the sea bright, against 36 - 44%)
        private static double ScreenFoam(Frame f, float r, float sea)
        {
            List<float> l = ScreenLuma(f, r);
            return l.Count == 0 ? 0 : l.Count(x => x > sea + 0.3f) / (double)l.Count;
        }

        // the sea's brightness within r m of the frame's origin on the screen now: the median of ScreenLuma's. Called at
        // the frame's end, before anything is on the sea
        private static float SeaOnScreen(Frame f, float r)
        {
            List<float> l = ScreenLuma(f, r);
            l.Sort();
            return l.Count == 0 ? 0 : l[l.Count / 2];
        }

        // the screen's luminance at points every 0.5 m on the sea within r m of the frame's origin, those off the screen
        // or behind a part (a ray from the camera) left out
        private static List<float> ScreenLuma(Frame f, float r)
        {
            const float step = 0.5f;
            Camera cam = FlightCamera.fetch.mainCamera;
            Vector3 eye = cam.transform.position;
            var l = new List<float>();
            Texture2D tex = GrabScreen(540);
            try
            {
                int n = Mathf.FloorToInt(r / step);
                for (int k = -n; k <= n; k++)
                    for (int i = -n; i <= n; i++)
                    {
                        float x = i * step, z = k * step;
                        if (x * x + z * z > r * r)
                            continue;
                        Vector3 w = f.World(x, z), vp = cam.WorldToViewportPoint(w), d = w - eye;
                        if (vp.z <= 0 || vp.x < 0 || vp.x >= 1 || vp.y < 0 || vp.y >= 1)
                            continue;
                        if (Physics.Raycast(eye, d.normalized, out RaycastHit hit, d.magnitude - 0.2f, 1) && hit.collider.GetComponentInParent<Part>() != null)
                            continue;
                        Color c = tex.GetPixel((int)(vp.x * tex.width), (int)(vp.y * tex.height));
                        l.Add(0.299f * c.r + 0.587f * c.g + 0.114f * c.b);
                    }
            }
            finally
            {
                UnityEngine.Object.Destroy(tex);
            }
            return l;
        }

        // the screen now, height pixels high (its width as its shape gives); the caller destroys it. -batchmode draws no
        // frames: there the screen's cameras are drawn into it, as KspTest's Snap draws a screenshot. Windowed, called at
        // the frame's end
        internal static Texture2D GrabScreen(int height)
        {
            int h = height, w = Mathf.RoundToInt(height * (float)Screen.width / Mathf.Max(1, Screen.height));
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
            RenderTexture prev = RenderTexture.active;
            try
            {
                if (Application.isBatchMode)
                {
                    RenderTexture.active = rt;
                    GL.Clear(true, true, Color.black);
                    foreach (Camera c in Camera.allCameras.Where(c => c.targetTexture == null).OrderBy(c => c.depth).ToList())
                    {
                        c.targetTexture = rt;
                        try
                        {
                            c.Render();
                        }
                        finally
                        {
                            c.targetTexture = null;
                        }
                    }
                }
                else
                {
                    Texture2D screen = ScreenCapture.CaptureScreenshotAsTexture();
                    try
                    {
                        Graphics.Blit(screen, rt);
                    }
                    finally
                    {
                        UnityEngine.Object.Destroy(screen);
                    }
                }
                var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply(false);
                return tex;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // a texture's red channel read back, halved (bilinear: a box filter) until no wider than max
        private static Texture2D Read(Texture t, int max)
        {
            RenderTexture prev = RenderTexture.active;
            int w = t.width, h = t.height;
            RenderTexture cur = null;
            Texture src = t;
            while (w > max || h > max || cur == null)
            {
                if (w > max) w /= 2;
                if (h > max) h /= 2;
                RenderTexture next = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                next.filterMode = FilterMode.Bilinear;
                Graphics.Blit(src, next);
                if (cur != null)
                    RenderTexture.ReleaseTemporary(cur);
                cur = next;
                src = cur;
            }
            var tex = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            RenderTexture.active = cur;
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply(false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(cur);
            return tex;
        }

        private static readonly Dictionary<string, Color32> KindColours = new Dictionary<string, Color32>
        {
            ["foam"] = new Color32(230, 230, 230, 255), ["splash foam"] = new Color32(180, 220, 255, 255), ["upwell"] = new Color32(120, 200, 200, 255),
            ["skirt"] = new Color32(255, 160, 40, 255), ["sheet"] = new Color32(255, 80, 80, 255), ["spray"] = new Color32(80, 160, 255, 255),
            ["slam spray"] = new Color32(160, 80, 255, 255), ["splash cloud"] = new Color32(80, 220, 80, 255), ["mist"] = new Color32(255, 255, 120, 255),
            ["splash mist"] = new Color32(200, 200, 90, 255), ["haze"] = new Color32(150, 150, 150, 255),
        };

        // the particles as dots, by kind: from above (x right, z up the picture) or the side (x right, height up), ppm px a metre
        private static Texture2D DrawParticles(Dictionary<string, List<Vector3>> ps, float x0, float x1, float y0, float y1, int ppm, bool side)
        {
            int w = (int)((x1 - x0) * ppm), h = (int)((y1 - y0) * ppm);
            var px = new Color32[w * h];
            var sea = new Color32(10, 30, 50, 255);
            for (int i = 0; i < px.Length; i++)
                px[i] = sea;
            if (side)
            {
                int row = (int)((0 - y0) * ppm);
                for (int i = 0; row >= 0 && row < h && i < w; i++)
                    px[row * w + i] = new Color32(60, 90, 120, 255);
            }
            foreach (KeyValuePair<string, List<Vector3>> kv in ps)
            {
                Color32 c = KindColours.TryGetValue(kv.Key, out Color32 k) ? k : new Color32(255, 0, 255, 255);
                foreach (Vector3 p in kv.Value)
                {
                    int i = (int)((p.x - x0) * ppm), j = (int)(((side ? p.y : p.z) - y0) * ppm);
                    if (i >= 0 && i < w && j >= 0 && j < h)
                        px[j * w + i] = c;
                }
            }
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.SetPixels32(px);
            tex.Apply();
            return tex;
        }

        // a picture made px times bigger, each cell a block
        private static Texture2D Scaled(Color32[] img, int w, int h, int px)
        {
            px = Math.Max(1, px);
            var big = new Color32[w * px * h * px];
            for (int j = 0; j < h * px; j++)
                for (int i = 0; i < w * px; i++)
                    big[j * w * px + i] = img[(j / px) * w + i / px];
            var tex = new Texture2D(w * px, h * px, TextureFormat.RGB24, false);
            tex.SetPixels32(big);
            tex.Apply();
            return tex;
        }

        private static void SavePng(string path, Texture2D tex)
        {
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }

        // the free camera turned until it looks along look (level part), pitch deg down, dist m off: FREE mode's heading
        // is about the vessel's own frame, so it is found by trying
        private static IEnumerator Aim(FlightCamera cam, Vector3 look, Vector3 up, float pitch, float dist)
        {
            cam.setModeImmediate(FlightCamera.Modes.FREE);
            cam.SetDistanceImmediate(dist);
            cam.camPitch = pitch * Mathf.Deg2Rad;
            Vector3 want = Vector3.ProjectOnPlane(look, up).normalized;
            float Err() => Vector3.SignedAngle(want, Vector3.ProjectOnPlane(cam.transform.forward, up).normalized, up);
            for (int i = 0; i < 6; i++)
            {
                yield return null;
                yield return null;
                float e0 = Err(), h0 = cam.camHdg;
                if (Math.Abs(e0) < 1)
                    break;
                cam.camHdg = h0 + 0.2f;
                yield return null;
                yield return null;
                float slope = Mathf.DeltaAngle(e0, Err()) / 0.2f;
                cam.camHdg = Math.Abs(slope) > 1 ? h0 - e0 / slope : h0;
            }
            yield return Wait.Frames(5);
        }
    }

    /// <summary>Diagnostic (a look test's partLog=true): every part of a vessel each physics step, to tell a kraken from a
    /// real load. Per part: its height over the sea, its speed, its speed off the parts' mean, its acceleration (from its
    /// velocity's change, in g; Krakensbane's frame taken out), its spin, its joint's force, whether wet; the parts kept
    /// after they part. Joint breaks and part deaths to an event file with the time.</summary>
    internal class PartLog : IDisposable
    {
        private readonly StreamWriter csv, events;
        private readonly List<Part> parts;
        private readonly Dictionary<Part, Vector3d> prevVel = new Dictionary<Part, Vector3d>();
        private double prevT = double.NaN, t;

        public PartLog(string dir, string name, Vessel v)
        {
            Directory.CreateDirectory(dir);
            parts = v.parts.ToList();
            csv = new StreamWriter(Path.Combine(dir, $"parts-{name}.csv"));
            csv.WriteLine("t,i,part,vessel,alt,speed,relSpeed,accelG,spin,jointForce,wet,wx,wy,wz,bottomFailed,openArea,flood,heldKPa,stripKPa");
            events = new StreamWriter(Path.Combine(dir, $"events-{name}.txt"));
            for (int i = 0; i < parts.Count; i++)
                events.WriteLine($"part {i}: {parts[i].partInfo?.name} ({parts[i].partInfo?.title}), parent {parts.IndexOf(parts[i].parent)}, {parts[i].mass + parts[i].GetResourceMass():F2} t");
            GameEvents.onPartJointBreak.Add(OnBreak);
            GameEvents.onPartDie.Add(OnDie);
            GameEvents.onPartExplode.Add(OnExplode);
        }

        private string Name(Part p) => p == null ? "-" : $"{parts.IndexOf(p)} {p.partInfo?.name}";

        private void OnBreak(PartJoint j, float force) =>
            events.WriteLine(FormattableString.Invariant($"{t:F3} joint break: child {Name(j?.Child)} from {Name(j?.Parent)}, force {force:G4}"));

        private void OnDie(Part p) => events.WriteLine(FormattableString.Invariant($"{t:F3} died: {Name(p)}"));

        private void OnExplode(GameEvents.ExplosionReaction r) =>
            events.WriteLine(FormattableString.Invariant($"{t:F3} explosion: distance {r.distance:F1}, magnitude {r.magnitude:F2}"));

        public void Step(double time, CelestialBody body)
        {
            t = time;
            double dt = t - prevT;
            Vector3d frame = Krakensbane.GetFrameVelocity();
            var vel = new Dictionary<Part, Vector3d>();
            Vector3d sum = Vector3d.zero;
            double m = 0;
            foreach (Part p in parts)
                if (p != null && p.Rigidbody != null)
                {
                    Vector3d u = (Vector3d)p.Rigidbody.velocity + frame;
                    vel[p] = u;
                    sum += u * p.Rigidbody.mass;
                    m += p.Rigidbody.mass;
                }
            Vector3d mean = m > 0 ? sum / m : Vector3d.zero;
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p == null || !vel.TryGetValue(p, out Vector3d u))
                    continue;
                double acc = prevVel.TryGetValue(p, out Vector3d u0) && dt > 0 ? (u - u0).magnitude / dt / 9.81 : double.NaN;
                double alt = body.GetAltitude(p.transform.position);
                float jf = p.attachJoint != null && p.attachJoint.Joint != null ? p.attachJoint.Joint.currentForce.magnitude : float.NaN;
                Vector3 w = p.transform.InverseTransformDirection(p.Rigidbody.angularVelocity);   // (its spin about its own axes: x pitch, y roll, z yaw on a plane's root)
                string water = Water(p);
                csv.WriteLine(FormattableString.Invariant(
                    $"{t:F3},{i},{p.partInfo?.name},{p.vessel?.persistentId},{alt:F2},{u.magnitude:F2},{(u - mean).magnitude:F2},{acc:F1},{p.Rigidbody.angularVelocity.magnitude:F2},{jf:G4},{(p.WaterContact ? 1 : 0)},{w.x:F3},{w.y:F3},{w.z:F3},{water}"));
            }
            prevVel.Clear();
            foreach (var kv in vel)
                prevVel[kv.Key] = kv.Value;
            prevT = t;
        }

        // (FAR's water state on the part, by reflection: its bottom failed, its hole (m2), the water in it (m3), its held and its
        // most loaded strip's pressure (kPa))
        private static FieldInfo fState, fHydro, fFailed, fOpen, fFlood, fHeld, fStrip;

        private static string Water(Part p)
        {
            PartModule m = p.Modules.Contains("FARAeroPartModule") ? p.Modules["FARAeroPartModule"] : null;
            if (m == null)
                return ",,,,";
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            if (fState == null)
            {
                fState = m.GetType().GetField("waterState", all);
                fHydro = m.GetType().GetField("hydrodynamics", all);
            }
            object st = fState?.GetValue(m), hd = fHydro?.GetValue(m);
            if (st != null && fFailed == null)
            {
                fFailed = st.GetType().GetField("BottomFailed", all);
                fOpen = st.GetType().GetField("OpenArea", all);
                fFlood = st.GetType().GetField("FloodVolume", all);
            }
            if (hd != null && fHeld == null)
            {
                fHeld = hd.GetType().GetField("HeldPressure", all);
                fStrip = hd.GetType().GetField("LastStripPressure", all);
            }
            string F(FieldInfo f, object o, double k = 1) => f != null && o != null ? FormattableString.Invariant($"{Convert.ToDouble(f.GetValue(o)) * k:G4}") : "";
            return $"{(st != null && fFailed != null && (bool)fFailed.GetValue(st) ? 1 : 0)},{F(fOpen, st)},{F(fFlood, st)},{F(fHeld, hd, 0.001)},{F(fStrip, hd, 0.001)}";
        }

        public void Dispose()
        {
            GameEvents.onPartJointBreak.Remove(OnBreak);
            GameEvents.onPartDie.Remove(OnDie);
            GameEvents.onPartExplode.Remove(OnExplode);
            csv.Dispose();
            events.Dispose();
        }
    }

    /// <summary>A part's mass change (Look_ConcordeDitching's dry mass scaled): Delta tonnes, fixed.</summary>
    public class LookMassScale : PartModule, IPartMassModifier
    {
        public float Delta;
        public float GetModuleMass(float defaultMass, ModifierStagingSituation sit) => Delta;
        public ModifierChangeWhen GetModuleMassChangeWhen() => ModifierChangeWhen.FIXED;
    }
}
