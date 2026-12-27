using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using KspTest;
using UnityEngine;

namespace WakeSplashEffects.KspTests
{
    /// <summary>
    /// A look test's craft moved as recorded (Look_A300Ditching, Look_ConcordeDitching, Look_SubmarineSurfacing), so its
    /// spray, foam and wake are this mod's alone. FAR's water model moves the craft: a FAR change, or a chaotic run (which of
    /// an airliner's bottoms fail), changed its look as much as a change of the mod's did (the A300's splash cloud 2 - 3
    /// times over between like runs, 15 of its metrics off with FAR 0.17.0.4 -> 0.17.0.13).
    /// Recorded (motion=record): its root part at each physics step's start from its letting go: where it is from the site
    /// at sea level and its attitude (both in the body's frame), its centre of mass's velocity and its spin; to
    /// motions/NAME.motion in the source tree (built into the test assembly) and the results. Replayed (the default when one
    /// is built in): set so at each step's start; at its end the step's forces dropped and the craft set a step back from the
    /// next recorded state, so the physics step brings it there (within ~0.1 mm and a few mm/s), and the mod sees it as
    /// recorded after every step; every part moving with it as one body (each its point velocity), its flex its own. FAR's
    /// forces never reach it. Past its last step, or with motion=physics, FAR moves it live.
    /// </summary>
    internal sealed class LookMotion : IDisposable
    {
        private const int Width = 13;   // (position 3, attitude 4, velocity 3, spin 3)
        private readonly Vessel v;
        private readonly Part root;
        private readonly CelestialBody body;
        private readonly Func<Vector3d> site;
        private readonly List<float[]> steps;
        // each part's pose off the root (position 3, rotation 4, in the root's frame) as it was let go, by its index in the
        // vessel: replaying, held there (its flex from the live hold, its gear legs, differed from pass to pass: under
        // Scatterer 0.878 a gear leg went in a step early in one pass, and its splash and the fuselage's with it)
        private List<float[]> poses;
        private readonly List<Part> order;   // the parts as replay began: poses[i] is order[i]'s (a part broken off shifts v.parts)
        private readonly string name, outDir, mode;
        private int k;
        private bool on;

        /// <summary>What it does: "replayed (N steps)", "recorded", "live".</summary>
        public string Said { get; private set; }

        public bool Replaying => mode == "replay";

        private LookMotion(string name, Vessel v, Func<Vector3d> site, string outDir, string mode, List<float[]> steps, List<float[]> poses = null)
        {
            this.poses = poses;
            this.name = name;
            this.v = v;
            root = v.rootPart;
            body = v.mainBody;
            this.site = site;
            this.outDir = outDir;
            this.mode = mode;
            this.steps = steps ?? new List<float[]>();
            order = v.parts.ToList();
            if (mode != "live")
            {
                TimingManager.FixedUpdateAdd(TimingManager.TimingStage.ObscenelyEarly, Step);
                if (mode == "replay")
                    TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, Late);
                on = true;
            }
            Said = mode == "replay" ? $"replayed ({this.steps.Count} steps)" : mode == "record" ? "recording" : "live";
        }

        /// <summary>From the next physics step: recorded (motion=record), live (motion=physics, or none built in), else replayed.</summary>
        public static LookMotion Start(TestContext ctx, string name, Vessel v, Func<Vector3d> site, string outDir)
        {
            string want = ctx.Param("motion") ?? "replay";
            if (want == "record")
                return new LookMotion(name, v, site, outDir, "record", null);
            List<float[]> poses = null;
            float stepLen = 0;
            List<float[]> built = want == "physics" ? null : BuiltIn(name, out poses, out stepLen);
            if (built != null && Mathf.Abs(stepLen - TimeWarp.fixedDeltaTime) > 1e-5f)
                throw new InvalidOperationException(FormattableString.Invariant($"motions/{name}.motion was recorded in steps of {stepLen:G4} s, physics steps {TimeWarp.fixedDeltaTime:G4} s here: it would replay at the wrong speed"));
            if (built != null && poses != null && poses.Count != v.parts.Count)
                throw new InvalidOperationException($"motions/{name}.motion holds {poses.Count} parts' poses, the craft has {v.parts.Count}: record it again (motion=record)");
            var m = new LookMotion(name, v, site, outDir, built != null ? "replay" : "live", built, poses);
            if (built == null && want != "physics")
                m.Said = $"live (no motions/{name}.motion built in)";
            return m;
        }

        private void Step()
        {
            if (v == null || root == null || root.rb == null || root.vessel != v)
            {
                Stop();
                return;
            }
            if (mode == "record")
            {
                if (poses == null)
                    poses = Poses();
                steps.Add(Get());
            }
            else if (k + 1 < steps.Count)
                Set(steps[k]);
            else
                Stop();
        }

