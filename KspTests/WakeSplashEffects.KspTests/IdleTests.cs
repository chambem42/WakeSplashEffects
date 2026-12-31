using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KspTest;
using UnityEngine;

namespace WakeSplashEffects.KspTests
{
    /// <summary>
    /// The mod idle while nothing is in the water: no vessel looked over, no wave sim, no foam painted.
    /// </summary>
    public static class IdleTests
    {
        /// <summary>
        /// The ore tank standing on the launch pad (on land, ~70 m above the sea at the coast), then in a low orbit over the
        /// sea (orbitAlt m, default 80 km; the camera looking down: Scatterer, when loaded, must have drawn its sea, run
        /// windowed: -batchmode draws no sea), then held
        /// still in the air heldAlt m (default 60) over it, each for idleSec game seconds (default 5): the mod does no work (WakeStats.Work:
        /// vessels looked over, parts sampled, wave sim and foam paint frames, passes added to the sea all 0). Then put on
        /// the water: it does (the vessel looked over, the wave sim run). Each phase's CPU time a frame recorded. With
        /// Scatterer, windowed: then pushed along the water at driveSpeed (default 6 m/s) and sent back to orbit, its Kelvin
        /// wave gone from Scatterer's sea.
        /// </summary>
        [UITest(Kind = "Check", StartsAt = StartState.Flight, Craft = "Splash Cylinder", CraftDir = "VAB", LaunchSite = "LaunchPad", TimeoutSec = 600)]
        public static IEnumerator Idle_OutOfTheWater(TestContext ctx)
        {
            double idleSec = ctx.ParamDouble("idleSec", 5);
            yield return Wait.Seconds(3);

            Dictionary<string, long> pad = null;
            yield return Measure(ctx, "pad", idleSec, null, d => pad = d);

            Vessel v = FlightGlobals.ActiveVessel;
            CelestialBody body = v.mainBody;
            (double lat, double lon) = TestTools.WaterSite(body);

            // in a low circular orbit over the sea's longitude (equatorial: Kerbin's equator is mostly sea), the camera
            // looking down at it: Scatterer draws its sea from up there
            double orbitAlt = ctx.ParamDouble("orbitAlt", 80000);
            Circular(body, lon, orbitAlt);
            yield return Wait.Until(() => FlightGlobals.ActiveVessel != null && !FlightGlobals.ActiveVessel.packed, 30, "vessel off rails in orbit", shot: false);
            FlightCamera fc = FlightCamera.fetch;
            fc.setModeImmediate(FlightCamera.Modes.FREE);
            fc.SetDistanceImmediate(30);
            fc.camPitch = 70 * Mathf.Deg2Rad;
            yield return Wait.Seconds(2);
            Dictionary<string, long> orbit = null;
            yield return Measure(ctx, "orbit", idleSec, null, d => orbit = d);
            v = FlightGlobals.ActiveVessel;
            ctx.Record("orbitAltitude", $"{v.altitude / 1000:F1} km, {v.situation}, over ground at {body.TerrainAltitude(v.latitude, v.longitude, true):F0} m");
            bool scatterer = AssemblyLoader.loadedAssemblies.Any(a => a.name == "Scatterer");
            // (-batchmode draws the cameras only for screenshots: there Scatterer draws no sea, the case not looked at)
            if (scatterer && !Application.isBatchMode)
                Assert.True(Get(orbit, "ocean draws") > 0, $"in orbit: Scatterer drew its sea (the case looked at) ({Get(orbit, "ocean draws")} draws)");
            else if (scatterer)
                ctx.Record("orbit ocean draws", $"{Get(orbit, "ocean draws")} (-batchmode: Scatterer draws no sea; run windowed to look at that case)");
            double heldAlt = ctx.ParamDouble("heldAlt", 60);
            yield return TestTools.Place(lat, lon, heldAlt, 90);
            yield return Wait.Seconds(1);
            Dictionary<string, long> air = null;
            yield return Measure(ctx, "air", idleSec, () => TestTools.Still(FlightGlobals.ActiveVessel), d => air = d);
            v = FlightGlobals.ActiveVessel;
            ctx.Record("airAltitude", $"lowest point {TestTools.LowestAltitude(v, body):F1} m above the sea at the end, " +
                                      $"over ground at {body.TerrainAltitude(v.latitude, v.longitude, true):F0} m");

            string said = null;
            yield return TestTools.PutOnWater(s => said = s);
            ctx.Record("water", said);
            Dictionary<string, long> wet = null;
            yield return Measure(ctx, "wet", idleSec, null, d => wet = d);

            foreach ((string phase, Dictionary<string, long> d) in new[] { ("on the pad", pad), ("in orbit", orbit), ("held in the air over the sea", air) })
                foreach (string k in new[] { "vessel frames", "part steps", "sim frames", "paint frames", "ocean passes" })
                    Assert.True(Get(d, k) == 0, $"{phase}: no {k} ({Get(d, k)})");
            Assert.True(Get(wet, "vessel frames") > 0, $"on the water: the vessel looked over ({Get(wet, "vessel frames")} vessel frames)");
            Assert.True(Get(wet, "sim frames") > 0, $"on the water: the wave sim runs ({Get(wet, "sim frames")} sim frames)");

            // with Scatterer, windowed: its Kelvin wake let go. Pushed along the water, seen from high (its Kelvin wave in the
            // globals that ScattererHook's pass reads each frame Scatterer draws the sea), then sent to orbit, no foam painted
            // (paintFoam off: nothing of ours in the sea once its waves are gone, the painter Quiet at once, SetParams not
            // run again): the globals' wave count back to 0. Left, the last wake stood in Scatterer's sea after its craft had gone
            if (scatterer && !Application.isBatchMode)
            {
                object cfg = AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType("WakeSplashEffects.WakeSettings")).FirstOrDefault(x => x != null)
                             ?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                FieldInfo paintFoam = cfg?.GetType().GetField("paintFoam");
                Assert.True(paintFoam != null, "WakeSettings.paintFoam found");
                object paintWas = paintFoam.GetValue(cfg);
                var driverGo = new GameObject("IdleDriver");
                try
                {
                    paintFoam.SetValue(cfg, false);
                    var driver = driverGo.AddComponent<TestTools.Driver>();
                    driver.Vessel = FlightGlobals.ActiveVessel;
                    driver.Heading = (Vector3)FlightGlobals.ActiveVessel.east;
                    driver.Speed = (float)ctx.ParamDouble("driveSpeed", 6);
                    // (watched from ~660 m up: the wave sim off over 480 m, so the painter draws its Kelvin wave; under
                    // the sim it makes a slow craft's)
                    fc.SetDistanceImmediate(700);
                    fc.camPitch = 70 * Mathf.Deg2Rad;
                    yield return Wait.Seconds(5);
                    float moving = Shader.GetGlobalFloat("_KwCount");
                    ctx.Record("driven: Kelvin waves", moving);
                    Assert.True(moving > 0, $"driven along the water: its Kelvin wave in the sea (the case looked at) (_KwCount {moving})");
                    UnityEngine.Object.Destroy(driverGo);
                    Circular(body, lon, orbitAlt);
                    yield return Wait.Until(() => FlightGlobals.ActiveVessel != null && !FlightGlobals.ActiveVessel.packed, 30, "vessel off rails in orbit", shot: false);
                    fc.setModeImmediate(FlightCamera.Modes.FREE);
                    fc.SetDistanceImmediate(30);
                    fc.camPitch = 70 * Mathf.Deg2Rad;
                    Dictionary<string, long> after = null;
                    yield return Measure(ctx, "orbit after the wake", idleSec, null, d => after = d);
                    float left = Shader.GetGlobalFloat("_KwCount");
                    ctx.Record("orbit after the wake: Kelvin waves", left);
                    Assert.True(Get(after, "ocean draws") > 0, $"in orbit after the wake: Scatterer drew its sea ({Get(after, "ocean draws")} draws)");
                    Assert.True(left == 0, $"in orbit after the wake: no Kelvin wave left in Scatterer's sea (_KwCount {left})");
                }
                finally
                {
                    paintFoam.SetValue(cfg, paintWas);
                    if (driverGo != null)
                        UnityEngine.Object.Destroy(driverGo);
                }
            }
        }

