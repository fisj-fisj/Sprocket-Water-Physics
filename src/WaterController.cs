using System;
using System.Collections.Generic;
using System.Globalization;
using Sprocket.ContinuousTracks;
using Sprocket.Gameplay.VehicleControl;
using Sprocket.Vehicles;
using Sprocket.Vehicles.Tracks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SprocketWaterPhysics
{
    public class WaterController : MonoBehaviour
    {
        public WaterController(IntPtr ptr) : base(ptr) { }

        class Element
        {
            public VehicleObject Obj;
            public Rigidbody Body;
            public PartEntry Data;
            public bool PrevUnder;
            public float Frac;
        }

        class TrackInfo
        {
            public TrackAssembly Track;
            public TrackBehaviour Behaviour;
            public bool Left;
            public float Sign = 1f;       // learned: +1 if positive belt speed drives the hull forward
            public Vector3 LocalCenter;
            public Vector3 Size = new(0.6f, 0.9f, 4f);
            public bool UseBounds;
            public bool PrevUnder;
            public float Speed;           // signed, forward-positive, m/s (or input-derived fallback)
        }

        class Tracked
        {
            public Vehicle Vehicle;
            public Rigidbody Body;
            public string Name;
            public DesignData Design;
            public bool Simulated;
            public readonly List<Element> Elements = new();
            public readonly List<TrackInfo> Tracks = new();
            public VehicleController Controller;
            public VehicleObject FirstPropeller; // part used to hang the propeller drive role on
            public bool HaveInput;        // true when the player's throttle/steer were read this step
            public float Throttle, Steer; // driver input (-1..1); used by propellers on vehicles without tracks
            public float MaxTrackSpeed = 4f;
            public float SubmergedVolume, FloatVolume;
            public int Propellers;
        }

        static readonly GUILayoutOption[] NoOpt = new GUILayoutOption[0];

        readonly List<Tracked> tracked = new();
        readonly WaterSurface surface = new();
        readonly Splashes splashes = new();
        float nextScan, nextGeometryRefresh, nextConfigSave;
        bool inDesigner, menuOpen;
        string levelText = "";
        Vector2 scroll;
        bool guiSeen, updateSeen, warnedNoGui, inputSystemFailed;
        int lastToggleFrame = -1;
        string lastScanSummary = "";
        UnityEngine.InputSystem.Key? inputKey;
        readonly System.Random rng = new();

        Plugin P => Plugin.Instance;

        // ------------------------------------------------------------------ discovery

        void Scan()
        {
            // Keep last scan's objects: they hold state that takes time to learn (belt direction, top belt speed,
            // which parts were already under water). Rebuilding them every second threw all of that away.
            var previous = new Dictionary<IntPtr, Tracked>();
            foreach (var old in tracked)
            {
                try { previous[old.Vehicle.Pointer] = old; } catch { }
            }
            tracked.Clear();
            inDesigner = false;
            try { inDesigner = Object.FindObjectsByType<Sprocket.VehicleDesigner.VehicleDesignerCore>(FindObjectsSortMode.None).Length > 0; }
            catch { }

            var controllers = new Dictionary<IntPtr, VehicleController>();
            try
            {
                foreach (var c in Object.FindObjectsByType<VehicleController>(FindObjectsSortMode.None))
                {
                    try
                    {
                        var target = c?.controlTarget?.TryCast<Vehicle>();
                        if (target != null) controllers[target.Pointer] = c;
                    }
                    catch { }
                }
            }
            catch { }

            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<Vehicle> vehicles;
            try { vehicles = Object.FindObjectsByType<Vehicle>(FindObjectsSortMode.None); }
            catch (Exception ex) { Plugin.L.LogWarning("Vehicle scan failed: " + ex.Message); return; }

            foreach (var v in vehicles)
            {
                if (v == null) continue;
                previous.TryGetValue(v.Pointer, out var prev);
                var t = prev ?? new Tracked();
                t.Vehicle = v;
                t.Name = VehicleUtil.NameOf(v);

                // index what we had before clearing the lists
                Dictionary<int, Element> oldElements = null;
                Dictionary<IntPtr, TrackInfo> oldTracks = null;
                if (prev != null)
                {
                    oldElements = new Dictionary<int, Element>();
                    foreach (var e0 in t.Elements)
                    {
                        try { if (e0.Obj != null) oldElements[VehicleUtil.VuidOf(e0.Obj)] = e0; } catch { }
                    }
                    oldTracks = new Dictionary<IntPtr, TrackInfo>();
                    foreach (var tr0 in t.Tracks)
                    {
                        try { if (tr0.Track != null) oldTracks[tr0.Track.Pointer] = tr0; } catch { }
                    }
                }
                t.Elements.Clear();
                t.Tracks.Clear();
                t.FloatVolume = 0f;
                t.Propellers = 0;
                t.FirstPropeller = null;
                t.Body = null;
                t.Controller = null;

                try { t.Body = v.body; } catch { }
                t.Simulated = t.Body != null && !t.Body.isKinematic;
                t.Design = DesignStore.Get(t.Name, false);
                controllers.TryGetValue(v.Pointer, out t.Controller);

                var parts = t.Design?.ByVuid;
                if (parts != null && parts.Count > 0)
                {
                    try
                    {
                        foreach (var o in VehicleUtil.AllObjects(v))
                        {
                            if (o == null) continue;
                            int vuid = VehicleUtil.VuidOf(o);
                            if (!parts.TryGetValue(vuid, out var e)) continue;
                            var rb = o.GetComponentInParent<Rigidbody>();
                            if (rb == null || rb.isKinematic) rb = t.Body;
                            Element el;
                            if (oldElements != null && oldElements.TryGetValue(vuid, out el) && el.Obj != null && el.Obj.Pointer == o.Pointer)
                            {
                                el.Body = rb; el.Data = e; // same part as before: keep PrevUnder / Frac
                            }
                            else el = new Element { Obj = o, Body = rb, Data = e };
                            t.Elements.Add(el);
                            if (e.Floatable) t.FloatVolume += e.Volume;
                            if (e.Propeller) { t.Propellers++; t.FirstPropeller ??= o; }
                        }
                    }
                    catch (Exception ex) { Plugin.L.LogWarning($"Could not read parts of '{t.Name}': {ex.Message}"); }
                }

                if (t.Simulated)
                {
                    try
                    {
                        foreach (var tr in v.GetComponentsInChildren<TrackAssembly>(true))
                        {
                            if (tr == null) continue;
                            TrackInfo info;
                            if (oldTracks != null && oldTracks.TryGetValue(tr.Pointer, out info)) info.Track = tr; // keeps Sign, Behaviour, PrevUnder
                            else info = new TrackInfo { Track = tr };
                            try { info.Left = tr.LeftSide; } catch { }
                            try
                            {
                                var b = tr.Bounds;
                                if (b.size.y > 0.05f && b.size.y < 10f && b.size.z > 0.5f && b.size.z < 25f)
                                {
                                    info.LocalCenter = b.center;
                                    info.Size = b.size;
                                    info.UseBounds = true;
                                }
                            }
                            catch { }
                            t.Tracks.Add(info);
                        }
                    }
                    catch (Exception ex) { Plugin.L.LogWarning($"Could not read tracks of '{t.Name}': {ex.Message}"); }
                }
                if (Plugin.Instance.LogCrew.Value) PropellerDrive.Observe(v, t.Name);
                if (t.Propellers > 0) PropellerDrive.Ensure(v, t.Name, t.FirstPropeller);
                tracked.Add(t);
            }
            try
            {
                var live = new HashSet<IntPtr>();
                foreach (var tv in tracked) live.Add(tv.Vehicle.Pointer);
                PropellerDrive.Prune(live);
            }
            catch { }

            var summary = $"{tracked.Count} vehicle(s), designer={inDesigner}: " + string.Join(", ", tracked.ConvertAll(t =>
                $"'{t.Name}' {(t.Simulated ? "physics" : "static")}, {t.Elements.Count} water parts, {t.Tracks.Count} tracks{(t.Design?.PaddleTracks == true ? " (paddle)" : "")}{(t.Controller != null ? ", player" : "")}"));
            if (summary != lastScanSummary)
            {
                lastScanSummary = summary;
                Plugin.L.LogInfo("Scan: " + summary);
            }
        }

        // While a design is open, keep stored volumes in step with edits (resizing, moving...).
        void RefreshDesignerGeometry()
        {
            if (!inDesigner) return;
            foreach (var t in tracked)
            {
                if (t.Simulated) continue;
                foreach (var el in t.Elements)
                {
                    try
                    {
                        if (el.Obj == null) continue;
                        var m = PartGeometry.Measure(el.Obj);
                        var d = el.Data;
                        if (Math.Abs(m.Volume - d.Volume) > 0.005f * Math.Max(d.Volume, 0.01f) ||
                            Diff(m.Center, d.Center) > 0.005f || Diff(m.Size, d.Size) > 0.005f)
                        {
                            d.Volume = m.Volume; d.FromMesh = m.FromMesh; d.Center = m.Center; d.Size = m.Size;
                            DesignStore.MarkDirty();
                        }
                    }
                    catch { }
                }
            }
            DesignStore.SaveIfDirty();
        }

        static float Diff(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length < 3 || b.Length < 3) return 1f;
            return Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);
        }

        // ------------------------------------------------------------------ update loop

        void ToggleMenu(string source)
        {
            if (Time.frameCount == lastToggleFrame) return;
            lastToggleFrame = Time.frameCount;
            menuOpen = !menuOpen;
            Plugin.L.LogInfo($"Water menu {(menuOpen ? "opened" : "closed")} ({source}).");
            if (!menuOpen) P.Config.Save();
        }

        void PollKeyboard()
        {
            if (inputSystemFailed) return;
            try
            {
                if (inputKey == null)
                {
                    if (!Enum.TryParse(P.MenuKey.Value.ToString(), out UnityEngine.InputSystem.Key k))
                    {
                        Plugin.L.LogWarning($"Menu key {P.MenuKey.Value} has no Input System equivalent; only IMGUI key detection will be used.");
                        inputSystemFailed = true;
                        return;
                    }
                    inputKey = k;
                }
                var kb = UnityEngine.InputSystem.Keyboard.current;
                if (kb != null && kb[inputKey.Value].wasPressedThisFrame) ToggleMenu("Input System");
            }
            catch (Exception ex)
            {
                inputSystemFailed = true;
                Plugin.L.LogWarning("Input System key detection unavailable: " + ex.Message);
            }
        }

        void Update()
        {
            if (!updateSeen) { updateSeen = true; Plugin.L.LogInfo("Water controller is running."); }
            if (!guiSeen && !warnedNoGui && Time.unscaledTime > 20f)
            {
                warnedNoGui = true;
                Plugin.L.LogWarning("IMGUI never ran, so the F8 overlay can't be shown. Use Settings > Gameplay > Water Physics instead.");
            }
            PollKeyboard();

            if (Plugin.ConfigDirty && Time.unscaledTime >= nextConfigSave)
            {
                Plugin.ConfigDirty = false;
                nextConfigSave = Time.unscaledTime + 2f;
                P.Config.Save();
                DesignStore.SaveIfDirty();
            }
            if (VehicleUtil.RescanRequested) { VehicleUtil.RescanRequested = false; nextScan = 0f; }
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 1f; Scan(); }
            if (Time.unscaledTime >= nextGeometryRefresh) { nextGeometryRefresh = Time.unscaledTime + 2f; RefreshDesignerGeometry(); }

            surface.Update(P.Enabled.Value && P.ShowWaterPlane.Value);
            if (P.Enabled.Value) splashes.Update(Time.deltaTime);
            else splashes.HideAll();
        }

        void FixedUpdate()
        {
            float dt = Time.fixedDeltaTime;
            Waves.Time += dt;
            if (!P.Enabled.Value) return;

            float rho = P.WaterDensity.Value;
            float g = Physics.gravity.magnitude;
            int n = Mathf.Clamp(P.SampleResolution.Value, 1, 4);

            foreach (var t in tracked)
            {
                if (!t.Simulated) continue;
                try { SimulateVehicle(t, rho, g, n, dt); }
                catch (Exception ex) { Plugin.L.LogDebug($"Water sim error on '{t.Name}': {ex.Message}"); }
            }
        }

        void SimulateVehicle(Tracked t, float rho, float g, int n, float dt)
        {
            var body = t.Body;
            if (body == null || body.isKinematic) return;

            Vector3 fwd = body.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();

            UpdateTrackSpeeds(t);

            // --- floatable parts: buoyancy + drag, per-body rotation damping
            float submergedTotal = 0f;
            var bodyFrac = new Dictionary<IntPtr, (Rigidbody rb, float frac)>();
            foreach (var el in t.Elements)
            {
                try
                {
                    if (el.Obj == null || el.Body == null || el.Body.isKinematic) continue;
                    float frac;
                    if (el.Data.Floatable)
                    {
                        submergedTotal += ApplyBuoyancy(el, rho, g, n, P.LinearDrag.Value, out frac);
                        bodyFrac.TryGetValue(el.Body.Pointer, out var acc);
                        bodyFrac[el.Body.Pointer] = (el.Body, Math.Max(acc.frac, frac));
                    }
                    else frac = CenterSubmersion(el, out _, out _);
                    el.Frac = frac;
                    CheckEntrySplash(el);
                    if (el.Data.Propeller) ApplyPropeller(t, el, fwd);
                }
                catch { el.Obj = null; } // destroyed part; next scan tidies up
            }
            foreach (var kv in bodyFrac.Values)
            {
                if (kv.frac <= 0f) continue;
                float k = Mathf.Clamp01(P.AngularDrag.Value * kv.frac * dt);
                kv.rb.angularVelocity = kv.rb.angularVelocity * (1f - k);
            }
            t.SubmergedVolume = submergedTotal;

            // --- tracks: entry splashes, bow spray, paddle thrust
            foreach (var tr in t.Tracks)
            {
                try { SimulateTrack(t, tr, body, fwd); }
                catch { }
            }
        }

        // ------------------------------------------------------------------ buoyancy

        /// <summary>Applies buoyancy + drag for one floatable part, sampling the wave surface. Returns submerged volume.</summary>
        static float ApplyBuoyancy(Element el, float rho, float g, int n, float linDrag, out float fraction)
        {
            fraction = 0f;
            var d = el.Data;
            if (d.Volume <= 0f) return 0f;
            Matrix4x4 m = el.Obj.transform.localToWorldMatrix;

            float sx = d.Size[0] / n, sy = d.Size[1] / n, sz = d.Size[2] / n;
            float h = Math.Abs(m.m10 * sx) + Math.Abs(m.m11 * sy) + Math.Abs(m.m12 * sz);
            if (h < 0.01f) h = 0.01f;

            float cellVol = d.Volume / (n * n * n);
            float ox = d.Center[0] - d.Size[0] * 0.5f + sx * 0.5f;
            float oy = d.Center[1] - d.Size[1] * 0.5f + sy * 0.5f;
            float oz = d.Center[2] - d.Size[2] * 0.5f + sz * 0.5f;

            var rb = el.Body;
            float submerged = 0f;
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            for (int k = 0; k < n; k++)
            {
                float lx = ox + sx * i, ly = oy + sy * j, lz = oz + sz * k;
                float wx = m.m00 * lx + m.m01 * ly + m.m02 * lz + m.m03;
                float wy = m.m10 * lx + m.m11 * ly + m.m12 * lz + m.m13;
                float wz = m.m20 * lx + m.m21 * ly + m.m22 * lz + m.m23;
                float water = Waves.Height(wx, wz);
                float frac = (water - (wy - h * 0.5f)) / h;
                if (frac <= 0f) continue;
                if (frac > 1f) frac = 1f;
                var p = new Vector3(wx, wy, wz);

                float v = cellVol * frac;
                submerged += v;

                Vector3 vel = rb.GetPointVelocity(p);
                float c = linDrag * rho * v;
                var force = new Vector3(-vel.x * c, rho * g * v - vel.y * c, -vel.z * c);
                rb.AddForceAtPosition(force, p, ForceMode.Force);
            }
            fraction = submerged / d.Volume;
            return submerged;
        }

        /// <summary>Submerged fraction of a part using one sample at its centre (for propellers and splashes).</summary>
        static float CenterSubmersion(Element el, out Vector3 center, out float height)
        {
            var d = el.Data;
            var tr = el.Obj.transform;
            center = tr.TransformPoint(new Vector3(d.Center[0], d.Center[1], d.Center[2]));
            Matrix4x4 m = tr.localToWorldMatrix;
            height = Math.Abs(m.m10 * d.Size[0]) + Math.Abs(m.m11 * d.Size[1]) + Math.Abs(m.m12 * d.Size[2]);
            if (height < 0.05f) height = 0.05f;
            float water = Waves.Height(center.x, center.z);
            return Mathf.Clamp01((water - (center.y - height * 0.5f)) / height);
        }

        // ------------------------------------------------------------------ tracks & paddles

        void UpdateTrackSpeeds(Tracked t)
        {
            float throttle = 0f, steer = 0f;
            bool haveInput = false;
            if (t.Controller != null)
            {
                try { throttle = t.Controller.throttleTarget; steer = t.Controller.steerTarget; haveInput = true; }
                catch { t.Controller = null; }
            }
            t.HaveInput = haveInput;
            t.Throttle = Mathf.Clamp(throttle, -1f, 1f);
            t.Steer = Mathf.Clamp(steer, -1f, 1f);

            var body = t.Body;
            Vector3 fwd = body.transform.forward;
            float hullSpeed = Vector3.Dot(body.linearVelocity, fwd);

            foreach (var tr in t.Tracks)
            {
                float raw = 0f;
                bool have = false;
                try
                {
                    if (tr.Behaviour == null) tr.Behaviour = tr.Track?.Controller?.TryCast<TrackBehaviour>();
                    if (tr.Behaviour != null) { raw = tr.Behaviour.TrackVelocity; have = true; }
                }
                catch { tr.Behaviour = null; }

                // learn which belt direction is "forward" while the tank drives on land
                if (have && !tr.PrevUnder && Math.Abs(hullSpeed) > 1.5f && Math.Abs(raw) > 1.5f)
                    tr.Sign = Math.Sign(hullSpeed * raw);
                if (have) t.MaxTrackSpeed = Math.Max(t.MaxTrackSpeed, Math.Abs(raw));

                float speed = raw * tr.Sign;
                if ((!have || Math.Abs(speed) < 0.3f) && haveInput)
                {
                    // belts not reporting movement (e.g. no ground contact): fall back to the driver's input
                    float cmd = Mathf.Clamp(throttle + (tr.Left ? steer : -steer), -1f, 1f);
                    speed = cmd * t.MaxTrackSpeed;
                }
                tr.Speed = speed;
            }
        }

        void SimulateTrack(Tracked t, TrackInfo tr, Rigidbody body, Vector3 fwd)
        {
            if (tr.Track == null) return;
            var ttr = tr.Track.transform;
            Vector3 center = tr.UseBounds ? ttr.TransformPoint(tr.LocalCenter) : ttr.position;
            if ((center - body.worldCenterOfMass).sqrMagnitude > 225f) center = ttr.position;

            float h = tr.Size.y;
            float water = Waves.Height(center.x, center.z);
            float bottom = center.y - h * 0.5f;
            float frac = Mathf.Clamp01((water - bottom) / h);
            bool under = frac > 0f;
            Vector3 vel = body.GetPointVelocity(center);

            if (under && !tr.PrevUnder && vel.y < -1.0f)
                splashes.Splash(new Vector3(center.x, water, center.z), -vel.y * Mathf.Sqrt(Mathf.Max(1f, tr.Size.z * 0.5f)));
            tr.PrevUnder = under;
            if (!under) return;

            float vFwd = Vector3.Dot(vel, fwd);
            float halfLen = tr.Size.z * 0.5f;

            // bow wave while moving through the water
            float hs = new Vector2(vel.x, vel.z).magnitude;
            if (hs > 1.5f && frac < 1f && rng.NextDouble() < hs * 0.12f)
            {
                var bow = center + fwd * (vFwd >= 0f ? halfLen : -halfLen);
                bow.y = Waves.Height(bow.x, bow.z);
                splashes.Spray(bow, new Vector3(vel.x, 0, vel.z) * 0.4f, 2, 0.16f);
            }

            if (t.Design?.PaddleTracks != true) return;

            // paddle segments: thrust from the belt moving water backwards, against the hull's speed through the water
            float strength = Mathf.Max(0f, t.Design.PaddleStrengthKN) * 1000f;
            float slip = P.PaddleEfficiency.Value;
            float f = strength * frac * (slip * tr.Speed - vFwd);
            float cap = strength * frac * Math.Max(2f, t.MaxTrackSpeed * slip);
            f = Mathf.Clamp(f, -cap, cap);
            body.AddForceAtPosition(fwd * f, center, ForceMode.Force);

            // churned water behind the paddles
            if (Math.Abs(tr.Speed) > 1.5f && rng.NextDouble() < Math.Abs(tr.Speed) * 0.08f)
            {
                var back = center - fwd * (tr.Speed >= 0f ? halfLen : -halfLen);
                back.y = Waves.Height(back.x, back.z);
                splashes.Spray(back, -fwd * (tr.Speed * 0.25f), 2, 0.14f);
            }
        }

        // ------------------------------------------------------------------ propellers

        void ApplyPropeller(Tracked t, Element el, Vector3 vehicleFwd)
        {
            var d = el.Data;
            float frac = CenterSubmersion(el, out var center, out _);
            if (frac <= 0f) return;

            // which side of the hull is the propeller on? (left is negative local X)
            float local = t.Body.transform.InverseTransformPoint(center).x;
            bool isLeft = local < -0.4f, isRight = local > 0.4f;

            float cmd;
            if (t.Tracks.Count > 0)
            {
                // tracked vehicle: follow that side's track speed (so steering works)
                float left = 0f, right = 0f; int nl = 0, nr = 0;
                foreach (var tr in t.Tracks) { if (tr.Left) { left += tr.Speed; nl++; } else { right += tr.Speed; nr++; } }
                if (nl > 0) left /= nl;
                if (nr > 0) right /= nr;
                float sideSpeed = isLeft && nl > 0 ? left : isRight && nr > 0 ? right : (left + right) / Math.Max(1, (nl > 0 ? 1 : 0) + (nr > 0 ? 1 : 0));
                cmd = Mathf.Clamp(sideSpeed / Math.Max(t.MaxTrackSpeed, 2f), -1f, 1f);
            }
            else
            {
                // no tracks (boat, wheeled amphibian...): use the driver's throttle and steering directly.
                // Same convention as the track fallback: left side = throttle + steer, right side = throttle - steer.
                float thr = t.Throttle, str = t.Steer;
                bool have = t.HaveInput;
                // the mod's own driver role (PropellerDrive) delivers the inputs directly when it exists
                if (PropellerDrive.TryGetInput(t.Vehicle, out var pt, out var ps)) { thr = pt; str = ps; have = true; }
                if (!have) return; // nobody driving (e.g. AI or parked): no thrust
                float steerPart = isLeft ? str : isRight ? -str : 0f;
                cmd = Mathf.Clamp(thr + steerPart, -1f, 1f);
            }
            if (Math.Abs(cmd) < 0.02f) return;

            Vector3 dir = d.PropAlongPart ? el.Obj.transform.forward : vehicleFwd;
            if (d.PropReverse) dir = -dir;
            float thrust = cmd * Mathf.Max(0f, d.PropThrustKN) * 1000f * frac;
            el.Body.AddForceAtPosition(dir * thrust, center, ForceMode.Force);

            // prop wash
            if (Math.Abs(cmd) > 0.3f && rng.NextDouble() < Math.Abs(cmd) * 0.35f)
            {
                var surf = center - dir * Math.Sign(cmd) * 0.6f;
                surf.y = Waves.Height(surf.x, surf.z);
                splashes.Spray(surf, -dir * Math.Sign(cmd) * 2.5f, 1, 0.12f);
            }
        }

        void CheckEntrySplash(Element el)
        {
            bool under = el.Frac > 0f;
            if (under && !el.PrevUnder)
            {
                var d = el.Data;
                var c = el.Obj.transform.TransformPoint(new Vector3(d.Center[0], d.Center[1], d.Center[2]));
                float vy = el.Body.GetPointVelocity(c).y;
                if (vy < -1.0f)
                    splashes.Splash(new Vector3(c.x, Waves.Height(c.x, c.z), c.z), -vy * Mathf.Clamp(Mathf.Pow(Math.Max(d.Volume, 0.01f), 1f / 3f), 0.5f, 3f));
            }
            el.PrevUnder = under;
        }

        // ------------------------------------------------------------------ GUI

        void OnGUI()
        {
            var e = Event.current;
            if (!guiSeen) { guiSeen = true; Plugin.L.LogInfo("IMGUI is running (the F8 overlay can be drawn)."); }
            if (e != null && e.type == EventType.KeyDown && e.keyCode == P.MenuKey.Value)
            {
                ToggleMenu("IMGUI");
                e.Use();
            }
            if (!menuOpen) return;

            float scale = Mathf.Clamp(P.UiScale.Value, 0.5f, 3f);
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            try { DrawMenu(); }
            catch (Exception ex)
            {
                menuOpen = false;
                Plugin.L.LogError("Water menu failed to draw: " + ex);
            }
        }

        void DrawMenu()
        {
            GUILayout.BeginArea(new Rect(20f, 80f, 380f, 620f), GUI.skin.box);
            scroll = GUILayout.BeginScrollView(scroll, NoOpt);

            GUILayout.Label($"<b>Water Physics {Plugin.Version}</b>   ({P.MenuKey.Value} to close)", NoOpt);
            GUILayout.Label("Floatable / Propeller: part inspector. Paddle tracks: track editor.", NoOpt);
            P.Enabled.Value = GUILayout.Toggle(P.Enabled.Value, " Water enabled", NoOpt);

            GUILayout.Space(6f);
            GUILayout.Label($"Water level: {P.WaterLevel.Value:0.00} m", NoOpt);
            float lvl = GUILayout.HorizontalSlider(P.WaterLevel.Value, P.SliderMin.Value, P.SliderMax.Value, NoOpt);
            if (Math.Abs(lvl - P.WaterLevel.Value) > 0.0001f) { P.WaterLevel.Value = (float)Math.Round(lvl, 2); levelText = ""; }

            GUILayout.BeginHorizontal(NoOpt);
            if (GUILayout.Button("-1", NoOpt)) { P.WaterLevel.Value -= 1f; levelText = ""; }
            if (GUILayout.Button("-0.1", NoOpt)) { P.WaterLevel.Value -= 0.1f; levelText = ""; }
            if (GUILayout.Button("+0.1", NoOpt)) { P.WaterLevel.Value += 0.1f; levelText = ""; }
            if (GUILayout.Button("+1", NoOpt)) { P.WaterLevel.Value += 1f; levelText = ""; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal(NoOpt);
            if (levelText == "") levelText = P.WaterLevel.Value.ToString("0.00", CultureInfo.InvariantCulture);
            levelText = GUILayout.TextField(levelText, NoOpt);
            if (GUILayout.Button("Set", NoOpt) &&
                float.TryParse(levelText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var typed))
                P.WaterLevel.Value = typed;
            if (GUILayout.Button("At camera", NoOpt) && Camera.main != null)
            { P.WaterLevel.Value = (float)Math.Round(Camera.main.transform.position.y, 1); levelText = ""; }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            GUILayout.Label("<b>Waves</b>", NoOpt);
            P.WaveHeight.Value = SliderRow("Wave height (m)", P.WaveHeight.Value, 0f, 3f, "0.00");
            P.WaveLength.Value = SliderRow("Wave length (m)", P.WaveLength.Value, 4f, 60f, "0");
            P.WaveDirection.Value = SliderRow("Wave direction (°)", P.WaveDirection.Value, 0f, 360f, "0");
            P.WaveSpeed.Value = SliderRow("Wave speed", P.WaveSpeed.Value, 0f, 2f, "0.00");

            GUILayout.Space(6f);
            GUILayout.Label("<b>Physics</b>", NoOpt);
            P.WaterDensity.Value = SliderRow("Density (kg/m³)", P.WaterDensity.Value, 500f, 1500f, "0");
            P.LinearDrag.Value = SliderRow("Water drag", P.LinearDrag.Value, 0f, 3f, "0.00");
            P.AngularDrag.Value = SliderRow("Rotation damping", P.AngularDrag.Value, 0f, 5f, "0.00");
            P.PaddleEfficiency.Value = SliderRow("Paddle efficiency", P.PaddleEfficiency.Value, 0.05f, 1f, "0.00");
            P.SampleResolution.Value = Mathf.RoundToInt(SliderRow("Samples per axis", P.SampleResolution.Value, 1f, 4f, "0"));

            GUILayout.Space(6f);
            GUILayout.Label("<b>Visuals</b>", NoOpt);
            P.ShowWaterPlane.Value = GUILayout.Toggle(P.ShowWaterPlane.Value, " Show water surface", NoOpt);
            P.TransparentWater.Value = GUILayout.Toggle(P.TransparentWater.Value, " Transparent surface", NoOpt);
            P.LitWater.Value = GUILayout.Toggle(P.LitWater.Value, " Lit surface (shows wave shapes)", NoOpt);
            P.Splashes.Value = GUILayout.Toggle(P.Splashes.Value, " Splashes and spray", NoOpt);
            P.SplashScale.Value = SliderRow("Splash size", P.SplashScale.Value, 0.2f, 3f, "0.00");

            GUILayout.Space(8f);
            DrawVehicleSummaries();

            GUILayout.EndScrollView();
            GUILayout.EndArea();
            Plugin.ConfigDirty = true;
        }

        float SliderRow(string label, float value, float min, float max, string fmt)
        {
            GUILayout.Label($"{label}: {value.ToString(fmt, CultureInfo.InvariantCulture)}", NoOpt);
            return GUILayout.HorizontalSlider(value, min, max, NoOpt);
        }

        void DrawVehicleSummaries()
        {
            float rho = P.WaterDensity.Value;
            if (tracked.Count == 0) { GUILayout.Label("No vehicles loaded.", NoOpt); return; }

            int shown = 0;
            foreach (var t in tracked)
            {
                if (shown++ >= 8) { GUILayout.Label("…", NoOpt); break; }
                float massT = 0f;
                try { massT = t.Vehicle.Mass / 1000f; } catch { }
                float liftT = t.FloatVolume * rho / 1000f;
                string verdict = t.FloatVolume <= 0f ? "no floatable parts"
                    : liftT >= massT ? $"floats ({(liftT / Math.Max(massT, 0.001f) - 1f) * 100f:0}% reserve)"
                    : $"sinks ({liftT / Math.Max(massT, 0.001f) * 100f:0}% of weight supported)";

                GUILayout.Label($"<b>{t.Name}</b> {(t.Simulated ? "" : inDesigner ? "[designer]" : "[not simulated]")}", NoOpt);
                GUILayout.Label($"  {t.FloatVolume:0.0} m³ floatable → lift {liftT:0.0} t / mass {massT:0.0} t: {verdict}", NoOpt);
                string drive = (t.Design?.PaddleTracks == true ? $"paddle tracks {t.Design.PaddleStrengthKN:0.0} kN/(m/s)" : "no paddle tracks")
                    + $", {t.Propellers} propeller(s)";
                GUILayout.Label("  " + drive, NoOpt);
                if (t.Simulated && t.FloatVolume > 0f)
                    GUILayout.Label($"  submerged now: {t.SubmergedVolume:0.0} m³ ({t.SubmergedVolume / t.FloatVolume * 100f:0}%)", NoOpt);

                if (!t.Simulated && inDesigner && t.Elements.Count > 0)
                {
                    foreach (var el in t.Elements)
                    {
                        string roles = (el.Data.Floatable ? "float " : "") + (el.Data.Propeller ? $"prop {el.Data.PropThrustKN:0}kN" : "");
                        GUILayout.Label($"   • {el.Data.Label} — {el.Data.Volume:0.00} m³ [{roles.Trim()}]", NoOpt);
                    }
                    if (GUILayout.Button($"Clear all water parts on '{t.Name}'", NoOpt))
                    {
                        DesignStore.ClearParts(t.Name);
                        DesignStore.SaveIfDirty();
                        VehicleUtil.RescanRequested = true;
                    }
                }
            }
        }

        void OnDestroy()
        {
            DesignStore.SaveIfDirty();
            P.Config.Save();
        }
    }
}
