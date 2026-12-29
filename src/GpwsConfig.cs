using BepInEx.Configuration;
using UnityEngine;

namespace LifeslideGPWS
{
    public enum AutopilotVizMode
    {
        Full = 0,
        Minimal = 1,
        Always = 2,
        Off = 3
    }

    public sealed class GpwsConfig
    {
        // General
        public ConfigEntry<bool> Enabled;
        public ConfigEntry<string> SoundPack;
        public ConfigEntry<float> MasterVolume;
        public ConfigEntry<bool> ShowHud;
        public ConfigEntry<float> FeetPerUnit;
        public ConfigEntry<bool> IgnoreGamePauseForAudio;

        // Modes
        public ConfigEntry<bool> EnableTerrainWarnings;
        public ConfigEntry<bool> EnableSinkRate;
        public ConfigEntry<bool> EnableDontSink;
        public ConfigEntry<bool> EnableBankAngle;
        public ConfigEntry<bool> EnableStallWarning;
        public ConfigEntry<bool> EnableOverspeed;
        public ConfigEntry<bool> EnableAltitudeCallouts;
        public ConfigEntry<bool> EnableMinimums;
        public ConfigEntry<bool> EnableWindshear;
        public ConfigEntry<bool> EnableFireWarning;

        // Thresholds
        public ConfigEntry<float> PullUpTtiSeconds;
        public ConfigEntry<float> TerrainTtiSeconds;
        public ConfigEntry<float> TooLowAglFeet;
        public ConfigEntry<float> SinkRateFpm;
        public ConfigEntry<float> BankAngleDeg;
        public ConfigEntry<float> BankAngleMaxAglFeet;
        public ConfigEntry<float> StallCoefThreshold;
        public ConfigEntry<float> OverspeedRatio;
        public ConfigEntry<float> MinimumsFeet;
        public ConfigEntry<float> WindshearAccelThreshold;
        public ConfigEntry<float> ForwardProbeRadius;
        public ConfigEntry<float> ForwardMaxDistance;
        public ConfigEntry<float> MinSpeedForAlerts;
        public ConfigEntry<float> AlertCooldownMultiplier;

        // Autopilot
        public ConfigEntry<bool> AutopilotEnabled;
        public ConfigEntry<AutopilotVizMode> AutopilotViz;
        public ConfigEntry<float> ApLookaheadDistance;
        public ConfigEntry<float> ApProbeRadius;
        public ConfigEntry<float> ApPreferredAglUnits;
        public ConfigEntry<float> ApCorridorWeight;
        public ConfigEntry<float> ApObstacleWeight;
        public ConfigEntry<float> ApSmoothnessWeight;
        public ConfigEntry<float> ApKpYaw;
        public ConfigEntry<float> ApKdYaw;
        public ConfigEntry<float> ApKpPitch;
        public ConfigEntry<float> ApKdPitch;
        public ConfigEntry<bool> ApStallRecovery;
        public ConfigEntry<bool> ApPreferWideGaps;
        public ConfigEntry<bool> ApCollectTimeGems;
        public ConfigEntry<float> ApTimeGemWeight;
        public ConfigEntry<float> ApTimeGemRange;
        public ConfigEntry<float> ApUrgentTimeSeconds;
        public ConfigEntry<float> ApMaxGemDetourLateral;
        public ConfigEntry<bool> ApAvoidHazards;
        public ConfigEntry<float> ApHazardMargin;
        public ConfigEntry<bool> ApCollectPowerups;
        public ConfigEntry<bool> ApAutoUsePowerups;
        public ConfigEntry<bool> ApUseMpcPlanner;
        public ConfigEntry<float> ApMpcHorizonSeconds;
        public ConfigEntry<float> ApMpcSimDtNear;
        public ConfigEntry<bool> ApMpcShowAllScores;

