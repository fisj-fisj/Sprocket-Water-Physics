using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using Sprocket.Powertrains.DriverInput;
using Sprocket.Vehicles;
using Sprocket.Vehicles.CrewSystems;
using Sprocket.Vehicles.Powertrains;
using UnityEngine;

namespace SprocketWaterPhysics
{
    // =====================================================================================
    //  EXPERIMENTAL: lets a vehicle with a propeller but no engine/transmission get a
    //  "driver" crew role, so the player can actually drive a boat.
    //
    //  How it works (all inferred from the interop signatures, NOT tested in game yet):
    //   1. PropellerDriveReceiver is a mod-defined class injected into IL2CPP that implements
    //      the game's IDriverInputReciever (the thing an engine/transmission implements to
    //      receive the driver's throttle and steering).
    //   2. PropellerTaskFactory implements ICrewTaskFactory; its Create() asks the game's own
    //      IDriveRoleFactory for the real driver CrewTask bound to our receiver.
    //   3. Vehicle.Operables.Create(component, factory) registers that as a crew operable, so the
    //      crew UI can offer the role. The propeller code then reads our receiver's inputs.
    //
    //  Everything is wrapped in try/catch and switched on by config (PropellerDrive.Enabled).
    // =====================================================================================

    /// <summary>Stands in for an engine: receives throttle/steer from the driver task.</summary>
    public class PropellerDriveReceiver : Il2CppSystem.Object
    {
        public PropellerDriveReceiver(IntPtr ptr) : base(ptr) { }

        public PropellerDriveReceiver() : base(ClassInjector.DerivedConstructorPointer<PropellerDriveReceiver>())
        {
            ClassInjector.DerivedConstructorBody(this);
        }

        [HideFromIl2Cpp]
        PropellerDrive.State S() => PropellerDrive.StateOf(Pointer);

        // --- IDriverInputReciever ---
        public bool SystemFunctional => true;
        public float IgnitionFraction { get => S().Ignition; set => S().Ignition = value; }
        public float GearShiftDelay { get => S().GearDelay; set => S().GearDelay = value; }
        public float EngineRPM => PropellerDrive.IdleRpm + Math.Abs(S().Throttle) * 1200f;
        public float EngineIdleRPM => PropellerDrive.IdleRpm;

        public void SetInputs(DriverInputs inputs)
        {
            try
            {
                var s = S();
                s.Throttle = inputs.Throttle;
                s.Steer = inputs.Steer;
                s.Holding = (inputs.Flags & DriverInputFlags.HoldingIgnition) != 0;
                s.LastFrame = Time.frameCount;
            }
            catch { }
        }
    }

    /// <summary>Hands the game a driver CrewTask bound to a PropellerDriveReceiver.</summary>
    public class PropellerTaskFactory : Il2CppSystem.Object
    {
        public PropellerTaskFactory(IntPtr ptr) : base(ptr) { }

        public PropellerTaskFactory() : base(ClassInjector.DerivedConstructorPointer<PropellerTaskFactory>())
        {
            ClassInjector.DerivedConstructorBody(this);
        }

        public CrewTask Create()
        {
            try
            {
                var recv = PropellerDrive.ReceiverFor(Pointer);
                if (recv == null) return null;
                var asInterface = recv.Cast<IDriverInputReciever>(); // fails if the interface registration did not take
                return IDriveRoleFactory.Instance.Create(asInterface);
            }
            catch (Exception ex)
            {
                Plugin.L.LogError("PropellerDrive: could not create the driver task: " + ex);
                return null;
            }
        }
    }

    internal static class PropellerDrive
    {
        internal const float IdleRpm = 600f;

        internal class State
        {
            public float Throttle, Steer, Ignition = 1f, GearDelay;
            public bool Holding;
            public int LastFrame = -9999;
        }

        sealed class Attached
        {
            public VehicleOperable Op;
            public PropellerDriveReceiver Receiver;
            public PropellerTaskFactory Factory;
        }

        static readonly Dictionary<IntPtr, State> states = new();
        static readonly Dictionary<IntPtr, PropellerDriveReceiver> receiverByFactory = new();
        static readonly Dictionary<IntPtr, Attached> attached = new();   // key: Vehicle.Pointer
        static readonly Dictionary<IntPtr, string> lastCrewLog = new();
        static readonly HashSet<IntPtr> warned = new();
        static bool ready;

