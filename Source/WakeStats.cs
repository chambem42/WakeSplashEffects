using System.Collections.Generic;
using UnityEngine;

namespace WakeSplashEffects
{
    /// <summary>
    ///     The particles the mod has asked each of its particle systems for this game session, by kind (the system's name
    ///     less "WakeSplashEffects ": "foam", "skirt", "splash mist", ...), for tests and diagnostics: take a Snapshot before
    ///     and after and compare. Counted as asked for: a system already full (its maxParticles) drops the rest.
    /// </summary>
    public static class WakeStats
    {
        private static readonly Dictionary<ParticleSystem, string> kinds = new Dictionary<ParticleSystem, string>();
        private static readonly Dictionary<string, long> emitted = new Dictionary<string, long>();

        internal static void Register(ParticleSystem ps, string name)
        {
            // (a scene's systems are destroyed with it: forget them)
            var gone = new List<ParticleSystem>();
            foreach (ParticleSystem k in kinds.Keys)
                if (k == null)
                    gone.Add(k);
            foreach (ParticleSystem k in gone)
                kinds.Remove(k);
            string kind = name.StartsWith("WakeSplashEffects ") ? name.Substring("WakeSplashEffects ".Length) : name;
            kinds[ps] = kind;
            if (!emitted.ContainsKey(kind))
                emitted[kind] = 0;
        }

        /// <summary>ps.Emit(ep, count), counted.</summary>
        internal static void Emit(ParticleSystem ps, ParticleSystem.EmitParams ep, int count)
        {
            ps.Emit(ep, count);
            if (kinds.TryGetValue(ps, out string kind))
                emitted[kind] += count;
        }

        /// <summary>Each kind's count so far (a copy), every kind made this session, those yet to emit at 0.</summary>
        public static Dictionary<string, long> Snapshot() => new Dictionary<string, long>(emitted);

        /// <summary>The mod's particle systems alive now, each with its kind, for tests (where its particles are).</summary>
        public static Dictionary<ParticleSystem, string> Systems()
        {
            var d = new Dictionary<ParticleSystem, string>();
            foreach (KeyValuePair<ParticleSystem, string> kv in kinds)
                if (kv.Key != null)
                    d[kv.Key] = kv.Value;
            return d;
        }

        /// <summary>
        ///     What the mod draws on the sea this frame, for tests: "foam map" and "near foam map" (OceanFoamPainter's:
        ///     r is the foam on the surface; Scatterer's ocean only), "sim height" (m) and "sim foam" (WaveSim's), each with
        ///     its world -> uv matrix (rows 0 and 1). Those not drawn now are left out.
        /// </summary>
        public static Dictionary<string, KeyValuePair<Texture, Matrix4x4>> Surfaces()
        {
            var d = new Dictionary<string, KeyValuePair<Texture, Matrix4x4>>();
            void Add(string name, Texture t, Matrix4x4 m)
            {
                if (t != null)
                    d[name] = new KeyValuePair<Texture, Matrix4x4>(t, m);
            }
            OceanFoamPainter p = OceanFoamPainter.Instance;
            if (p != null)
            {
                Add("foam map", p.MapNow, p.MapMatrix);
                Add("near foam map", p.NearMapNow, p.NearMapMatrix);
            }
            WaveSim s = WaveSim.Instance;
            if (s != null)
            {
                Add("sim height", s.HeightNow, s.UvMatrix);
                Add("sim foam", s.FoamNow, s.UvMatrix);
            }
            return d;
        }

        // the work the mod has done this game session: vessels looked over (a vessel a frame), parts sampled after a
        // physics step, frames the wave sim ran, frames the foam was painted, passes added to the sea's drawing, and the
        // CPU time (Stopwatch ticks) of it all; and the camera renders Scatterer drew its sea in (ours to paint in or not)
        internal static long VesselFrames, PartSteps, SimFrames, PaintFrames, OceanPasses, OceanDraws, Ticks;

        /// <summary>
        ///     The work done so far, for tests (take one before and after, compare): "vessel frames", "part steps",
        ///     "sim frames", "paint frames", "ocean passes", "ocean draws" (counts) and "cpu us" (microseconds).
        /// </summary>
        public static Dictionary<string, long> Work() => new Dictionary<string, long>
        {
            ["vessel frames"] = VesselFrames,
            ["part steps"] = PartSteps,
            ["sim frames"] = SimFrames,
            ["paint frames"] = PaintFrames,
            ["ocean passes"] = OceanPasses,
            ["ocean draws"] = OceanDraws,
            ["cpu us"] = Ticks * 1000000 / System.Diagnostics.Stopwatch.Frequency,
        };
    }
}