        // the active vessel put in a circular equatorial orbit alt m up, over longitude lon now (prograde, east)
        private static void Circular(CelestialBody body, double lon, double alt)
        {
            double ut = Planetarium.GetUniversalTime(), r = body.Radius + alt;
            Vector3d pos = body.GetWorldSurfacePosition(0, lon, alt);
            Vector3d east = (body.GetWorldSurfacePosition(0, lon + 1e-4, alt) - pos).normalized;
            var o = new Orbit();
            o.UpdateFromStateVectors((pos - body.position).xzy, (east * Math.Sqrt(body.gravParameter / r)).xzy, body, ut);
            FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, o.eccentricity, o.semiMajorAxis, o.inclination, o.LAN,
                                             o.meanAnomaly, o.argumentOfPeriapsis, o.ObT);
        }

        // the mod's work over sec game seconds (hold: run each physics step meanwhile), recorded as name
        private static IEnumerator Measure(TestContext ctx, string name, double sec, Action hold, Action<Dictionary<string, long>> got)
        {
            Dictionary<string, long> w0 = Work();
            int f0 = Time.frameCount;
            double t0 = Planetarium.GetUniversalTime();
            while (Planetarium.GetUniversalTime() - t0 < sec)
            {
                yield return new WaitForFixedUpdate();
                hold?.Invoke();
            }
            Dictionary<string, long> w1 = Work();
            int frames = Math.Max(1, Time.frameCount - f0);
            var d = w1.ToDictionary(kv => kv.Key, kv => kv.Value - (w0.TryGetValue(kv.Key, out long b) ? b : 0));
            ctx.Record(name, string.Join(", ", d.Where(kv => kv.Key != "cpu us").Select(kv => $"{kv.Key} {kv.Value}")) +
                             $" over {frames} frames; {Get(d, "cpu us") / 1000.0 / frames:F3} ms CPU a frame");
            got(d);
        }

        private static long Get(Dictionary<string, long> d, string k) => d != null && d.TryGetValue(k, out long n) ? n : -1;

        private static MethodInfo work;

        // WakeStats.Work by reflection (as WakeCounts reads Snapshot)
        private static Dictionary<string, long> Work()
        {
            if (work == null)
            {
                Type t = AssemblyLoader.loadedAssemblies.Select(a => a.assembly.GetType("WakeSplashEffects.WakeStats")).FirstOrDefault(x => x != null);
                work = t?.GetMethod("Work", BindingFlags.Public | BindingFlags.Static);
                Assert.True(work != null, "WakeStats.Work found");
            }
            return (Dictionary<string, long>)work.Invoke(null, null);
        }
    }
}