        // what a real driver operable looks like, learned from any vehicle that has one
        static bool haveTemplate;
        static string tTask, tIface, tIcon;
        static byte tMaxRole, tHands, tFeet;
        static bool tSight;
        static float tHandDist, tFootDist, tEyeDist;
        static Il2CppSystem.Object tRoleInfo;

        internal static State StateOf(IntPtr p)
        {
            if (!states.TryGetValue(p, out var s)) states[p] = s = new State();
            return s;
        }

        internal static PropellerDriveReceiver ReceiverFor(IntPtr factoryPtr)
            => receiverByFactory.TryGetValue(factoryPtr, out var r) ? r : null;

        public static void Init()
        {
            var P = Plugin.Instance;
            if (!P.PropDriveEnabled.Value)
            {
                Plugin.L.LogInfo("PropellerDrive: disabled (set [PropellerDrive] Enabled = true to try it). Crew logging still works.");
                return;
            }
            try
            {
                ClassInjector.RegisterTypeInIl2Cpp<PropellerDriveReceiver>(
                    new RegisterTypeOptions { Interfaces = new[] { typeof(IDriverInputReciever) } });
                ClassInjector.RegisterTypeInIl2Cpp<PropellerTaskFactory>(
                    new RegisterTypeOptions { Interfaces = new[] { typeof(ICrewTaskFactory) } });
                ready = true;
                Plugin.L.LogInfo("PropellerDrive: injected receiver + task factory.");
            }
            catch (Exception ex) { Plugin.L.LogError("PropellerDrive: type injection failed, feature off: " + ex); }
        }

        /// <summary>Throttle/steer from the driver, if our driver role is being used right now.</summary>
        public static bool TryGetInput(Vehicle v, out float throttle, out float steer)
        {
            throttle = steer = 0f;
            if (v == null || !attached.TryGetValue(v.Pointer, out var a)) return false;
            if (!states.TryGetValue(a.Receiver.Pointer, out var s)) return false;
            if (Time.frameCount - s.LastFrame > 5) return false; // nobody is sending inputs
            throttle = Mathf.Clamp(s.Throttle, -1f, 1f);
            steer = Mathf.Clamp(s.Steer, -1f, 1f);
            return true;
        }

        // ------------------------------------------------------------------ attach

        public static void Ensure(Vehicle v, string name, VehicleObject host)
        {
            if (!ready || v == null || host == null) return;
            var key = v.Pointer;
            try
            {
                if (attached.TryGetValue(key, out var a))
                {
                    bool dead;
                    try { dead = a.Op == null || a.Op.Released; } catch { dead = true; }
                    if (!dead) return;
                    Forget(key); // the game rebuilt its crew data; register again below
                }

                if (HasRealDriver(v)) return; // a normal engine/transmission already provides a driver

                var comp = FindHost(v, host, name);
                if (comp == null) { WarnOnce(key, $"PropellerDrive: '{name}': found no VehicleComponent to attach the role to."); return; }

                var receiver = new PropellerDriveReceiver();
                var factory = new PropellerTaskFactory();
                receiverByFactory[factory.Pointer] = receiver;

                var op = v.Operables.Create(comp, factory.Cast<ICrewTaskFactory>());
                if (op == null) { WarnOnce(key, $"PropellerDrive: '{name}': Operables.Create returned null."); return; }

                ApplyTemplate(op, name);
                attached[key] = new Attached { Op = op, Receiver = receiver, Factory = factory };
                Plugin.L.LogInfo($"PropellerDrive: registered a driver role on '{name}' (component {NameOfObj(comp)}).");
            }
            catch (Exception ex) { WarnOnce(key, $"PropellerDrive: '{name}': {ex.GetType().Name}: {ex.Message}"); }
        }

        static void Forget(IntPtr key)
        {
            if (!attached.TryGetValue(key, out var a)) return;
            try { states.Remove(a.Receiver.Pointer); } catch { }
            try { receiverByFactory.Remove(a.Factory.Pointer); } catch { }
            attached.Remove(key);
        }

