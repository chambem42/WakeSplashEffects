using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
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
    /// across GPUs and particle seeds where a screenshot diff would not.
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
        private static bool Unchecked(string name) => name.Contains(" sim peak ");

        private static double Tol(string name, double b)
        {
            double rel = name.EndsWith(" top m") ? 0.75 : name.StartsWith("splash") && name.Contains(" sheet ") ? 0.5 : 0.35;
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

        /// <summary>
        /// An Apollo-size capsule (crafts/Splash Apollo Pod.craft; 4 t: mass param) dropped from 20 m (dropHeight) onto the
        /// sea at noon, hanging as under its parachutes (capsuleTilt, capsuleTiltAzimuth, capsuleCoM: Splash_ApolloPodDrops'),
        /// watched from 30 m off, 8 deg down: its particles at 0.5, 1 and 3 s after it reaches the water, the wave sim and
        /// foam map round the spot at 3 s, a screenshot at each. Then a small boat's hull (crafts/NACA 11-A.craft, a flying
        /// boat's, 5 t: hullMass, hullCgFwd, hullCgHeight) launched in its place, put on the water and pushed ahead at 6 m/s
        /// (driveSpeed) for 20 s (driveSec), its heading held, free to heave, trim and roll: its particles and the sea behind it (foam
        /// trail, the sim's waves), shot from high behind it and low beside it. The frame rate held at fps (default 50)
        /// game frames a game second, as the particles' emission depends on it. Writes Look/look.csv (every metric, its
        /// band and whether it is in it) and Look/*.png: the particles seen from above and the side, the sim's height and
        /// the foam map in the craft's frame. Look/clip-splash/, clip-wake/ and clip-wake-side/: short clips at 3 frames a
        /// second, cropped to the splash, the hull and its trail from high behind, and its spray from low beside (the
        /// first pass's; tools/look-compare.py makes animations of them). Fails on a metric off its setup's baseline
        /// (look-baseline.txt, Tol), or on nothing drawn at all. With Scatterer, run it windowed: -batchmode draws the
        /// cameras only for the screenshots and clips, so nothing is painted on its sea.
        /// record=N (after a change meant to alter the look): N passes, back to the capsule between them, and their mean
        /// written as this setup's section of look-baseline.txt in the source tree (and to Look/look-baseline.txt); then
        /// it fails only on nothing drawn.
        /// </summary>
        // (2400 s: CI's Linux runner takes 15 min, its frames pinned at 50 a game second)
        [UITest(Kind = "Check", Mods = SplashTests.Mods, StartsAt = StartState.Flight, Craft = "Splash Apollo Pod", CraftDir = "VAB", LaunchSite = "LaunchPad", TimeoutSec = 2400)]
        public static IEnumerator Look_SplashAndWake(TestContext ctx)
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
            string setup = Setup();

            var runs = new List<List<(string name, double value)>>();
            for (int pass = 1; pass <= passes; pass++)
            {
                if (pass > 1)
                    yield return Nav.Restart(ctx);
                var metrics = new List<(string name, double value)>();
                bool foamMapSeen = false;
                yield return Pass(ctx, outDir, pass > 1 ? $"pass {pass} " : "", painted, metrics, seen => foamMapSeen = seen);
                string which = passes > 1 ? $" (pass {pass})" : "";
                Assert.True(metrics.Any(m => m.name == "splash spray made" && m.value > 0), "the splash made spray" + which);
                Assert.True(metrics.Any(m => m.name == "wake foam trail m" && m.value > 5), "the wake left a foam trail" + which);
                Assert.True(metrics.Any(m => m.name == "wake sim rms behind m" && m.value > 0), "the wave sim made waves behind it" + which);
                if (painted)
                    Assert.True(foamMapSeen, "with Scatterer: the wake's foam painted on its ocean (a foam map drawn)" + which);
                runs.Add(metrics);
            }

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
                string copy = Path.Combine(outDir, BaselineFile), src = SourceBaselinePath();
                File.WriteAllText(copy, WithSection(BuiltInBaseline(), setup, section));
                if (src != null && File.Exists(src))
                {
                    WriteSection(src, setup, section);
                    ctx.Record("baseline", $"{setup}: {measured.Count} metrics recorded, the mean of {passes} passes, to {src}");
                }
                else
                    ctx.Record("baseline", $"{setup}: {measured.Count} metrics recorded, the mean of {passes} passes, to {copy} (no source tree here: copy its section into {BaselineFile})");
                ctx.Record("baseline spread", string.Join(", ", widest));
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
                    if (!measured.Any(m => m.name == kv.Key) && !UnderMinAlive(measured, kv.Key))
                        off.Add($"{kv.Key} not measured (expected about {kv.Value:G4})");
            File.WriteAllText(Path.Combine(outDir, "look.csv"), csv.ToString());
            ctx.Record("metrics", string.Join("; ", measured.Select(m => $"{m.name} {m.value:G4}")));
            if (!record)
                Assert.True(off.Count == 0, $"off their baseline: {string.Join("; ", off)}");
        }

        // a kind's height or reach not measured as under MinAlive of it were alive this run (its count still checked: its
        // band reaches below MinAlive, the wake's mist's to about 90)
        private static bool UnderMinAlive(List<(string name, double value)> measured, string name)
        {
            foreach (string suffix in new[] { " top m", " reach m" })
                if (name.EndsWith(suffix))
                {
                    string alive = name.Substring(0, name.Length - suffix.Length) + " alive";
                    return measured.Any(m => m.name == alive && m.value < MinAlive);
                }
            return false;
        }

        // a baseline value as written: 4 significant figures
        private static string Fmt(double v) => v.ToString("G4", CultureInfo.InvariantCulture).ToLowerInvariant();

        // the wake's hull (crafts/NACA 11-A.craft, from FAR's KspTests: NACA TN 470's Model 11-A flying-boat hull at a 2 m
        // beam, 11.3 m long; one CustomProceduralParts Spine, bow the part's +y, its main step at its middle, its keel there
        // HullKeelAtStep m below the Spine's axis)
        private const string HullCraft = "NACA 11-A";
        private const double HullKeelAtStep = 14.0 * 2 / 17;

        // the crafts this test launches (each launch leaves the one before in the world: a capsule floating where the hull
        // is put down, the passes' capsules where the next lands)
        private static readonly string[] LookCrafts = { "Splash Apollo Pod", HullCraft };

        /// <summary>Every craft this test launched but the active one taken out of the world, then a few frames.</summary>
        private static IEnumerator ClearOthers()
        {
            Vessel keep = FlightGlobals.ActiveVessel;
            foreach (Vessel o in FlightGlobals.Vessels.ToList())
                if (o != null && o != keep && LookCrafts.Contains(o.vesselName))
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
        /// One pass of Look_SplashAndWake: the drop and the drive, their metrics added to metrics, the screenshots' names
        /// after shotPrefix, foamMapSeen told whether a foam map was drawn.
        /// </summary>
        private static IEnumerator Pass(TestContext ctx, string outDir, string shotPrefix, bool painted, List<(string name, double value)> metrics, Action<bool> foamMapSeen)
        {
            double mass = ctx.ParamDouble("mass", 4), dropHeight = ctx.ParamDouble("dropHeight", 20);
            double speed = ctx.ParamDouble("driveSpeed", 6), driveSec = ctx.ParamDouble("driveSec", 20);
            int fps = (int)ctx.ParamDouble("fps", 50);   // (0: as fast as it runs)
            void M(string name, double value) => metrics.Add((name, value));

            bool crashWas = CheatOptions.NoCrashDamage, jointsWas = CheatOptions.UnbreakableJoints;
            int captureWas = Time.captureFramerate;
            bool overlayWas = TestRunner.HideOverlay;
            CheatOptions.NoCrashDamage = true;
            CheatOptions.UnbreakableJoints = true;
            GameObject anchorGo = null, driverGo = null, clipGo = null, followGo = null;
            try
            {
                // (KspTest's status box off the screen: out of the clips, windowed)
                TestRunner.HideOverlay = true;
                yield return ClearOthers();
                if (ctx.Param("noon") != "false")
                    yield return TestTools.Noon(ctx);
                yield return Wait.Seconds(3);
                if (fps > 0)
                    Time.captureFramerate = fps;
                string said = null;
                yield return TestTools.PutOnWater(s => said = s);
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
                if (ctx.Param("hideUI") != "false")
                    GameEvents.onHideUI.Fire();

                // ---- the splash: watched from a fixed point 4 m over the spot
                anchorGo = new GameObject("LookCameraAnchor");
                var anchor = anchorGo.AddComponent<TestTools.SurfaceAnchor>();
                anchor.Body = body;
                anchor.Lat = lat;
                anchor.Lon = lon;
                anchor.Alt = 4;
                anchor.Update0();
                FlightCamera cam = FlightCamera.fetch;
                cam.setModeImmediate(FlightCamera.Modes.FREE);
                cam.minPitch = -0.5f;
                cam.SetTargetTransform(anchorGo.transform);
                cam.SetDistanceImmediate(30);
                cam.camPitch = 8 * Mathf.Deg2Rad;
                cam.camHdg = 0;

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
                // (the mod's random draws seeded: the same splash each run, as far as the physics repeats)
                UnityEngine.Random.InitState(ctx.Param("seed") != null ? (int)ctx.ParamDouble("seed", 1) : 1);
                Dictionary<string, long> counts0 = WakeCounts.Snapshot();
                double fall = Math.Sqrt(2 * dropHeight / 9.81);
                // (a clip of it, the first pass's: from its release to 6 s after it reaches the water, cropped to the falling
                // capsule and the splash round the spot)
                if (shotPrefix == "")
                    clipGo = Clip.Begin(Path.Combine(outDir, "clip-splash"), () => body.GetWorldSurfacePosition(lat, lon, 0),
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
                    Dictionary<string, List<Vector3>> ps = Particles(f);
                    foreach (string kind in new[] { "skirt", "sheet", "spray", "splash cloud", "splash foam", "mist" })
                    {
                        List<Vector3> pts = ps.TryGetValue(kind, out var l) ? l : new List<Vector3>();
                        M($"{tag} {kind} alive", pts.Count);
                        if (pts.Count >= MinAlive && !kind.Contains("foam"))
                        {
                            M($"{tag} {kind} top m", Pct(pts.Select(p => p.y), 0.95));
                            M($"{tag} {kind} reach m", Pct(pts.Select(p => new Vector2(p.x, p.z).magnitude), 0.95));
                        }
                    }
                    SavePng(Path.Combine(outDir, $"splash-{at:0.#}s-side.png"), DrawParticles(ps, -25, 25, -2, 20, 12, side: true));
                    if (at >= 3)
                    {
                        Dictionary<string, Grid> sea = Sea(f, -30, 30, -30, 30, 0.5f);
                        if (sea.TryGetValue("sim height", out Grid hgt))
                        {
                            // (outside 8 m: the capsule, 3.9 m across, drifts a few metres once down; its own bobbing kept out)
                            M($"{tag} sim rms m", hgt.Rms((x, z) => new Vector2(x, z).magnitude > 8));
                            M($"{tag} sim peak m", hgt.MaxAbs((x, z) => new Vector2(x, z).magnitude > 8));
                            SavePng(Path.Combine(outDir, "splash-3s-sim-height.png"), hgt.Draw(diverging: true, px: 4));
                        }
                        if (sea.TryGetValue("foam", out Grid fm))
                        {
                            M($"{tag} foam map cover", fm.Share(0.1f));
                            SavePng(Path.Combine(outDir, "splash-3s-foam-map.png"), fm.Draw(diverging: false, px: 4));
                        }
                    }
                    yield return Snap.Shot(ctx, shotPrefix + tag);
                }
                Dictionary<string, long> splashCounts = WakeCounts.Delta(counts0, WakeCounts.Snapshot());
                foreach (string kind in new[] { "skirt", "sheet", "spray", "splash cloud", "mist", "splash foam" })
                    M($"splash {kind} made", WakeCounts.Get(splashCounts, kind));
                while (Planetarium.GetUniversalTime() - tHit < 6)
                    yield return fixedWait;
                Clip.End(ref clipGo);

                // ---- the wake: a small boat's hull (NACA 11-A, FAR's: a flying boat's, 11.3 m long, 2 m beam, a step), launched
                // in place of the capsule, put on the water bow east, keel down, and pushed ahead
                yield return Nav.EnsureState(ctx, StartState.Flight, ctx.CraftPath(HullCraft), "Runway");
                yield return ClearOthers();
                if (ctx.Param("noon") != "false")
                    yield return TestTools.Noon(ctx);
                yield return Wait.Seconds(3);
                if (ctx.Param("hideUI") != "false")
                    GameEvents.onHideUI.Fire();
                v = FlightGlobals.ActiveVessel;
                body = v.mainBody;
                cam = FlightCamera.fetch;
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
                yield return TestTools.PutOnWater(s => said = s);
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
                driverGo = new GameObject("LookDriver");
                var driver = driverGo.AddComponent<TestTools.Driver>();
                driver.Vessel = v;
                driver.Heading = heading;
                // free to trim and roll as a boat does, its heading held; let settle 5 s (down to its draft from its keel at the
                // surface), then pushed
                for (double ts = Planetarium.GetUniversalTime(); Planetarium.GetUniversalTime() - ts < 5;)
                    yield return fixedWait;
                driver.Speed = (float)speed;
                UnityEngine.Random.InitState(ctx.Param("seed") != null ? (int)ctx.ParamDouble("seed", 1) + 1 : 2);
                Dictionary<string, long> counts1 = WakeCounts.Snapshot();
                var work1 = (Dictionary<string, long>)StatsMethod(ref work, "Work").Invoke(null, null);
                int frame1 = Time.frameCount;
                t0 = Planetarium.GetUniversalTime();
                // (a clip of its last 6 s, the first pass's, from high behind it (32 deg down: steeper looks into the sun's
                // glitter at noon) at a point 15 m behind it, so its trail fills the frame below it: taken 1080 px high,
                // cropped to the craft and its trail alone, from just ahead of its bow to where the sun's glitter starts. Each
                // pass's camera there then, alike)
                while (Planetarium.GetUniversalTime() - t0 < driveSec - 6)
                    yield return null;
                followGo = new GameObject("LookFollow");
                Follow follow = followGo.AddComponent<Follow>();
                follow.Vessel = v;
                follow.Offset = -heading * 15;
                follow.LateUpdate();
                cam.SetTargetTransform(followGo.transform);
                yield return Aim(cam, heading, v.upAxis, 32, 70);
                Vessel driven = v;
                if (shotPrefix == "")
                    clipGo = Clip.Begin(Path.Combine(outDir, "clip-wake"), () => driven.CoM, new Vector2(0.5f, 0.137f), 340, 510, 1080);
                // (its particles counted and their heights taken 7 times over the drive's last 3 s, each metric their mean: a
                // boat's spray flickers, one moment's count straying by a third)
                string[] wakeKinds = { "foam", "skirt", "spray", "sheet", "upwell", "mist" };
                var alive = new Dictionary<string, List<double>>();
                var tops = new Dictionary<string, List<double>>();
                void Sample(Dictionary<string, List<double>> d, string key, double x)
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
                        Sample(alive, kind, pts.Count);
                        if (pts.Count >= MinAlive && kind != "foam")
                            Sample(tops, kind, Pct(pts.Select(p => p.y), 0.95));
                    }
                }
                Clip.End(ref clipGo);
                cam.SetTargetTransform(null);
                cam.SetTargetVessel(v);
                UnityEngine.Object.Destroy(followGo);
                followGo = null;
                {
                    Frame f = Frame.At(body, v.CoM, heading);
                    Dictionary<string, List<Vector3>> ps = Particles(f);
                    foreach (string kind in wakeKinds)
                    {
                        M($"wake {kind} alive", alive[kind].Average());
                        // (its height when enough of it were alive in most of the samples)
                        if (tops.TryGetValue(kind, out List<double> top) && top.Count * 2 > alive[kind].Count)
                            M($"wake {kind} top m", top.Average());
                    }
                    if (ps.TryGetValue("foam", out List<Vector3> foam) && foam.Count > 0)
                    {
                        M("wake foam trail m", Trail(foam.Where(p => Math.Abs(p.z) < 30).Select(p => -p.x), 5));
                        M("wake foam width m", 2 * Pct(foam.Where(p => p.x < -10 && p.x > -40).Select(p => Math.Abs(p.z)), 0.9));
                    }
                    SavePng(Path.Combine(outDir, "wake-particles-top.png"), DrawParticles(ps, -150, 30, -50, 50, 3, side: false));
                    SavePng(Path.Combine(outDir, "wake-particles-side.png"), DrawParticles(ps, -40, 15, -2, 10, 12, side: true));
                    Dictionary<string, Grid> sea = Sea(f, -150, 30, -50, 50, 1);
                    if (sea.TryGetValue("sim height", out Grid hgt))
                    {
                        M("wake sim rms behind m", hgt.Rms((x, z) => x < -5 && x > -60 && Math.Abs(z) < 10));
                        M("wake sim rms beside m", hgt.Rms((x, z) => x < -5 && x > -60 && Math.Abs(z) > 15 && Math.Abs(z) < 40));
                        M("wake sim peak m", hgt.MaxAbs((x, z) => x < 10));
                        SavePng(Path.Combine(outDir, "wake-sim-height.png"), hgt.Draw(diverging: true, px: 3));
                    }
                    if (sea.TryGetValue("sim foam", out Grid sf))
                        M("wake sim foam cover", sf.Share(0.1f, (x, z) => x < 0 && x > -60 && Math.Abs(z) < 20));
                    if (sea.TryGetValue("foam", out Grid fm))
                    {
                        M("wake foam map cover", fm.Share(0.1f, (x, z) => x < 0 && x > -60 && Math.Abs(z) < 20));
                        M("wake foam map trail m", fm.Trail(0.1f, 5));
                        SavePng(Path.Combine(outDir, "wake-foam-map.png"), fm.Draw(diverging: false, px: 3));
                    }
                    foamMapSeen(sea.ContainsKey("foam"));
                }
                // shots: from high behind it, then low beside it (the camera's heading found by trying it: FREE mode's
                // heading is not the world's)
                yield return Aim(cam, heading, v.upAxis, 30, 60);
                yield return Snap.Shot(ctx, shotPrefix + "wake high behind");
                yield return Aim(cam, Vector3.Cross(v.upAxis, heading), v.upAxis, 6, 35);
                yield return Snap.Shot(ctx, shotPrefix + "wake low beside");
                Dictionary<string, long> wakeCounts = WakeCounts.Delta(counts1, WakeCounts.Snapshot());
                {
                    var work2 = (Dictionary<string, long>)StatsMethod(ref work, "Work").Invoke(null, null);
                    double frames = Math.Max(1, Time.frameCount - frame1);
                    long Dw(string k) => (work2.TryGetValue(k, out long b) ? b : 0) - (work1.TryGetValue(k, out long a) ? a : 0);
                    ctx.Record("wake work", string.Join(", ", work2.Keys.Where(k => k != "cpu us").Select(k => $"{k} {Dw(k)}")) + $" over {frames} frames");
                    M("wake sim frames share", Dw("sim frames") / frames);
                    if (painted)
                        M("wake paint frames share", Dw("paint frames") / frames);
                }
                foreach (string kind in new[] { "foam", "skirt", "spray", "sheet", "upwell" })
                    M($"wake {kind} made", WakeCounts.Get(wakeCounts, kind));
                ctx.Record("wake speed", $"{Vector3.ProjectOnPlane(v.srf_velocity, v.upAxis).magnitude:F2} m/s after {driveSec:F0} s");
                // (and 3 s of it from low beside it, the first pass's, after the counts: its spray's height and its bow wave,
                // taken 1080 px high, cropped to a strip from above its spray to the water, its trail behind it to the right)
                if (shotPrefix == "")
                {
                    clipGo = Clip.Begin(Path.Combine(outDir, "clip-wake-side"), () => driven.CoM, new Vector2(0.29f, 0.79f), 660, 120, 1080);
                    for (double ts = Planetarium.GetUniversalTime(); Planetarium.GetUniversalTime() - ts < 3;)
                        yield return null;
                    Clip.End(ref clipGo);
                }
            }
            finally
            {
                Time.captureFramerate = captureWas;
                CheatOptions.NoCrashDamage = crashWas;
                CheatOptions.UnbreakableJoints = jointsWas;
                if (driverGo != null) UnityEngine.Object.Destroy(driverGo);
                if (anchorGo != null) UnityEngine.Object.Destroy(anchorGo);
                if (followGo != null) UnityEngine.Object.Destroy(followGo);
                Clip.End(ref clipGo);
                TestRunner.HideOverlay = overlayWas;
                GameEvents.onShowUI.Fire();
            }
        }

        /// <summary>
        /// A short clip at a low frame rate, for a person to see the splash and the wake move: every Interval game seconds
        /// (3 a second) the screen at Height pixels high (its width as its shape gives), cropped to CropW x CropH round
        /// Target (a world point, where Anchor puts it in the crop: 0..1 from its left and top; the crop kept in the frame),
        /// into Dir as 000.jpg, 001.jpg, ... and the interval in clip.txt (tools/look-compare.py animates them), until
        /// ended. -batchmode draws no frames: there the screen's cameras are drawn into the clip's texture, as KspTest's
        /// Snap draws a screenshot.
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
                int h = Height, w = Mathf.RoundToInt(Height * (float)Screen.width / Mathf.Max(1, Screen.height));
                RenderTexture rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
                RenderTexture prev = RenderTexture.active;
                Texture2D tex = null, crop = null;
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
                            Destroy(screen);
                        }
                    }
                    tex = new Texture2D(w, h, TextureFormat.RGB24, false);
                    RenderTexture.active = rt;
                    tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                    tex.Apply(false);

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
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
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

            public Texture2D Draw(bool diverging, int px)
            {
                var img = new Color32[Nx * Nz];
                for (int k = 0; k < Nz; k++)
                    for (int i = 0; i < Nx; i++)
                    {
                        float a = At(i, k);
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
                        img[k * Nx + i] = c;
                    }
                return Scaled(img, Nx, Nz, px);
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
}