        // Hotkeys
        public ConfigEntry<KeyCode> MuteKey;
        public ConfigEntry<KeyCode> HudToggleKey;
        public ConfigEntry<KeyCode> TestKey;
        public ConfigEntry<KeyCode> CyclePackKey;
        public ConfigEntry<KeyCode> AutopilotToggleKey;
        public ConfigEntry<KeyCode> AutopilotVizKey;

        // Debug
        public ConfigEntry<bool> LogTelemetry;

        public GpwsConfig(ConfigFile config)
        {
            Enabled = config.Bind("General", "Enabled", true,
                "Enable or disable GPWS callouts globally.");
            SoundPack = config.Bind("General", "SoundPack", "airbus_a220",
                "Active sound pack subfolder inside BepInEx/plugins/LifeslideGPWS/sounds/. Press F10 in-game to cycle.");
            MasterVolume = config.Bind("General", "MasterVolume", 0.65f,
                new ConfigDescription("Master GPWS callout volume (0.0 to 1.0).", new AcceptableValueRange<float>(0f, 1f)));
            ShowHud = config.Bind("General", "ShowHud", true,
                "Show compact cockpit telemetry strip & alert annunciator.");
            FeetPerUnit = config.Bind("General", "FeetPerUnit", 10.0f,
                "Virtual altitude scale: feet per Lifeslide Unity unit.");
            IgnoreGamePauseForAudio = config.Bind("General", "IgnoreGamePauseForAudio", true,
                "Allow F9 self-test and F10 pack-switch audio to play even when the game is paused.");

            EnableTerrainWarnings = config.Bind("Modes", "TerrainWarnings", true,
                "Enable forward collision warnings: PULL UP, TERRAIN TERRAIN, TOO LOW TERRAIN.");
            EnableSinkRate = config.Bind("Modes", "SinkRate", true,
                "Enable Mode 1 SINK RATE warning during very steep descents.");
            EnableDontSink = config.Bind("Modes", "DontSink", false,
                "Enable Mode 3 DON'T SINK warning.");
            EnableBankAngle = config.Bind("Modes", "BankAngle", true,
                "Enable BANK ANGLE warning when steeply banked at low altitude.");
            EnableStallWarning = config.Bind("Modes", "StallWarning", true,
                "Enable STALL warning based on PlayerPhysics.stallCoef.");
            EnableOverspeed = config.Bind("Modes", "Overspeed", true,
                "Enable OVERSPEED warning when well above PlayerStats.maxSpeed.");
            EnableAltitudeCallouts = config.Bind("Modes", "AltitudeCallouts", true,
                "Enable Mode 6 radio altimeter callouts (1000, 500, 400, 300, 200, 100, 50..10).");
            EnableMinimums = config.Bind("Modes", "Minimums", false,
                "Enable MINIMUMS callout when descending through MinimumsFeet.");
            EnableWindshear = config.Bind("Modes", "Windshear", false,
                "Enable WINDSHEAR warning.");
            EnableFireWarning = config.Bind("Modes", "FireWarning", true,
                "Enable CAUTION, FIRE warning when flying over fire (PlayerController.overFire).");

            PullUpTtiSeconds = config.Bind("Thresholds", "PullUpTtiSeconds", 0.85f,
                "Seconds to forward impact that triggers PULL UP.");
            TerrainTtiSeconds = config.Bind("Thresholds", "TerrainTtiSeconds", 1.45f,
                "Seconds to forward impact that triggers TERRAIN / CAUTION, TERRAIN.");
            TooLowAglFeet = config.Bind("Thresholds", "TooLowAglFeet", 55f,
                "Altitude AGL (ft) below which a very steep descent triggers TOO LOW, TERRAIN.");
            SinkRateFpm = config.Bind("Thresholds", "SinkRateFpm", 4200f,
                "Descent rate (virtual ft/min) required to trigger SINK RATE below 600 ft AGL.");
            BankAngleDeg = config.Bind("Thresholds", "BankAngleDeg", 60f,
                "Bank angle (degrees) that triggers BANK ANGLE when below BankAngleMaxAglFeet.");
            BankAngleMaxAglFeet = config.Bind("Thresholds", "BankAngleMaxAglFeet", 220f,
                "Maximum AGL (ft) where BANK ANGLE warnings are armed.");
            StallCoefThreshold = config.Bind("Thresholds", "StallCoefThreshold", 0.68f,
                "Lifeslide PlayerPhysics.stallCoef (0..1) threshold for STALL warning.");
            OverspeedRatio = config.Bind("Thresholds", "OverspeedRatio", 1.38f,
                "Ratio of current speed to PlayerStats.maxSpeed that triggers OVERSPEED.");
            MinimumsFeet = config.Bind("Thresholds", "MinimumsFeet", 150f,
                "Decision height AGL (ft) for MINIMUMS callout.");
            WindshearAccelThreshold = config.Bind("Thresholds", "WindshearAccelThreshold", 48f,
                "Sudden acceleration magnitude delta (units/s^2) triggering WINDSHEAR.");
            ForwardProbeRadius = config.Bind("Thresholds", "ForwardProbeRadius", 0.55f,
                "Radius (Unity units) of the forward TAWS spherecast.");
            ForwardMaxDistance = config.Bind("Thresholds", "ForwardMaxDistance", 85f,
                "Maximum forward lookahead distance (Unity units) for TAWS collision prediction.");
            MinSpeedForAlerts = config.Bind("Thresholds", "MinSpeedForAlerts", 6.0f,
                "Minimum airspeed (Unity units/s) before GPWS warnings arm.");
            AlertCooldownMultiplier = config.Bind("Thresholds", "AlertCooldownMultiplier", 1.6f,
                "Multiplier for repeat intervals between repeated GPWS alerts (higher = calmer).");

            AutopilotEnabled = config.Bind("Autopilot", "Enabled", false,
                "Start with smart autopilot engaged (toggle anytime with F6).");
            AutopilotViz = config.Bind("Autopilot", "VisualizationMode", AutopilotVizMode.Full,
                "Autopilot algorithm visualization: Full (when AP on), Minimal, Always (even manual), Off. Cycle with F5.");
            ApLookaheadDistance = config.Bind("Autopilot", "LookaheadDistance", 88f,
                "Base forward obstacle-avoidance distance in Unity units (scales with speed up to 155u).");
            ApProbeRadius = config.Bind("Autopilot", "ProbeRadius", 1.25f,
                "Spherecast clearance radius (Unity units) used by the 3D lattice planner.");
            ApPreferredAglUnits = config.Bind("Autopilot", "PreferredAglUnits", 14.5f,
                "Preferred height above terrain (Unity units) when no obstacle forces climbing higher.");
            ApCorridorWeight = config.Bind("Autopilot", "CorridorWeight", 2.15f,
                "Weight favoring smooth alignment with the long-horizon level spline corridor.");
            ApObstacleWeight = config.Bind("Autopilot", "ObstacleWeight", 4.8f,
                "Weight penalizing directions with low obstacle clearance.");
            ApSmoothnessWeight = config.Bind("Autopilot", "SmoothnessWeight", 1.25f,
                "Temporal coherence weight to prevent oscillation/hunting and conserve airspeed.");
            ApKpYaw = config.Bind("Autopilot", "KpYaw", 0.032f,
                "Proportional yaw gain (per degree of yaw error).");
            ApKdYaw = config.Bind("Autopilot", "KdYaw", 0.004f,
                "Derivative yaw damping gain (keep small; Lifeslide steer is angular rate).");
            ApKpPitch = config.Bind("Autopilot", "KpPitch", 0.030f,
                "Proportional pitch gain (per degree of pitch error).");
            ApKdPitch = config.Bind("Autopilot", "KdPitch", 0.005f,
                "Derivative pitch damping gain (keep small; Lifeslide steer is angular rate).");
            ApStallRecovery = config.Bind("Autopilot", "StallRecovery", true,
                "Lower the nose gently to recover airspeed during stalls when safe above terrain.");
            ApPreferWideGaps = config.Bind("Autopilot", "PreferWideGaps", true,
                "Apply VFH-style neighbor clearance smoothing so the plane threads the center of canyons and gaps.");
            ApCollectTimeGems = config.Bind("Autopilot", "CollectTimeGems", true,
                "Steer gently toward reachable yellow Time particles (Gems.Type.Time), scaling urgency with remaining time.");
            ApTimeGemWeight = config.Bind("Autopilot", "TimeGemWeight", 1.9f,
                "Base weight toward yellow Time streams (scales smoothly down when time is abundant, up when urgent).");
            ApTimeGemRange = config.Bind("Autopilot", "TimeGemRange", 160f,
                "Maximum forward distance (Unity units) to scan for yellow Time streams.");
            ApUrgentTimeSeconds = config.Bind("Autopilot", "UrgentTimeSeconds", 22f,
                "Remaining time (seconds) below which autopilot strongly prioritizes yellow Time streams.");
            ApMaxGemDetourLateral = config.Bind("Autopilot", "MaxGemDetourLateral", 26f,
                "Maximum lateral distance from the spline centerline allowed when detouring for a gem or powerup.");
            ApAvoidHazards = config.Bind("Autopilot", "AvoidHazards", true,
                "Actively route around CarnivorousPlant and DamageArea/DirectionalDamageArea hazards.");
            ApHazardMargin = config.Bind("Autopilot", "HazardMargin", 6.5f,
                "Extra spherical clearance margin (Unity units) added around detected damage sources.");
            ApCollectPowerups = config.Bind("Autopilot", "CollectPowerups", true,
                "Opportunistically steer through reachable powerups (green Will accelerate, Leap, Knowledge).");
            ApAutoUsePowerups = config.Bind("Autopilot", "AutoUsePowerups", true,
                "Automatically activate collected powerups (e.g. green Will boost on clear straights).");
            ApUseMpcPlanner = config.Bind("Autopilot", "UseMpcPlanner", true,
                "Use the 10s physics-simulation MPC rollout planner (disable to compare legacy lattice).");
            ApMpcHorizonSeconds = config.Bind("Autopilot", "MpcHorizonSeconds", 10.0f,
                "Forward physics simulation horizon (seconds) for candidate MPC plans.");
            ApMpcSimDtNear = config.Bind("Autopilot", "MpcSimDtNear", 0.08f,
                "Near-field MPC physics integration timestep (seconds, 0..2s); scales up smoothly farther out.");
            ApMpcShowAllScores = config.Bind("Autopilot", "MpcShowAllScores", false,
                "Show projected floating score text labels on candidate MPC trajectories in the 3D view (off by default to reduce clutter; scores remain in the leaderboard).");

            MuteKey = config.Bind("Hotkeys", "MuteKey", KeyCode.F7,
                "Toggle GPWS audio mute.");
            HudToggleKey = config.Bind("Hotkeys", "HudToggleKey", KeyCode.F8,
                "Toggle the compact GPWS cockpit HUD overlay.");
            TestKey = config.Bind("Hotkeys", "TestKey", KeyCode.F9,
                "Play a sample callout from the active sound pack and log live telemetry snapshot.");
            CyclePackKey = config.Bind("Hotkeys", "CyclePackKey", KeyCode.F10,
                "Cycle between available GPWS warning audio sets.");
            AutopilotToggleKey = config.Bind("Hotkeys", "AutopilotToggleKey", KeyCode.F6,
                "Toggle the smart terrain-navigating autopilot ON/OFF.");
            AutopilotVizKey = config.Bind("Hotkeys", "AutopilotVizKey", KeyCode.F5,
                "Cycle autopilot algorithm visualization (Full / Minimal / Always / Off).");

            LogTelemetry = config.Bind("Debug", "LogTelemetry", false,
                "Write periodic flight telemetry lines to BepInEx/LogOutput.log for threshold tuning.");
        }
    }
}