        /// <summary>Drop state for vehicles that no longer exist.</summary>
        public static void Prune(HashSet<IntPtr> live)
        {
            List<IntPtr> gone = null;
            foreach (var k in attached.Keys) if (!live.Contains(k)) (gone ??= new()).Add(k);
            if (gone != null) foreach (var k in gone) Forget(k);
            gone = null;
            foreach (var k in lastCrewLog.Keys) if (!live.Contains(k)) (gone ??= new()).Add(k);
            if (gone != null) foreach (var k in gone) lastCrewLog.Remove(k);
        }

        /// <summary>
        /// The driver role belongs to a part the crew member physically operates (on a normal vehicle it is the
        /// 'PowertrainSteeringControls' component: hands, feet and line of sight are checked against it).
        /// So hang ours on that same component if the vehicle has one, and only fall back to the propeller part.
        /// </summary>
        static VehicleComponent FindHost(Vehicle v, VehicleObject propeller, string name)
        {
            string want = Plugin.Instance.DriveHostType.Value;
            if (!string.IsNullOrWhiteSpace(want))
            {
                foreach (var o in VehicleUtil.AllObjects(v))
                {
                    if (o == null) continue;
                    foreach (var c in ComponentsOf(o))
                        if (string.Equals(NameOfObj(c), want, StringComparison.Ordinal)) return c;
                }
                WarnOnce(v.Pointer, $"PropellerDrive: '{name}': no '{want}' component on this vehicle. Falling back to the propeller part, " +
                    "so the driver would have to operate it AT the propeller (hands/feet/vision checks). Add a steering-controls part, or change [PropellerDrive] HostComponentType.");
            }
            return FirstComponent(propeller);
        }

        static IEnumerable<VehicleComponent> ComponentsOf(VehicleObject o)
        {
            var comps = o.Components;
            if (comps == null) yield break;
            // the Il2Cpp IReadOnlyList wrapper has no Count, so probe the indexer until it runs out
            for (int i = 0; i < 64; i++)
            {
                VehicleComponent c = null;
                bool ok = true;
                try { c = comps[i]; } catch { ok = false; }
                if (!ok) yield break;
                if (c != null) yield return c;
            }
        }

        static VehicleComponent FirstComponent(VehicleObject host)
        {
            foreach (var c in ComponentsOf(host)) return c;
            return null;
        }

        static bool IsDriverLike(VehicleOperable op)
        {
            try
            {
                var P = Plugin.Instance;
                string cfg = P.DriveTaskId.Value;
                if (!string.IsNullOrWhiteSpace(cfg) && string.Equals(op.TaskIdentifier, cfg, StringComparison.OrdinalIgnoreCase)) return true;
                return Has(op.TaskIdentifier, "driv") || Has(op.InterfaceIdentifier, "driv") || Has(op.IconIdentifier, "driv");
            }
            catch { return false; }
        }

        static bool Has(string s, string part) => s != null && s.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

        static bool HasRealDriver(Vehicle v)
        {
            var reg = v.crew?.tasks;
            if (reg == null) return false;
            attached.TryGetValue(v.Pointer, out var mine);
            int n = reg.Count;
            for (int i = 0; i < n; i++)
            {
                var op = reg[i];
                if (op == null) continue;
                try { if (op.Released) continue; } catch { }
                if (mine != null && op.Pointer == mine.Op.Pointer) continue;
                if (IsDriverLike(op)) return true;
            }
            return false;
        }

        static void ApplyTemplate(VehicleOperable op, string name)
        {
            var P = Plugin.Instance;
            string task = !string.IsNullOrWhiteSpace(P.DriveTaskId.Value) ? P.DriveTaskId.Value : tTask;
            string iface = !string.IsNullOrWhiteSpace(P.DriveInterfaceId.Value) ? P.DriveInterfaceId.Value : tIface;
            string icon = !string.IsNullOrWhiteSpace(P.DriveIconId.Value) ? P.DriveIconId.Value : tIcon;
            if (!string.IsNullOrEmpty(task)) op.TaskIdentifier = task;
            if (!string.IsNullOrEmpty(iface)) op.InterfaceIdentifier = iface;
            if (!string.IsNullOrEmpty(icon)) op.IconIdentifier = icon;
            if (haveTemplate)
            {
                try
                {
                    op.MaxRoleCount = tMaxRole;
                    op.RequiredHands = tHands; op.RequiredFeet = tFeet; op.SightRequired = tSight;
                    op.MinimumHandDistance = tHandDist; op.MinimumFootDistance = tFootDist; op.MinimumEyesDistance = tEyeDist;
                    if (tRoleInfo != null) op.RoleInfo = tRoleInfo;
                }
                catch (Exception ex) { Plugin.L.LogWarning("PropellerDrive: could not copy template settings: " + ex.Message); }
            }
            else
            {
                Plugin.L.LogWarning($"PropellerDrive: '{name}': no driver operable template known yet. The role is registered but the crew UI may not show it. " +
                    "Load any vehicle that has a normal engine once (the mod learns the settings), or fill [PropellerDrive] TaskIdentifier/InterfaceIdentifier/IconIdentifier from the 'Crew[' log lines.");
            }
            try { op.MarkModified(); } catch { }
        }

