using System;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Sprocket.SettingConfiguration;
using Sprocket.UI;
using Sprocket.VehicleDesigner.Modules;
using Sprocket.Vehicles;
using Sprocket.Vehicles.Tracks.Editor;
using UnityEngine.Events;

namespace SprocketWaterPhysics
{
    internal static class Ui
    {
        public static Il2CppSystem.Action<bool> Bool(Action<bool> a) =>
            DelegateSupport.ConvertDelegate<Il2CppSystem.Action<bool>>(new Action<bool>(v =>
            {
                try { a(v); } catch (Exception ex) { Plugin.L.LogError("UI callback failed: " + ex); }
                Plugin.ConfigDirty = true;
            }));

        public static Il2CppSystem.Action<float> Float(Action<float> a) =>
            DelegateSupport.ConvertDelegate<Il2CppSystem.Action<float>>(new Action<float>(v =>
            {
                try { a(v); } catch (Exception ex) { Plugin.L.LogError("UI callback failed: " + ex); }
                Plugin.ConfigDirty = true;
            }));
    }

    /// <summary>Adds the Water Physics section (Floatable, Propeller) to the game's part inspector.</summary>
    [HarmonyPatch(typeof(VehicleObjectEditor), nameof(VehicleObjectEditor.OnGUI))]
    internal static class PartInspectorPatch
    {
        static bool loggedOk, loggedCastFail, loggedError;

        static void Postfix(VehicleObjectEditor __instance, IGUILayout layout)
        {
            try
            {
                var obj = __instance?.target;
                if (obj == null || layout == null) return;

                var drawer = layout.TryCast<IGUIElementDrawer>();
                if (drawer == null)
                {
                    if (!loggedCastFail) { loggedCastFail = true; Plugin.L.LogWarning("Part inspector layout is not an IGUIElementDrawer; can't add water options."); }
                    return;
                }

                var vehicle = VehicleUtil.VehicleOf(obj);
                string vName = vehicle != null ? VehicleUtil.NameOf(vehicle) : VehicleUtil.NameOf(obj.Vehicle);
                var entry = DesignStore.Part(vName, VehicleUtil.VuidOf(obj));
                bool floatOn = entry?.Floatable == true;
                bool propOn = entry?.Propeller == true;
                var editor = __instance;

                drawer.AddSpace(8f);
                drawer.Header("Water Physics");

                // --- Floatable
                drawer.ToggleField("Floatable", floatOn, Ui.Bool(v =>
                {
                    VehicleUtil.SetFloatable(vName, vehicle, obj, v);
                    editor.RequestRedraw();
                }), "Use this part's volume for buoyancy when it is below the water.");

                if (floatOn)
                    drawer.InfoField($"{entry.Volume:0.00} m³ ({(entry.FromMesh ? "mesh" : "box estimate")}), lifts {entry.Volume * Plugin.Instance.WaterDensity.Value / 1000f:0.00} t", 1);

                if (vehicle != null)
                {
                    int same = 0, sameOn = 0;
                    string guid = obj.GUID;
                    foreach (var o in VehicleUtil.AllObjects(vehicle))
                        if (o != null && o.GUID == guid)
                        {
                            same++;
                            if (VehicleUtil.IsFloatable(vName, o)) sameOn++;
                        }
                    if (same > 1)
                        drawer.ToggleField($"Floatable: all {same} parts of this type", sameOn == same, Ui.Bool(v =>
                        {
                            VehicleUtil.SetFloatableForType(vName, vehicle, obj, v);
                            editor.RequestRedraw();
                        }), "Tick or untick every copy of this part (mirrored and repeated add-ons).");
                }

                // --- Propeller
                drawer.ToggleField("Propeller", propOn, Ui.Bool(v =>
                {
                    VehicleUtil.SetPropeller(vName, vehicle, obj, v);
                    editor.RequestRedraw();
                }), "This part pushes the vehicle when it is under water. Power follows the tracks on its side (or the throttle and steering if there are no tracks), so steering works.");

                if (propOn)
                {
                    var e = entry;
                    drawer.Slider("Propeller thrust (kN)", e.PropThrustKN, 1f, 200f, Ui.Float(v => { e.PropThrustKN = (float)Math.Round(v, 1); DesignStore.MarkDirty(); }));
                    drawer.ToggleField("Reverse thrust", e.PropReverse, Ui.Bool(v => { e.PropReverse = v; DesignStore.MarkDirty(); editor.RequestRedraw(); }),
                        "Flip the push direction if the vehicle goes backwards when you drive forwards.");
                    drawer.ToggleField("Thrust along part's own axis", e.PropAlongPart, Ui.Bool(v => { e.PropAlongPart = v; DesignStore.MarkDirty(); editor.RequestRedraw(); }),
                        "Off: push along the vehicle's forward direction. On: push along this part's forward (blue) axis.");
                    drawer.InfoField($"Full power: {e.PropThrustKN:0.0} kN ≈ {e.PropThrustKN / 9.81f:0.0} t of push", 1);
                }

                if (!loggedOk) { loggedOk = true; Plugin.L.LogInfo("Water options added to the part inspector."); }
            }
            catch (Exception ex)
            {
                if (!loggedError) { loggedError = true; Plugin.L.LogError("Part inspector patch failed: " + ex); }
            }
        }
    }

    /// <summary>Adds paddle track segments to the game's track editor.</summary>
    [HarmonyPatch(typeof(TrackEditor), nameof(TrackEditor.OnGUI))]
    internal static class TrackEditorPatch
    {
        static bool loggedOk, loggedError;