        // replaying, the step's end (its forces all added: KSP's gravity, FAR's air and water): the forces dropped and the
        // craft set a step back from the next recorded state, moving as recorded there, so the physics step brings it to that
        // state. What runs after the step (the mod's waterline sampler and its frame) sees the motion as recorded: set only at
        // the step's start, the step's own forces (FAR's slam, 8 m/s in a step, its state carried from the live hold) moved it
        // on differently each pass, and one pass in three threw a second splash
        private void Late()
        {
            if (!on || v == null || root == null || root.rb == null || root.vessel != v || k + 1 >= steps.Count)
                return;
            SetBack(steps[++k]);
        }

        /// <summary>Replaying, after a physics step: how far the root is from where it was recorded, and its speed's miss.</summary>
        public string Drift()
        {
            if (mode != "replay" || !on || root == null || root.rb == null || k >= steps.Count)
                return "-,-";
            float[] s = steps[k];
            Transform bt = body.transform;
            Vector3d want = site() + (Vector3d)bt.TransformDirection(new Vector3(s[0], s[1], s[2]));
            Vector3 u = bt.TransformDirection(new Vector3(s[7], s[8], s[9]));
            return FormattableString.Invariant($"{((Vector3d)root.transform.position - want).magnitude:G4},{(root.rb.velocity + (Vector3)Krakensbane.GetFrameVelocity() - u).magnitude:G4}");
        }

        private float[] Get()
        {
            Transform bt = body.transform;
            Vector3 p = bt.InverseTransformDirection((Vector3)((Vector3d)root.transform.position - site()));
            Quaternion q = Quaternion.Inverse(bt.rotation) * root.transform.rotation;
            Vector3 u = bt.InverseTransformDirection(root.rb.velocity + (Vector3)Krakensbane.GetFrameVelocity());
            Vector3 w = bt.InverseTransformDirection(root.rb.angularVelocity);
            return new[] { p.x, p.y, p.z, q.x, q.y, q.z, q.w, u.x, u.y, u.z, w.x, w.y, w.z };
        }

        // every part's pose off the root, in the root's frame
        private List<float[]> Poses()
        {
            Quaternion inv = Quaternion.Inverse(root.transform.rotation);
            return v.parts.Select(p =>
            {
                Vector3 lp = inv * (p.transform.position - root.transform.position);
                Quaternion lq = inv * p.transform.rotation;
                return new[] { lp.x, lp.y, lp.z, lq.x, lq.y, lq.z, lq.w };
            }).ToList();
        }

        // replaying: each part with a body of its own put at its recorded pose off the root (the others ride on theirs)
        private void Place()
        {
            if (poses == null)
                return;
            Vector3 rp = root.transform.position;
            Quaternion rq = root.transform.rotation;
            for (int i = 0; i < order.Count; i++)
            {
                Part p = order[i];
                if (p == null || p == root || p.vessel != v || p.rb == null || p.rb.transform != p.transform)
                    continue;
                float[] o = poses[i];
                p.transform.SetPositionAndRotation(rp + rq * new Vector3(o[0], o[1], o[2]), rq * new Quaternion(o[3], o[4], o[5], o[6]));
            }
        }

        private void Set(float[] s)
        {
            Transform bt = body.transform;
            v.SetRotation(bt.rotation * new Quaternion(s[3], s[4], s[5], s[6]));
            v.SetPosition(site() + (Vector3d)bt.TransformDirection(new Vector3(s[0], s[1], s[2])));
            Place();
            Physics.SyncTransforms();
            Vector3 u = bt.TransformDirection(new Vector3(s[7], s[8], s[9])) - (Vector3)Krakensbane.GetFrameVelocity();
            Vector3 w = bt.TransformDirection(new Vector3(s[10], s[11], s[12]));
            Vector3 c = root.rb.worldCenterOfMass;
            foreach (Part p in v.parts)
                if (p.rb != null)
                {
                    p.rb.velocity = u + Vector3.Cross(w, p.rb.worldCenterOfMass - c);
                    p.rb.angularVelocity = w;
                }
        }

