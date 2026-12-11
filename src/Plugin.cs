using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using UnityEngine;

namespace SprocketWaterPhysics
{
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BasePlugin
    {
        public const string Guid = "com.sprocketmods.waterphysics";
        public const string Name = "Water Physics";
        public const string Version = "0.2.0";

        internal static ManualLogSource L;
        internal static Plugin Instance;
        internal static bool ConfigDirty;

        internal ConfigEntry<bool> Enabled;
        internal ConfigEntry<float> WaterLevel;
        internal ConfigEntry<float> SliderMin;
        internal ConfigEntry<float> SliderMax;
        internal ConfigEntry<float> WaterDensity;
        internal ConfigEntry<float> LinearDrag;
        internal ConfigEntry<float> AngularDrag;
        internal ConfigEntry<float> BoundsFillFactor;
        internal ConfigEntry<int> SampleResolution;
        internal ConfigEntry<bool> ShowWaterPlane;
        internal ConfigEntry<bool> TransparentWater;
        internal ConfigEntry<float> WaterPlaneSize;
        internal ConfigEntry<KeyCode> MenuKey;
        internal ConfigEntry<float> WaveHeight;
        internal ConfigEntry<float> WaveLength;
        internal ConfigEntry<float> WaveDirection;
        internal ConfigEntry<float> WaveSpeed;
        internal ConfigEntry<float> WaveMeshSize;
        internal ConfigEntry<bool> LitWater;
        internal ConfigEntry<bool> Splashes;
        internal ConfigEntry<float> SplashScale;
        internal ConfigEntry<float> PaddleEfficiency;
        internal ConfigEntry<float> UiScale;
        internal ConfigEntry<bool> PropDriveEnabled;
        internal ConfigEntry<bool> LogCrew;
        internal ConfigEntry<string> DriveTaskId;
        internal ConfigEntry<string> DriveInterfaceId;
        internal ConfigEntry<string> DriveIconId;
        internal ConfigEntry<string> DriveHostType;

        public override void Load()
        {
            L = Log;
            Instance = this;
            Config.SaveOnConfigSet = false; // the slider changes values every frame; save explicitly instead

            Enabled = Config.Bind("Water", "Enabled", true, "Master switch for water physics.");
            WaterLevel = Config.Bind("Water", "WaterLevel", 0f, "World-space height (metres) of the water surface.");
            SliderMin = Config.Bind("Water", "SliderMin", -50f, "Lowest value on the water height slider.");
            SliderMax = Config.Bind("Water", "SliderMax", 150f, "Highest value on the water height slider.");
            WaterDensity = Config.Bind("Physics", "WaterDensity", 1000f, "Water density in kg/m^3 (fresh water 1000, sea water ~1025).");
            LinearDrag = Config.Bind("Physics", "LinearDrag", 0.6f, "Water drag per submerged cubic metre, scaled by density. Higher = more sluggish in water.");
            AngularDrag = Config.Bind("Physics", "AngularDrag", 0.8f, "Rotational damping per second when fully submerged.");
            BoundsFillFactor = Config.Bind("Physics", "BoundsFillFactor", 0.8f,
                "When a part's real mesh volume can't be measured, its bounding box volume is multiplied by this.");
            SampleResolution = Config.Bind("Physics", "SampleResolution", 3,
                new ConfigDescription("Buoyancy sample points per axis for each floatable part (1-4). Higher = smoother, slightly slower.",
                    new AcceptableValueRange<int>(1, 4)));
            ShowWaterPlane = Config.Bind("Visuals", "ShowWaterPlane", true, "Draw a water surface at the water level.");
            TransparentWater = Config.Bind("Visuals", "TransparentWater", true, "Try to make the water surface see-through (turn off if it renders oddly).");
            WaterPlaneSize = Config.Bind("Visuals", "WaterPlaneSize", 4000f, "Width of the drawn water surface in metres (it follows the camera).");
            WaveHeight = Config.Bind("Waves", "WaveHeight", 0.4f, "Crest-to-trough height of the main wave in metres (0 = flat water).");
            WaveLength = Config.Bind("Waves", "WaveLength", 16f, "Distance between crests of the main wave in metres.");
            WaveDirection = Config.Bind("Waves", "WaveDirection", 30f, "Compass direction the waves travel towards, in degrees.");
            WaveSpeed = Config.Bind("Waves", "WaveSpeed", 1f, "Wave speed multiplier (1 = realistic for the wave length).");
            WaveMeshSize = Config.Bind("Visuals", "WaveMeshSize", 220f, "Width of the detailed animated water area around the camera, in metres.");
            LitWater = Config.Bind("Visuals", "LitWater", true, "Use a lit, glossy water material so wave shapes are visible (turn off if it renders oddly).");
            Splashes = Config.Bind("Visuals", "Splashes", true, "Splashes when vehicles hit the water, plus bow spray, paddle and propeller wash.");
            SplashScale = Config.Bind("Visuals", "SplashScale", 1f, "Size multiplier for splashes and spray.");
            PaddleEfficiency = Config.Bind("Physics", "PaddleEfficiency", 0.3f,
                "Fraction of belt speed paddle tracks can turn into hull speed (real tracked amphibians manage roughly 0.2-0.4).");
            MenuKey = Config.Bind("UI", "MenuKey", KeyCode.F8, "Key that opens/closes the Water Physics menu.");
            UiScale = Config.Bind("UI", "UiScale", 1f, "Scale of the mod's on-screen menus.");

            PropDriveEnabled = Config.Bind("PropellerDrive", "Enabled", false,
                "EXPERIMENTAL: give vehicles with a propeller but no engine/transmission a driver crew role, so boats can be driven. Needs a game restart.");
            LogCrew = Config.Bind("PropellerDrive", "LogCrew", true,
                "Write every vehicle's crew operables (roles) to the log when they change. Useful for diagnosing the driver role.");
            DriveTaskId = Config.Bind("PropellerDrive", "TaskIdentifier", "",
                "Optional override of the driver operable's TaskIdentifier (leave empty to copy it from a real driver found in the log).");
            DriveInterfaceId = Config.Bind("PropellerDrive", "InterfaceIdentifier", "", "Optional override of the driver operable's InterfaceIdentifier.");
            DriveIconId = Config.Bind("PropellerDrive", "IconIdentifier", "", "Optional override of the driver operable's IconIdentifier.");
            DriveHostType = Config.Bind("PropellerDrive", "HostComponentType", "PowertrainSteeringControls", "Name of the component the driver role is attached to (the part the driver operates). Falls back to the propeller part if the vehicle has none.");

            DesignStore.Load();
            PropellerDrive.Init();

            try
            {
                new HarmonyLib.Harmony(Guid).PatchAll(typeof(Plugin).Assembly);
                L.LogInfo("Patched VehicleObjectEditor.OnGUI, TrackEditor.OnGUI and GameplaySettingsMenu.DisplayGUI");
            }
            catch (System.Exception ex) { L.LogError("Harmony patching failed: " + ex); }

            try { AddComponent<WaterController>(); }
            catch (System.Exception ex) { L.LogError("Could not start the water controller: " + ex); }

            L.LogInfo($"{Name} {Version} loaded. Water settings: {MenuKey.Value} overlay, or Settings > Gameplay.");
        }
    }
}