        static void Postfix(TrackEditor __instance, IGUILayout layout)
        {
            try
            {
                var drawer = layout?.TryCast<IGUIElementDrawer>();
                if (drawer == null) return;
                var track = __instance.Component;
                if (track == null) return;
                var vehicle = track.GetComponentInParent<Vehicle>();
                string vName = VehicleUtil.NameOf(vehicle);
                var design = DesignStore.Get(vName, false);
                bool on = design?.PaddleTracks == true;
                var editor = __instance;

                drawer.AddSpace(8f);
                drawer.Header("Water Physics");
                drawer.ToggleField("Paddle track segments", on, Ui.Bool(v =>
                {
                    var d = DesignStore.Get(vName, true);
                    d.PaddleTracks = v;
                    DesignStore.MarkDirty();
                    DesignStore.SaveIfDirty();
                    VehicleUtil.RescanRequested = true;
                    Plugin.L.LogInfo($"'{vName}': paddle tracks {(v ? "on" : "off")}.");
                    editor.RequestRedraw();
                }), "Fit paddle (grouser) segments so the tracks push the vehicle through water.");

                if (on)
                {
                    var d = design;
                    drawer.Slider("Paddle strength (kN per m/s)", d.PaddleStrengthKN, 0.5f, 20f,
                        Ui.Float(v => { d.PaddleStrengthKN = (float)Math.Round(v, 1); DesignStore.MarkDirty(); }));
                    drawer.InfoField("Each track pushes harder the faster its belt runs compared with the hull's speed through the water. Steering works by running the tracks at different speeds.", 3);
                }

                if (!loggedOk) { loggedOk = true; Plugin.L.LogInfo("Paddle track option added to the track editor."); }
            }
            catch (Exception ex)
            {
                if (!loggedError) { loggedError = true; Plugin.L.LogError("Track editor patch failed: " + ex); }
            }
        }
    }

    /// <summary>Adds the water controls to Settings → Gameplay.</summary>
    [HarmonyPatch(typeof(GameplaySettingsMenu), nameof(GameplaySettingsMenu.DisplayGUI))]
    internal static class GameplaySettingsPatch
    {
        static bool loggedOk, loggedError;

        static void Postfix(IGUILayout layout)
        {
            try
            {
                var drawer = layout?.TryCast<IGUIElementDrawer>();
                if (drawer == null) return;
                var P = Plugin.Instance;
                var inv = System.Globalization.CultureInfo.InvariantCulture;

                drawer.AddSpace(10f);
                drawer.Header("Water Physics");
                drawer.ToggleField("Water enabled", P.Enabled.Value, Ui.Bool(v => P.Enabled.Value = v), "Master switch for water and buoyancy.");
                drawer.Slider("Water level (m)", P.WaterLevel.Value, P.SliderMin.Value, P.SliderMax.Value, Ui.Float(v => P.WaterLevel.Value = (float)Math.Round(v, 2)));
                drawer.InputField("Exact water level (m)", P.WaterLevel.Value.ToString("0.00", inv),
                    DelegateSupport.ConvertDelegate<UnityAction<string>>(new Action<string>(s =>
                    {
                        if (float.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Float, inv, out var v))
                        { P.WaterLevel.Value = v; Plugin.ConfigDirty = true; }
                    })));
                drawer.Slider("Wave height (m)", P.WaveHeight.Value, 0f, 3f, Ui.Float(v => P.WaveHeight.Value = v));
                drawer.Slider("Wave length (m)", P.WaveLength.Value, 4f, 60f, Ui.Float(v => P.WaveLength.Value = v));
                drawer.Slider("Wave direction (°)", P.WaveDirection.Value, 0f, 360f, Ui.Float(v => P.WaveDirection.Value = v));
                drawer.Slider("Wave speed", P.WaveSpeed.Value, 0f, 2f, Ui.Float(v => P.WaveSpeed.Value = v));
                drawer.Slider("Water density (kg/m³)", P.WaterDensity.Value, 500f, 1500f, Ui.Float(v => P.WaterDensity.Value = v));
                drawer.Slider("Water drag", P.LinearDrag.Value, 0f, 3f, Ui.Float(v => P.LinearDrag.Value = v));
                drawer.Slider("Rotation damping", P.AngularDrag.Value, 0f, 5f, Ui.Float(v => P.AngularDrag.Value = v));
                drawer.Slider("Paddle efficiency", P.PaddleEfficiency.Value, 0.05f, 1f, Ui.Float(v => P.PaddleEfficiency.Value = v));
                drawer.ToggleField("Show water surface", P.ShowWaterPlane.Value, Ui.Bool(v => P.ShowWaterPlane.Value = v), "Draw the water.");
                drawer.ToggleField("Transparent surface", P.TransparentWater.Value, Ui.Bool(v => P.TransparentWater.Value = v), "Turn off if the water renders oddly.");
                drawer.ToggleField("Lit surface", P.LitWater.Value, Ui.Bool(v => P.LitWater.Value = v), "Glossy, lit water so the waves are visible. Turn off if it renders oddly.");
                drawer.ToggleField("Splashes and spray", P.Splashes.Value, Ui.Bool(v => P.Splashes.Value = v), "Splashes, bow spray, paddle and propeller wash.");
                drawer.Slider("Splash size", P.SplashScale.Value, 0.2f, 3f, Ui.Float(v => P.SplashScale.Value = v));

                if (!loggedOk) { loggedOk = true; Plugin.L.LogInfo("Water settings added to Settings → Gameplay."); }
            }
            catch (Exception ex)
            {
                if (!loggedError) { loggedError = true; Plugin.L.LogError("Gameplay settings patch failed: " + ex); }
            }
        }
    }
}