        // s a step back: its centre of mass back along its velocity, turned back by its spin, so a step of no forces brings it
        // to s; every body's forces dropped (made kinematic and back), then each moving with it as one body
        private void SetBack(float[] s)
        {
            Transform bt = body.transform;
            float dt = TimeWarp.fixedDeltaTime;
            Quaternion q = bt.rotation * new Quaternion(s[3], s[4], s[5], s[6]);
            Vector3 frame = Krakensbane.GetFrameVelocity();
            Vector3 u = bt.TransformDirection(new Vector3(s[7], s[8], s[9])) - frame;
            Vector3 w = bt.TransformDirection(new Vector3(s[10], s[11], s[12]));
            Vector3 com = root.rb.centerOfMass;
            Vector3d at = site() + (Vector3d)bt.TransformDirection(new Vector3(s[0], s[1], s[2]));
            Vector3d c = at + (Vector3d)(q * com) - (Vector3d)(u * dt);
            float turn = w.magnitude * dt * Mathf.Rad2Deg;
            Quaternion qb = turn > 1e-6f ? Quaternion.AngleAxis(-turn, w.normalized) * q : q;
            v.SetRotation(qb);
            v.SetPosition(c - (Vector3d)(qb * com));
            Place();
            Physics.SyncTransforms();
            Vector3 cw = root.rb.worldCenterOfMass;
            foreach (Rigidbody rb in v.parts.Where(p => p.rb != null).Select(p => p.rb).Distinct())
            {
                rb.isKinematic = true;
                rb.isKinematic = false;
                rb.velocity = u + Vector3.Cross(w, rb.worldCenterOfMass - cw);
                rb.angularVelocity = w;
            }
        }

        private void Stop()
        {
            if (on)
            {
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, Step);
                if (mode == "replay")
                    TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, Late);
            }
            on = false;
        }

        /// <summary>Stops it; recording, writes the motion (the results and the source tree) and says where.</summary>
        public void Dispose()
        {
            bool was = on;
            Stop();
            if (mode != "record" || !was && Said != "recording")
                return;
            var sb = new StringBuilder();
            sb.Append(FormattableString.Invariant($"# LookMotion {name}: {steps.Count} steps of {TimeWarp.fixedDeltaTime:G4} s, recorded {DateTime.Now:yyyy-MM-dd} with {FarVersion()}\n"));
            sb.Append("# P lines: each part's pose off the root as it was let go (position m, rotation), in the root's frame, in the vessel's part order\n");
            foreach (float[] o in poses ?? new List<float[]>())
                sb.Append("P ").Append(string.Join(" ", o.Select(x => x.ToString("R", CultureInfo.InvariantCulture)))).Append('\n');
            sb.Append("# each step's start: its root part from the site at sea level (m) and its attitude, in the body's frame; its centre of mass's velocity (m/s) and its spin (rad/s)\n");
            foreach (float[] s in steps)
                sb.Append(string.Join(" ", s.Select(x => x.ToString("R", CultureInfo.InvariantCulture)))).Append('\n');
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, $"{name}.motion"), sb.ToString());
            string src = SourceDir();
            if (src != null && Directory.Exists(Path.GetDirectoryName(src)))
            {
                Directory.CreateDirectory(src);
                File.WriteAllText(Path.Combine(src, $"{name}.motion"), sb.ToString());
                Said = $"recorded {steps.Count} steps to {Path.Combine(src, name + ".motion")}";
            }
            else
                Said = $"recorded {steps.Count} steps to {Path.Combine(outDir, name + ".motion")} (no source tree here: copy it into motions/)";
            steps.Clear();
        }

        private static List<float[]> BuiltIn(string name, out List<float[]> poses, out float stepLen)
        {
            poses = null;
            stepLen = 0;
            using (Stream s = typeof(LookMotion).Assembly.GetManifestResourceStream($"motion-{name}"))
            {
                if (s == null)
                    return null;
                var list = new List<float[]>();
                using (var r = new StreamReader(s))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        line = line.Trim();
                        if (line.Length == 0)
                            continue;
                        if (line[0] == '#')
                        {
                            Match m = Regex.Match(line, @"^# LookMotion .*? steps of ([0-9.eE+-]+) s");
                            if (m.Success)
                                stepLen = float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                            continue;
                        }
                        if (line.StartsWith("P "))
                        {
                            float[] o = line.Substring(2).Split(' ').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                            if (o.Length != 7)
                                throw new FormatException($"motions/{name}.motion: {o.Length} numbers in a part's pose, not 7: {line}");
                            (poses ?? (poses = new List<float[]>())).Add(o);
                            continue;
                        }
                        float[] a = line.Split(' ').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                        if (a.Length != Width)
                            throw new FormatException($"motions/{name}.motion: {a.Length} numbers in a step, not {Width}: {line}");
                        list.Add(a);
                    }
                }
                if (stepLen <= 0)
                    throw new FormatException($"motions/{name}.motion: no step length in its header (# LookMotion NAME: N steps of DT s)");
                return list;
            }
        }

        // the source tree's motions/ (its path baked in at build), which record writes
        private static string SourceDir() =>
            typeof(LookMotion).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "LookMotions")?.Value;

        private static string FarVersion()
        {
            Assembly far = AssemblyLoader.loadedAssemblies.Select(a => a.assembly).FirstOrDefault(a => a.GetName().Name == "FerramAerospaceResearch");
            if (far == null)
                return "no FAR";
            string info = far.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return $"FAR {info ?? far.GetName().Version.ToString()}";
        }
    }
}