        // ------------------------------------------------------------------ diagnostics + learning

        /// <summary>Logs every crew operable of a vehicle (only when it changes) and learns what a real driver looks like.</summary>
        public static void Observe(Vehicle v, string name)
        {
            try
            {
                var reg = v.crew?.tasks;
                if (reg == null) return;
                attached.TryGetValue(v.Pointer, out var mine);

                var sb = new System.Text.StringBuilder();
                int n = reg.Count;
                sb.Append($"Crew[{name}]: {n} operable(s)");
                for (int i = 0; i < n; i++)
                {
                    var op = reg[i];
                    if (op == null) continue;
                    bool ours = mine != null && op.Pointer == mine.Op.Pointer;
                    sb.Append($"\n    #{i}{(ours ? " (mod)" : "")} comp={NameOfObj(op.Component)} role={(int)op.RoleID} task='{op.TaskIdentifier}' iface='{op.InterfaceIdentifier}' icon='{op.IconIdentifier}' " +
                              $"max={op.MaxRoleCount} hands={op.RequiredHands} feet={op.RequiredFeet} valid={op.Valid} issue={op.ValidationIssue?.ToString() ?? "-"}");
                    if (!ours && !haveTemplate && IsDriverLike(op)) Learn(op);
                }
                try
                {
                    var rc = v.crew.roleCounts;
                    if (rc != null)
                    {
                        sb.Append("\n    roleCounts:");
                        foreach (var kv in rc) sb.Append($" {kv.Key}={kv.Value}");
                    }
                }
                catch { }

                var text = sb.ToString();
                if (!lastCrewLog.TryGetValue(v.Pointer, out var prev) || prev != text)
                {
                    lastCrewLog[v.Pointer] = text;
                    Plugin.L.LogInfo(text);
                }
            }
            catch (Exception ex)
            {
                if (warned.Add(v.Pointer)) Plugin.L.LogWarning($"Crew[{name}] diagnostics failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        static void Learn(VehicleOperable op)
        {
            try
            {
                tTask = op.TaskIdentifier; tIface = op.InterfaceIdentifier; tIcon = op.IconIdentifier;
                tMaxRole = op.MaxRoleCount; tHands = op.RequiredHands; tFeet = op.RequiredFeet; tSight = op.SightRequired;
                tHandDist = op.MinimumHandDistance; tFootDist = op.MinimumFootDistance; tEyeDist = op.MinimumEyesDistance;
                tRoleInfo = op.RoleInfo;
                haveTemplate = true;
                Plugin.L.LogInfo($"PropellerDrive: learned the driver operable template (task='{tTask}', iface='{tIface}', icon='{tIcon}').");
            }
            catch (Exception ex) { Plugin.L.LogWarning("PropellerDrive: could not learn template: " + ex.Message); }
        }

        static readonly HashSet<string> loggedTypes = new();

        static string NameOfObj(VehicleComponent c)
        {
            if (c == null) return "null";
            try
            {
                var t = ((Il2CppSystem.Object)c).GetIl2CppType();
                string n = t.Name;
                if (loggedTypes.Add(n))
                {
                    string asm = "?";
                    try { asm = t.Assembly.GetName().Name; } catch { }
                    Plugin.L.LogInfo($"PropellerDrive: component type '{t.FullName}' lives in assembly '{asm}'");
                }
                return n;
            }
            catch { return c.GetType().Name; }
        }

        static void WarnOnce(IntPtr key, string msg)
        {
            if (warned.Add(key)) Plugin.L.LogWarning(msg);
        }
    }
}
