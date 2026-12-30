using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Dreamteck.Forever;
using Dreamteck.Splines;
using UnityEngine;

namespace LifeslideGPWS
{
    public enum AutopilotState
    {
        Off = 0,
        Navigate = 1,
        Avoid = 2,
        AvoidHazard = 3,
        Escape = 4,
        StallRecovery = 5,
        SeekTime = 6,
        SeekPowerup = 7
    }

    public struct PlannerRaySample
    {
        public int Col;
        public int Row;
        public float YawDeg;
        public float PitchDeg;
        public Vector3 Direction;
        public Vector3 EndPoint;
        public bool Hit;
        public float HitDistance;
        public float RawClearance;      // 0..1
        public float SmoothClearance;   // 0..1 (neighbor-blurred VFH clearance)
        public float HazardPenalty;     // >= 0
        public float TotalScore;        // higher is better
        public bool IsBest;
        public bool IsEmergency;
    }

    public struct HazardInfo
    {
        public Vector3 Center;
        public float Radius;
        public float Distance;
        public bool IsPlant;
        public string Label;
    }

    public struct PowerupInfo
    {
        public Vector3 Position;
        public float Distance;
        public Powerup.PowerupType Type;
        public string Label;
        public bool IsTarget;
    }

    public struct AutopilotPlan
    {
        public bool Valid;
        public bool Engaged;
        public AutopilotState State;
        public Vector3 PlanePos;
        public Vector3 PlaneForward;
        public Vector3 PlaneRight;
        public Vector3 PlaneUp;
        public Vector3 Velocity;
        public float Speed;
        public float LookaheadDist;

        // Long-horizon level spline corridor waypoints ahead
        public Vector3[] SplinePoints;
        public int SplineCount;
        public bool HasSpline;
        public Vector3 CorridorTarget;
        public Vector3 FarCorridorTarget;
        public bool HasBestLane;
        public Vector3[] BestLaneKnots;
        public int BestLaneKnotCount;
        public float LateralOffset;
        public float CorridorTargetYawDeg;
        public float CorridorTargetPitchDeg;

        // 10s Physics-Simulation MPC Planner telemetry
        public bool UseMpc;
        public float MpcHorizonSeconds;
        public MpcPlanResult[] MpcPlans;
        public int MpcPlanCount;
        public int[] MpcRankedIndices;
        public int MpcBestIndex;
        public string MpcBestName;
        public float MpcBestCrashTime;
        public int MpcBestGemsPredicted;
        public bool MpcBestWillPredicted;
        public bool MpcShowAllScores;

        // Time gem & stream telemetry
        public bool HasTimeController;
        public float RemainingTime;
        public float TimeUrgency; // 0 (abundant) -> 1 (critical)
        public bool HasTargetGem;
        public Vector3 TargetGemPos;
        public float TargetGemDist;
        public float TargetGemYawDeg;
        public float TargetGemPitchDeg;
        public bool UrgentTime;
        public Vector3[] VisibleGems;
        public int VisibleGemCount;
        public Vector3[] TargetStreamPoints;
        public int TargetStreamCount;
        public int TotalTimeGemsAhead;
        public int TimeGemsCollected;

        // Hazards (CarnivorousPlant, DamageArea, DirectionalDamageArea)
        public HazardInfo[] Hazards;
        public int HazardCount;
        public float NearestHazardDist;
        public bool AvoidingHazard;

        // Powerups (green Will accelerate, Leap, Knowledge)
        public PowerupInfo[] Powerups;
        public int PowerupCount;
        public bool HasTargetPowerup;
        public Vector3 TargetPowerupPos;
        public float TargetPowerupDist;
        public string TargetPowerupLabel;
        public float TargetPowerupYawDeg;
        public float TargetPowerupPitchDeg;
        public string HeldPowerupLabel;
        public int PowerupsUsed;

        // Hoops (BirthHoop in Level 0, FlightHoop in Space levels)
        public Vector3[] Hoops;
        public int HoopCount;

        // 7x5 candidate lattice
        public PlannerRaySample[] Rays;
        public int RayCount;
        public int BestIndex;
        public int BestCol;
        public int BestRow;

        // Chosen smoothed aim & predicted path arc
        public Vector3 DesiredDir;
        public Vector3 SmoothedDir;
        public Vector3[] PathArc;
        public int PathArcCount;

        // Controller telemetry
        public float YawErrorDeg;
        public float PitchErrorDeg;
        public Vector2 CommandSteer;
        public float BestClearance;
        public float CenterClearance;
        public float BestScore;
        public float AgUnits;
        public float StallCoef;
        public float CorridorDist;
    }

    public sealed class AutopilotController
    {
        public const int GridCols = 7;
        public const int GridRows = 5;
        public const int TotalRays = GridCols * GridRows;
        public const int MaxSplinePoints = 48;
        public const int PathArcPoints = 14;
        public const int MaxVisibleGems = 40;
        public const int MaxStreamPoints = 20;
        public const int MaxHazards = 24;
        public const int MaxPowerups = 16;
        public const int MaxMpcPlans = 25;
        public const int MaxMpcSamples = 48;
        public const int MaxSimGems = 160;
        public const int MaxSimPowerups = 24;
        public const int MaxSimHoops = 16;

        private struct MpcPlanSpec
        {
            public string Name;
            public int Mode; // 0=prev, 1=spline, 2=gemSeek, 3=pwrSeek, 4=openLoopThenSpline, 5=twoStageThenSpline, 6=gemClusterSeek
            public float OpenLoopDur;
            public Vector2 OpenLoopCmd;
            public float Stage2Dur;
            public Vector2 Stage2Cmd;
            public float FollowLat;
            public float FollowAlt;
            public float StabilityBonus;
        }

        private static readonly MpcPlanSpec[] MpcSpecs = new MpcPlanSpec[MaxMpcPlans]
        {
            new MpcPlanSpec { Name = "PREV",    Mode = 0, OpenLoopDur = 0.16f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 14.0f, StabilityBonus = 3.0f },
            // 5 wide lateral corridor lanes spanning the entire canyon (-32u .. +32u)
            new MpcPlanSpec { Name = "W-LEFT",  Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat = -32f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "MID-L",   Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat = -16f, FollowAlt = 13.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "CENTER",  Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 13.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "MID-R",   Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =  16f, FollowAlt = 13.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "W-RIGHT", Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =  32f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            // 3 distinct altitude profiles (floor speed run -> soaring ridge)
            new MpcPlanSpec { Name = "LOW-SPD", Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt =  6.5f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "HIGH-24", Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 24.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "SOAR-32", Mode = 1, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 32.0f, StabilityBonus = 0.0f },
            // 3 dedicated item-seeking lines (nearest gem stream, densest gem cluster, powerups)
            new MpcPlanSpec { Name = "GEM-RUN", Mode = 2, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 10.5f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "GEM-CLU", Mode = 6, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 10.5f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "PWR-RUN", Mode = 3, OpenLoopDur = 0.00f, OpenLoopCmd = Vector2.zero,                FollowLat =   0f, FollowAlt = 12.5f, StabilityBonus = 0.0f },
            // 4 bold sweeping / snapping lateral maneuvers (distinct wide arcs!)
            new MpcPlanSpec { Name = "L-SNAP",  Mode = 4, OpenLoopDur = 0.65f, OpenLoopCmd = new Vector2(-1.00f,  0.00f), FollowLat = -28f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "L-SWING", Mode = 4, OpenLoopDur = 0.95f, OpenLoopCmd = new Vector2(-0.62f,  0.00f), FollowLat = -22f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "R-SWING", Mode = 4, OpenLoopDur = 0.95f, OpenLoopCmd = new Vector2( 0.62f,  0.00f), FollowLat =  22f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "R-SNAP",  Mode = 4, OpenLoopDur = 0.65f, OpenLoopCmd = new Vector2( 1.00f,  0.00f), FollowLat =  28f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            // 3 energy-diving arcs (left / straight / right)
            new MpcPlanSpec { Name = "DIVE-L",  Mode = 4, OpenLoopDur = 0.70f, OpenLoopCmd = new Vector2(-0.72f,  0.48f), FollowLat = -20f, FollowAlt =  8.5f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "DIVE-C",  Mode = 4, OpenLoopDur = 0.75f, OpenLoopCmd = new Vector2( 0.00f,  0.60f), FollowLat =   0f, FollowAlt =  7.5f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "DIVE-R",  Mode = 4, OpenLoopDur = 0.70f, OpenLoopCmd = new Vector2( 0.72f,  0.48f), FollowLat =  20f, FollowAlt =  8.5f, StabilityBonus = 0.0f },
            // 3 climb-over escapes (left / straight / right — strong pull-up authority for sudden ridges & plants!)
            new MpcPlanSpec { Name = "CLMB-L",  Mode = 4, OpenLoopDur = 0.56f, OpenLoopCmd = new Vector2(-0.80f, -0.72f), FollowLat = -20f, FollowAlt = 25.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "CLMB-C",  Mode = 4, OpenLoopDur = 0.50f, OpenLoopCmd = new Vector2( 0.00f, -0.95f), FollowLat =   0f, FollowAlt = 26.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "CLMB-R",  Mode = 4, OpenLoopDur = 0.56f, OpenLoopCmd = new Vector2( 0.80f, -0.72f), FollowLat =  20f, FollowAlt = 25.0f, StabilityBonus = 0.0f },
            // 3 true 2-stage S-curve & dive-then-pop maneuvers!
            new MpcPlanSpec { Name = "S-L->R",  Mode = 5, OpenLoopDur = 0.55f, OpenLoopCmd = new Vector2(-0.85f,  0.00f), Stage2Dur = 0.65f, Stage2Cmd = new Vector2( 0.85f,  0.00f), FollowLat =  18f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "S-R->L",  Mode = 5, OpenLoopDur = 0.55f, OpenLoopCmd = new Vector2( 0.85f,  0.00f), Stage2Dur = 0.65f, Stage2Cmd = new Vector2(-0.85f,  0.00f), FollowLat = -18f, FollowAlt = 14.0f, StabilityBonus = 0.0f },
            new MpcPlanSpec { Name = "D->UP",   Mode = 5, OpenLoopDur = 0.60f, OpenLoopCmd = new Vector2( 0.00f,  0.58f), Stage2Dur = 0.55f, Stage2Cmd = new Vector2( 0.00f, -0.60f), FollowLat =   0f, FollowAlt = 21.0f, StabilityBonus = 0.0f }
        };

        private struct StreamCandidate
        {
            public Gems Group;
            public float Score;
            public Vector3 EntryPos;
            public Vector3 AimPos;
            public float EntryDist;
        }

        private readonly GpwsConfig _config;
        private readonly RaycastHit[] _hitBuffer = new RaycastHit[64];
        private Vector3 _lastHitNormal = Vector3.up;
        private readonly SplineSample _sampleScratch = new SplineSample();

        private readonly Vector3[] _splinePoints = new Vector3[MaxSplinePoints];
        private readonly Vector3[] _splineRights = new Vector3[MaxSplinePoints];
        private readonly Vector3[] _splineForwards = new Vector3[MaxSplinePoints];
        private readonly float[] _splineArcDist = new float[MaxSplinePoints];
        private readonly float[] _splineFloorY = new float[MaxSplinePoints];
        private int _mpcTickCounter = 0;
        private readonly MpcPlanResult[] _mpcPlans = new MpcPlanResult[MaxMpcPlans];
        private readonly int[] _mpcRankedIndices = new int[MaxMpcPlans];
        private readonly Vector3[] _simGemPos = new Vector3[MaxSimGems];
        private readonly int[] _simGemStamp = new int[MaxSimGems];
        private readonly int[] _simGemDensity = new int[MaxSimGems];
        private int _simGemCount = 0;
        private Vector3 _simGemMin = Vector3.zero;
        private Vector3 _simGemMax = Vector3.zero;
        private readonly Vector3[] _simPwrPos = new Vector3[MaxSimPowerups];
        private readonly Powerup.PowerupType[] _simPwrType = new Powerup.PowerupType[MaxSimPowerups];
        private readonly int[] _simPwrStamp = new int[MaxSimPowerups];
        private int _simPwrCount = 0;
        private Vector3 _simPwrMin = Vector3.zero;
        private Vector3 _simPwrMax = Vector3.zero;
        private readonly Vector3[] _simHoopPos = new Vector3[MaxSimHoops];
        private readonly int[] _simHoopStamp = new int[MaxSimHoops];
        private int _simHoopCount = 0;
        private Vector3 _simHoopMin = Vector3.zero;
        private Vector3 _simHoopMax = Vector3.zero;
        private float _mpcLastReplanMs = 0f;
        private float _mpcRemainingTime = 99f;
        private bool _mpcCachedHasSpline = false;
        private int _mpcCachedSplineCount = 0;
        private Vector3 _mpcCachedCorridorTarget = Vector3.zero;
        private Vector3 _mpcCachedFarCorridorTarget = Vector3.zero;
        private float _mpcCachedLateralOffset = 0f;
        private float _mpcCachedCorridorDist = 0f;
        private Vector3 _mpcCachedCorridorDir = Vector3.forward;
        private int _mpcCachedHazardCount = 0;
        private float _mpcCachedNearestHazardDist = 999f;
        private int _mpcCachedPowerupCount = 0;
        private bool _mpcCachedHasTargetPowerup = false;
        private Vector3 _mpcCachedTargetPowerupPos = Vector3.zero;
        private float _mpcCachedTargetPowerupDist = -1f;
        private string _mpcCachedTargetPowerupLabel = string.Empty;
        private float _mpcCachedTargetPowerupYawDeg = 0f;
        private float _mpcCachedTargetPowerupPitchDeg = 0f;
        private bool _mpcCachedHasTargetGem = false;
        private Vector3 _mpcCachedTargetGemPos = Vector3.zero;
        private float _mpcCachedTargetGemDist = -1f;
        private int _mpcCachedVisibleGemCount = 0;
        private int _mpcCachedTargetStreamCount = 0;
        private int _mpcCachedTotalTimeGemsAhead = 0;
        private float _mpcCachedTargetGemYawDeg = 0f;
        private float _mpcCachedTargetGemPitchDeg = 0f;
        public float MpcLastReplanMs { get { return _mpcLastReplanMs; } }
        private int _simStamp = 1;
        private Vector2 _mpcBestCmd = Vector2.zero;
        private int _mpcBestIdx = 1;
        private int _mpcCommittedIdx = 1;
        private float _mpcCommitTimer = 0f;
        private float _mpcLastBestCrashTime = 10f;
        private bool _mpcHasValidPlan = false;
        private bool _mpcLoggedParams = false;
        private float _mpcMaxSpd = 70f;
        private Vector3 _mpcLastPwrPlanInfo = Vector3.zero; // x=score, y=crashT, z=hzPen
        private int _mpcLastPwrWill = 0;
        private float _chosenLaneLat = 0f;
        private float _chosenLaneHeight = 10f;
        private readonly Vector3[] _laneKnots = new Vector3[6];
        private readonly Vector3[] _bestLaneKnots = new Vector3[6];
        private int _bestLaneKnotCount = 0;
        private float _bestLaneClearance = 0f;
        private bool _hasBestLane = false;
        private static readonly float[] LaneLatOffsets = { -26f, -17f, -8.5f, 0f, 8.5f, 17f, 26f };
        private static readonly float[] LaneHeightOffsets = { 9.5f, 15.5f, 23.0f };
        private static readonly int[] LaneSplineIdx = { 0, 1, 2, 4, 6, 9 };
        private readonly PlannerRaySample[] _rays = new PlannerRaySample[TotalRays];
        private readonly Vector3[] _pathArc = new Vector3[PathArcPoints];
        private readonly Vector3[] _visibleGems = new Vector3[MaxVisibleGems];
        private readonly Vector3[] _targetStreamPoints = new Vector3[MaxStreamPoints];
        private readonly HazardInfo[] _hazards = new HazardInfo[MaxHazards];
        private readonly PowerupInfo[] _powerups = new PowerupInfo[MaxPowerups];
        private readonly List<KeyValuePair<float, Vector3>> _streamSortBuf = new List<KeyValuePair<float, Vector3>>(32);

        // Cached read-only reflection accessors
        private static readonly FieldInfo FiGemsList =
            typeof(Gems).GetField("gems", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FiGemsCollectRange =
            typeof(Gems).GetField("_collectRange", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private float _realGemCollectRange = 4.0f;
        private readonly float[] _simGemRange = new float[MaxSimGems];
        private bool _loggedGemRange = false;
        private static readonly Type GemType = typeof(Gems).GetNestedType("Gem", BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo FiGemPos =
            GemType != null ? GemType.GetField("position", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) : null;
        private static readonly FieldInfo FiGemOffset =
            GemType != null ? GemType.GetField("positionOffset", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) : null;
        private static readonly FieldInfo FiGemCollected =
            GemType != null ? GemType.GetField("collected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) : null;
        private static readonly FieldInfo FiGemFollow =
            GemType != null ? GemType.GetField("followState", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) : null;
        private static readonly FieldInfo FiCollectableCollected =
            typeof(Collectable).GetField("_collected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FiPowerupCanCollect =
            typeof(Powerup).GetField("_canBeCollected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FiBirthHoopPassed =
            typeof(BirthHoop).GetField("passed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FiFlightHoopPassed =
            typeof(FlightHoop).GetField("passed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo MiPlayerPowerupsUse =
            typeof(PlayerPowerups).GetMethod("Use", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // Cached scene object lists (refreshed gently every ~0.75-0.9s)
        private Gems[] _cachedGemGroups = new Gems[0];
        private CarnivorousPlant[] _cachedPlants = new CarnivorousPlant[0];
        private DamageArea[] _cachedDamageAreas = new DamageArea[0];
        private Powerup[] _cachedPowerups = new Powerup[0];
        private BirthHoop[] _cachedBirthHoops = new BirthHoop[0];
        private FlightHoop[] _cachedFlightHoops = new FlightHoop[0];
        private float _gemRefreshTimer = 0f;
        private float _hazardRefreshTimer = 0f;
        private float _powerupRefreshTimer = 0f;
        private float _hoopRefreshTimer = 0f;
        private float _timeRefreshTimer = 0f;

        private Gems _lockedStream = null;
        private TimeController _timeController = null;
        private PlayerVitalityStory _storyVitality = null;
        private PlayerGemCollector _gemCollector = null;
        private PlayerPowerups _playerPowerups = null;
        private int _timeGemsCollected = 0;
        private int _powerupsUsed = 0;
        private float _heldPowerupTimer = 0f;
        private Powerup _lastHeldPowerup = null;

        private Vector3 _smoothedDesiredDir = Vector3.forward;
        private bool _hasSmoothedDir = false;
        private Vector3 _smoothedCorridorTarget = Vector3.zero;
        private bool _hasSmoothedCorridorTarget = false;
        private float _escapeHoldTimer = 0f;
        private int _escapeSideSign = 0; // -1 left, +1 right hysteresis during emergency dodge
        private float _prevYawErr = 0f;
        private float _prevPitchErr = 0f;
        private float _filtDYaw = 0f;
        private float _filtDPitch = 0f;
        private Vector2 _lastCommand = Vector2.zero;
        private Vector2 _smoothedCommand = Vector2.zero;
        private PlayerController _hookedPlayer = null;
        private PlayerPhysics.VectorOverride _overrideDelegate;
        private Action<Gems.Type> _onCollectGemDelegate;
        private int _overrideCalls = 0;

        public AutopilotPlan Plan { get; private set; }
        public bool IsEngaged { get { return _config.AutopilotEnabled.Value; } }
        public int OverrideCalls { get { return _overrideCalls; } }
        public void ResetOverrideCalls() { _overrideCalls = 0; }
        public Vector3 MpcLastPwrPlanInfo { get { return _mpcLastPwrPlanInfo; } }
        public int MpcLastPwrWill { get { return _mpcLastPwrWill; } }

        public AutopilotController(GpwsConfig config)
        {
            _config = config;
            _overrideDelegate = OnSteerInputOverride;
            _onCollectGemDelegate = OnCollectGem;
            for (int i = 0; i < MaxMpcPlans; i++)
            {
                _mpcPlans[i] = new MpcPlanResult
                {
                    Name = MpcSpecs[i].Name,
                    Index = i,
                    Points = new Vector3[MaxMpcSamples],
                    Times = new float[MaxMpcSamples],
                    PointCount = 0
                };
                _mpcRankedIndices[i] = i;
            }
            Reset();
        }

        public void Reset()
        {
            _hasSmoothedDir = false;
            _hasSmoothedCorridorTarget = false;
            _hasBestLane = false;
            _bestLaneKnotCount = 0;
            _bestLaneClearance = 0f;
            _chosenLaneLat = 0f;
            _chosenLaneHeight = 10f;
            _escapeHoldTimer = 0f;
            _escapeSideSign = 0;
            _smoothedDesiredDir = Vector3.forward;
            _prevYawErr = 0f;
            _prevPitchErr = 0f;
            _filtDYaw = 0f;
            _filtDPitch = 0f;
            _lastCommand = Vector2.zero;
            _smoothedCommand = Vector2.zero;
            _cachedGemGroups = new Gems[0];
            _cachedPlants = new CarnivorousPlant[0];
            _cachedDamageAreas = new DamageArea[0];
            _cachedPowerups = new Powerup[0];
            _cachedBirthHoops = new BirthHoop[0];
            _cachedFlightHoops = new FlightHoop[0];
            _simHoopCount = 0;
            _gemRefreshTimer = 0.0f;
            _hazardRefreshTimer = 0.30f;
            _powerupRefreshTimer = 0.60f;
            _hoopRefreshTimer = 0.10f;
            _timeRefreshTimer = 0f;
            _lockedStream = null;
            _timeController = null;
            _storyVitality = null;
            _timeGemsCollected = 0;
            _powerupsUsed = 0;
            _heldPowerupTimer = 0f;
            _lastHeldPowerup = null;
            _mpcTickCounter = 0;
            _mpcBestCmd = Vector2.zero;
            _mpcBestIdx = 1;
            _mpcCommittedIdx = 1;
            _mpcCommitTimer = 0f;
            _mpcLastBestCrashTime = 10f;
            _mpcHasValidPlan = false;
            _mpcLoggedParams = false;
            _loggedGemRange = false;
            for (int i = 0; i < MaxMpcPlans; i++)
            {
                _mpcPlans[i].PointCount = 0;
                _mpcPlans[i].IsBest = false;
                _mpcPlans[i].TotalScore = 0f;
                _mpcRankedIndices[i] = i;
            }
            Plan = new AutopilotPlan
            {
                SplinePoints = _splinePoints,
                Rays = _rays,
                PathArc = _pathArc,
                VisibleGems = _visibleGems,
                TargetStreamPoints = _targetStreamPoints,
                Hazards = _hazards,
                Powerups = _powerups,
                MpcPlans = _mpcPlans,
                MpcRankedIndices = _mpcRankedIndices
            };
        }

        public void AttachToPlayer(PlayerController player)
        {
            if (_hookedPlayer == player)
                return;

            Detach();
            if (player != null && player.physics != null)
            {
                player.physics.steerInputOverride += _overrideDelegate;
                _hookedPlayer = player;
                _gemCollector = player.GetComponentInChildren<PlayerGemCollector>();
                if (_gemCollector != null)
                    _gemCollector.onCollectGem += _onCollectGemDelegate;
                _playerPowerups = player.GetComponentInChildren<PlayerPowerups>();
                if (_playerPowerups == null)
                    _playerPowerups = PlayerPowerups.instance;
            }
        }

        public void Detach()
        {
            if (_hookedPlayer != null && _hookedPlayer.physics != null)
                _hookedPlayer.physics.steerInputOverride -= _overrideDelegate;
            if (_gemCollector != null)
                _gemCollector.onCollectGem -= _onCollectGemDelegate;
            _gemCollector = null;
            _playerPowerups = null;
            _hookedPlayer = null;
        }

        private void OnCollectGem(Gems.Type gemType)
        {
            if (gemType == Gems.Type.Time)
                _timeGemsCollected++;
        }

        private Vector2 OnSteerInputOverride(Vector2 manualInput)
        {
            _overrideCalls++;
            if (!_config.AutopilotEnabled.Value || !Plan.Valid)
                return manualInput;

            return _smoothedCommand;
        }

        public void Step(PlayerController player, FlightTelemetry telemetry, float dt)
        {
            bool shouldPlan = _config.AutopilotEnabled.Value || _config.AutopilotViz.Value == AutopilotVizMode.Always;
            if (!shouldPlan || player == null || player.physics == null || player.trs == null || dt <= 0.0001f)
            {
                AutopilotPlan p = Plan;
                p.Valid = false;
                p.Engaged = _config.AutopilotEnabled.Value;
                p.State = _config.AutopilotEnabled.Value ? AutopilotState.Navigate : AutopilotState.Off;
                Plan = p;
                _smoothedCommand = Vector2.zero;
                return;
            }

            AttachToPlayer(player);

            PlayerPhysics phys = player.physics;
            Transform trs = player.trs;
            Vector3 pos = trs.position;
            Vector3 vel = phys.velocity;
            float speed = phys.magnitude > 0.1f ? phys.magnitude : vel.magnitude;
            float maxSpd = telemetry.MaxSpeedUnits > 0.1f ? telemetry.MaxSpeedUnits : 70f;
            float speedFrac = Mathf.Clamp01(speed / maxSpd);
            Vector3 fwd = speed > 0.5f ? (vel / speed) : trs.forward;
            Vector3 up = Vector3.up;
            Vector3 right = Vector3.Cross(up, fwd);
            if (right.sqrMagnitude < 0.0001f)
                right = trs.right;
            else
                right.Normalize();
            Vector3 frameUp = Vector3.Cross(fwd, right).normalized;

            int mask = player.collisionMask.value;
            if (mask == 0)
                mask = ~0;

            // Long-horizon lookahead distance (85..155u scaled by speed)
            float lookahead = Mathf.Clamp(
                Mathf.Max(_config.ApLookaheadDistance.Value, speed * 1.9f),
                80f, 155f);
            float probeRadius = Mathf.Clamp(_config.ApProbeRadius.Value, 0.35f, 3.0f);

            // 0. Refresh world references
            RefreshWorldReferences(player, dt);
            bool hasTimer = false;
            float remainingTime = 99f;
            if (_storyVitality != null)
            {
                hasTimer = true;
                remainingTime = _storyVitality.time;
            }
            else if (_timeController != null && (_timeController.countDown || _timeController.remainingTime > 0.01f))
            {
                hasTimer = true;
                remainingTime = _timeController.remainingTime;
            }

            // Smooth urgency curve: calm when abundant (>38s), balanced (20-38s), strong (<20s)
            float timeUrgency = hasTimer
                ? Mathf.Clamp01(Mathf.InverseLerp(42f, 14f, remainingTime))
                : 0.40f;
            bool urgentTime = hasTimer && remainingTime <= _config.ApUrgentTimeSeconds.Value;

            // Fast-path for non-replan MPC ticks: skip ALL spline projections, scene scans, reflection,
            // and physics rollouts — just slew the committed steering command & auto-use powerups (< 0.02 ms!).
            bool useMpcEarly = _config.ApUseMpcPlanner.Value;
            if (useMpcEarly && _mpcHasValidPlan)
            {
                _mpcTickCounter++;
                _mpcCommitTimer += dt;
                int replanStride = (_mpcLastBestCrashTime < 2.2f || (_mpcCachedNearestHazardDist < 42f && telemetry.AglUnits < 16f)) ? 3 : 6;
                if ((_mpcTickCounter % replanStride) != 0)
                {
                    Powerup heldEarly = (_playerPowerups != null) ? _playerPowerups.current : null;
                    string heldLabelEarly = heldEarly != null ? FormatPowerupLabel(heldEarly.type) : string.Empty;
                    if (heldEarly != _lastHeldPowerup) { _lastHeldPowerup = heldEarly; _heldPowerupTimer = 0f; }
                    else if (heldEarly != null) { _heldPowerupTimer += dt; }

                    StepMpcPlanner(
                        player, telemetry, pos, vel, fwd, right, frameUp,
                        speed, maxSpd, speedFrac, lookahead,
                        _mpcCachedHasSpline, _mpcCachedSplineCount, _mpcCachedCorridorTarget, _mpcCachedFarCorridorTarget,
                        _mpcCachedLateralOffset, _mpcCachedCorridorDist, _mpcCachedCorridorDir,
                        hasTimer, remainingTime, timeUrgency, urgentTime,
                        _mpcCachedHazardCount, _mpcCachedNearestHazardDist,
                        _mpcCachedPowerupCount, heldEarly, heldLabelEarly,
                        _mpcCachedHasTargetPowerup, _mpcCachedTargetPowerupPos, _mpcCachedTargetPowerupDist, _mpcCachedTargetPowerupLabel,
                        _mpcCachedTargetPowerupYawDeg, _mpcCachedTargetPowerupPitchDeg,
                        _mpcCachedHasTargetGem, _mpcCachedTargetGemPos, _mpcCachedTargetGemDist,
                        _mpcCachedVisibleGemCount, _mpcCachedTargetStreamCount, _mpcCachedTotalTimeGemsAhead,
                        _mpcCachedTargetGemYawDeg, _mpcCachedTargetGemPitchDeg,
                        mask, trs, dt, false);
                    return;
                }
            }

            // 1. Long-horizon Dreamteck level spline corridor (48 waypoints x 18u = ~864u ahead for 10s MPC!)
            int splineCount = SampleCorridorAhead(player, pos, fwd, 18f, out bool hasSpline);
            Vector3 corridorTarget = pos + fwd * (lookahead * 0.72f);
            Vector3 farCorridorTarget = pos + fwd * lookahead;
            Vector3 splineAnchor = pos;
            Vector3 splineRight = right;
            float lateralOffset = 0f;
            float corridorDist = 0f;
            // Speed-aware altitude cushion: fly comfortably above rocks, stumps, and eating plants at cruise speed
            // (TB sky is 0.90-1.00 open overhead!), and lower smoothly only when slow over open ground/water.
            float minSafeAgl = Mathf.Lerp(6.5f, Mathf.Max(13.5f, _config.ApPreferredAglUnits.Value), Mathf.InverseLerp(22f, 44f, speed));

            if (hasSpline && splineCount >= 2)
            {
                int nearIdx = -1;
                int midIdx = -1;
                int farIdx = -1;
                float nearGoal = Mathf.Clamp(speed * 0.65f, 36f, 56f);
                float midGoal = Mathf.Clamp(speed * 1.25f, 68f, 108f);
                float farGoal = Mathf.Clamp(speed * 2.20f, 128f, 185f);

                for (int i = 0; i < splineCount; i++)
                {
                    Vector3 rel = _splinePoints[i] - pos;
                    float ahead = Vector3.Dot(rel, fwd);
                    float dist = rel.magnitude;
                    if (nearIdx < 0 && ahead >= 16f && dist >= nearGoal) nearIdx = i;
                    if (midIdx < 0 && ahead >= 36f && dist >= midGoal) midIdx = i;
                    if (farIdx < 0 && ahead >= 64f && dist >= farGoal) farIdx = i;
                }
                if (nearIdx < 0) nearIdx = splineCount - 1;
                if (midIdx < 0) midIdx = splineCount - 1;
                if (farIdx < 0) farIdx = splineCount - 1;

                // Smoothly blend near + mid + far curve anticipation
                Vector3 baseTarget = _splinePoints[nearIdx] * 0.35f
                                   + _splinePoints[midIdx] * 0.45f
                                   + _splinePoints[farIdx] * 0.20f;
                farCorridorTarget = _splinePoints[farIdx];

                // Ensure safe terrain clearance underneath target AND at 2 intermediate points
                baseTarget = LiftTargetAboveGround(baseTarget, pos, minSafeAgl, mask, trs);

                // Prevent sudden vertical whip when spline drops steeply off a cliff ahead
                baseTarget.y = Mathf.Clamp(baseTarget.y, pos.y - 16f, pos.y + 20f);

                if (Vector3.Dot((baseTarget - pos).normalized, fwd) < 0.25f)
                    baseTarget = pos + fwd * nearGoal;

                if (!_hasSmoothedCorridorTarget || (baseTarget - _smoothedCorridorTarget).sqrMagnitude > 65f * 65f)
                {
                    _smoothedCorridorTarget = baseTarget;
                    _hasSmoothedCorridorTarget = true;
                }
                else
                {
                    _smoothedCorridorTarget = Vector3.Lerp(_smoothedCorridorTarget, baseTarget, Mathf.Clamp01(dt * 6.0f));
                }

                corridorTarget = _smoothedCorridorTarget;
                splineAnchor = _splinePoints[0];
                Vector3 sFwd = (_splinePoints[Mathf.Min(2, splineCount - 1)] - _splinePoints[0]);
                if (sFwd.sqrMagnitude > 0.1f)
                {
                    sFwd.Normalize();
                    Vector3 sr = Vector3.Cross(up, sFwd);
                    if (sr.sqrMagnitude > 0.001f) splineRight = sr.normalized;
                }
                Vector3 toNearest = pos - splineAnchor;
                lateralOffset = Vector3.Dot(toNearest, splineRight);
                corridorDist = toNearest.magnitude;
            }
            else
            {
                corridorTarget = pos + fwd * (lookahead * 0.72f);
                if (telemetry.HasGroundBelow && telemetry.AglUnits < minSafeAgl)
                    corridorTarget.y += (minSafeAgl - telemetry.AglUnits) * 0.65f;
            }

            Vector3 corridorDir = (corridorTarget - pos);
            if (corridorDir.sqrMagnitude < 0.01f) corridorDir = fwd;
            else corridorDir.Normalize();

            // 2. Scan active damage sources (CarnivorousPlant + DamageArea / DirectionalDamageArea)
            int hazardCount = 0;
            float nearestHazardDist = 999f;
            bool useMpc = _config.ApUseMpcPlanner.Value;
            if (_config.ApAvoidHazards.Value)
                hazardCount = GatherHazardsAhead(pos, fwd, useMpc ? 360f : (lookahead * 1.15f), out nearestHazardDist);

            // 2b. Legacy Curved-Spline Multi-Lane Planner (skipped when 10s MPC rollout is active)
            if (!useMpc && hasSpline && splineCount >= 5)
            {
                Vector3 laneAim;
                if (PlanBestCurvedLane(
                    pos, fwd, lateralOffset, minSafeAgl, speed, speedFrac,
                    hazardCount, mask, trs, out laneAim))
                {
                    laneAim.y = Mathf.Clamp(laneAim.y, pos.y - 14f, pos.y + 18f);
                    if (!_hasSmoothedCorridorTarget || (laneAim - _smoothedCorridorTarget).sqrMagnitude > 75f * 75f)
                    {
                        _smoothedCorridorTarget = laneAim;
                        _hasSmoothedCorridorTarget = true;
                    }
                    else
                    {
                        _smoothedCorridorTarget = Vector3.Lerp(_smoothedCorridorTarget, laneAim, Mathf.Clamp01(dt * 5.2f));
                    }
                    corridorTarget = _smoothedCorridorTarget;
                    corridorDir = corridorTarget - pos;
                    if (corridorDir.sqrMagnitude < 0.01f) corridorDir = fwd;
                    else corridorDir.Normalize();
                }
            }

            // 3. Scan active Powerups (green Will accelerate, Leap, Knowledge)
            Powerup heldPowerup = (_playerPowerups != null) ? _playerPowerups.current : null;
            string heldLabel = heldPowerup != null ? FormatPowerupLabel(heldPowerup.type) : string.Empty;
            if (heldPowerup != _lastHeldPowerup)
            {
                _lastHeldPowerup = heldPowerup;
                _heldPowerupTimer = 0f;
            }
            else if (heldPowerup != null)
            {
                _heldPowerupTimer += dt;
            }

            int powerupCount = 0;
            bool hasTargetPowerup = false;
            Vector3 targetPowerupPos = Vector3.zero;
            float targetPowerupDist = -1f;
            string targetPowerupLabel = string.Empty;
            float targetPowerupYawDeg = 0f;
            float targetPowerupPitchDeg = 0f;
            Vector3 targetPowerupDir = corridorDir;

            if (_config.ApCollectPowerups.Value)
            {
                hasTargetPowerup = GatherPowerupsAhead(
                    pos, fwd, corridorDir, splineAnchor, splineRight, heldPowerup, hazardCount, mask, trs,
                    out powerupCount, out targetPowerupPos, out targetPowerupDist, out targetPowerupLabel);
                if (hasTargetPowerup)
                {
                    targetPowerupDir = (targetPowerupPos - pos).normalized;
                    ProjectAngles(targetPowerupDir, fwd, right, frameUp, out targetPowerupYawDeg, out targetPowerupPitchDeg);
                }
            }

            // 4. Calm, energy-aware yellow Time particle stream tracking
            // Suspend aggressive detours when speed is low (prevents climbing/looping into stalls!)
            Vector3 targetGemPos = Vector3.zero;
            float targetGemDist = -1f;
            int visibleGemCount = 0;
            int targetStreamCount = 0;
            int totalTimeGemsAhead = 0;
            bool hasTargetGem = false;
            Vector3 targetGemDir = corridorDir;
            float targetGemYawDeg = 0f;
            float targetGemPitchDeg = 0f;
            bool lowEnergy = speedFrac < 0.45f;

            if (_config.ApCollectTimeGems.Value && (!lowEnergy || useMpc))
            {
                hasTargetGem = FindBestTimeStreamAim(
                    pos, fwd, corridorDir, splineAnchor, splineRight,
                    speedFrac, timeUrgency, hazardCount, mask, trs,
                    out targetGemPos, out targetGemDist,
                    out visibleGemCount, out targetStreamCount, out totalTimeGemsAhead);

                if (hasTargetGem)
                {
                    targetGemDir = (targetGemPos - pos).normalized;
                    ProjectAngles(targetGemDir, fwd, right, frameUp, out targetGemYawDeg, out targetGemPitchDeg);
                }
            }

            // 4b. 10-second Physics-Simulation MPC Rollout Planner (default!)
            if (_config.ApUseMpcPlanner.Value)
            {
                _mpcCachedHasSpline = hasSpline;
                _mpcCachedSplineCount = splineCount;
                _mpcCachedCorridorTarget = corridorTarget;
                _mpcCachedFarCorridorTarget = farCorridorTarget;
                _mpcCachedLateralOffset = lateralOffset;
                _mpcCachedCorridorDist = corridorDist;
                _mpcCachedCorridorDir = corridorDir;
                _mpcCachedHazardCount = hazardCount;
                _mpcCachedNearestHazardDist = nearestHazardDist;
                _mpcCachedPowerupCount = powerupCount;
                _mpcCachedHasTargetPowerup = hasTargetPowerup;
                _mpcCachedTargetPowerupPos = targetPowerupPos;
                _mpcCachedTargetPowerupDist = targetPowerupDist;
                _mpcCachedTargetPowerupLabel = targetPowerupLabel;
                _mpcCachedTargetPowerupYawDeg = targetPowerupYawDeg;
                _mpcCachedTargetPowerupPitchDeg = targetPowerupPitchDeg;
                _mpcCachedHasTargetGem = hasTargetGem;
                _mpcCachedTargetGemPos = targetGemPos;
                _mpcCachedTargetGemDist = targetGemDist;
                _mpcCachedVisibleGemCount = visibleGemCount;
                _mpcCachedTargetStreamCount = targetStreamCount;
                _mpcCachedTotalTimeGemsAhead = totalTimeGemsAhead;
                _mpcCachedTargetGemYawDeg = targetGemYawDeg;
                _mpcCachedTargetGemPitchDeg = targetGemPitchDeg;

                if (!_mpcHasValidPlan)
                {
                    _mpcTickCounter++;
                    _mpcCommitTimer += dt;
                }

                StepMpcPlanner(
                    player, telemetry, pos, vel, fwd, right, frameUp,
                    speed, maxSpd, speedFrac, lookahead,
                    hasSpline, splineCount, corridorTarget, farCorridorTarget,
                    lateralOffset, corridorDist, corridorDir,
                    hasTimer, remainingTime, timeUrgency, urgentTime,
                    hazardCount, nearestHazardDist,
                    powerupCount, heldPowerup, heldLabel,
                    hasTargetPowerup, targetPowerupPos, targetPowerupDist, targetPowerupLabel,
                    targetPowerupYawDeg, targetPowerupPitchDeg,
                    hasTargetGem, targetGemPos, targetGemDist,
                    visibleGemCount, targetStreamCount, totalTimeGemsAhead,
                    targetGemYawDeg, targetGemPitchDeg,
                    mask, trs, dt, true);
                return;
            }

            // 5. Blend navigation objective smoothly (powerup or time stream vs spline corridor)
            Vector3 navDir = corridorDir;
            bool seekingPowerup = false;
            bool seekingGem = false;

            if (hasTargetPowerup && (!urgentTime || targetPowerupDist < 95f))
            {
                // Converge straight through the green Will+ accelerate orb (aim dead center inside 65u!)
                float pPull = targetPowerupDist < 65f ? 0.98f : Mathf.Lerp(0.65f, 0.96f, Mathf.InverseLerp(155f, 65f, targetPowerupDist));
                navDir = Vector3.Slerp(corridorDir, targetPowerupDir, pPull).normalized;
                seekingPowerup = true;
            }
            else if (hasTargetGem)
            {
                // Calm when time is abundant (0.28), balanced normally (0.48), strong when urgent (0.76)
                float gemPull = Mathf.Lerp(0.28f, 0.76f, timeUrgency);
                if (speedFrac < 0.62f)
                    gemPull *= 0.60f;
                navDir = Vector3.Slerp(corridorDir, targetGemDir, gemPull).normalized;
                seekingGem = true;
            }

            float corridorYawDeg, corridorPitchDeg;
            ProjectAngles(corridorDir, fwd, right, frameUp, out corridorYawDeg, out corridorPitchDeg);

            // 6. Build 7x5 candidate ray lattice centered along flight vector blended toward navDir
            Vector3 latticeBaseDir = Vector3.Slerp(fwd, navDir, 0.30f).normalized;
            Vector3 lRight = Vector3.Cross(up, latticeBaseDir);
            if (lRight.sqrMagnitude < 0.0001f) lRight = right;
            else lRight.Normalize();
            Vector3 lUp = Vector3.Cross(latticeBaseDir, lRight).normalized;

            float yawSpan = 46f;
            float pitchMin = -18f;
            float pitchMax = 24f;

            float centerDist;
            float centerClearance = EvaluateLattice(
                pos, latticeBaseDir, lRight, lUp, lookahead, probeRadius,
                yawSpan, pitchMin, pitchMax, mask, trs, hazardCount, false, out centerDist);

            // Check true flight-vector (velocity) obstacle distance using a wider tunnel sweep (catches narrow tree trunks
            // that slip between angular lattice rays!) AND a tight short-range emergency probe.
            float curAgl = telemetry.HasGroundBelow ? telemetry.AglUnits : 99f;
            float tunnelDist = Mathf.Clamp(speed * 1.15f, 45f, lookahead * 0.90f);
            float fwdObsDist;
            bool fwdObsHit = FindClosestValidHit(
                pos + fwd * 0.5f, fwd, tunnelDist, 2.05f, mask, trs, out fwdObsDist);
            float effectiveCenterDist = fwdObsHit ? (fwdObsDist + 0.5f) : lookahead;

            float closeHitDist;
            bool closeBlocked = FindClosestValidHit(
                pos + fwd * 0.35f, fwd, 20f, 1.15f, mask, trs, out closeHitDist);
            if (closeBlocked && (closeHitDist + 0.35f) < effectiveCenterDist)
                effectiveCenterDist = closeHitDist + 0.35f;

            // Gentle proactive side-step cue when a narrow trunk is inside our 45-80u forward flight tunnel
            bool tunnelThreat = fwdObsHit && (fwdObsDist < tunnelDist * 0.85f);

            float centerTti = (speed > 2f) ? (effectiveCenterDist / speed) : 99f;
            float predictedAglIn070 = curAgl + vel.y * 0.70f;
            bool diveDanger = hasGroundDangerCheck(telemetry, vel.y, predictedAglIn070);
            // Only enter violent Escape mode for genuine close-range threats — avoids wasting speed or overriding the clear curved lane!
            bool rawEmergency = (centerTti < 0.58f) || diveDanger || (closeBlocked && closeHitDist < 14f);
            if (rawEmergency)
            {
                _escapeHoldTimer = 0.16f;
            }
            else if (_escapeHoldTimer > 0f)
            {
                _escapeHoldTimer -= dt;
                if (_escapeHoldTimer <= 0f)
                    _escapeSideSign = 0;
            }
            bool emergencyMode = rawEmergency || (_escapeHoldTimer > 0f);
            if (emergencyMode)
            {
                // Keep full lookahead so clear canyon exits score properly; widen horizontal dodge to +/-64 deg
                float dummyDist;
                EvaluateLattice(
                    pos, latticeBaseDir, lRight, lUp, lookahead, Mathf.Max(probeRadius, 1.25f),
                    64f, -12f, diveDanger ? 30f : 22f, mask, trs, hazardCount, true, out dummyDist);
            }

            // 7. VFH-style neighbor clearance smoothing
            bool useBlur = _config.ApPreferWideGaps.Value;
            for (int r = 0; r < GridRows; r++)
            {
                for (int c = 0; c < GridCols; c++)
                {
                    int idx = r * GridCols + c;
                    if (!useBlur)
                    {
                        _rays[idx].SmoothClearance = _rays[idx].RawClearance;
                        continue;
                    }
                    float sum = 0f;
                    float wsum = 0f;
                    for (int dr = -1; dr <= 1; dr++)
                    {
                        int nr = r + dr;
                        if (nr < 0 || nr >= GridRows) continue;
                        for (int dc = -1; dc <= 1; dc++)
                        {
                            int nc = c + dc;
                            if (nc < 0 || nc >= GridCols) continue;
                            float w = (dr == 0 && dc == 0) ? 2.4f : ((dr == 0 || dc == 0) ? 1.0f : 0.55f);
                            sum += _rays[nr * GridCols + nc].RawClearance * w;
                            wsum += w;
                        }
                    }
                    float blurred = sum / wsum;
                    _rays[idx].SmoothClearance = Mathf.Min(blurred, _rays[idx].RawClearance * 1.15f + 0.08f);
                }
            }

            // 8. Score every candidate direction (obstacles + hazards + corridor + calm gem/powerup + energy)
            float wObs = _config.ApObstacleWeight.Value;
            float wCor = _config.ApCorridorWeight.Value;
            float wGem = seekingGem ? (_config.ApTimeGemWeight.Value * Mathf.Lerp(0.45f, 1.55f, timeUrgency)) : 0f;
            // Only skip the powerup LOS if a solid wall sits well in front of the orb (don't reject orbs near hills/crests!)
            float wPwr = seekingPowerup ? 5.2f : 0f;
            float wSmooth = _config.ApSmoothnessWeight.Value;
            float prefAgl = minSafeAgl;

            // Compute top/bottom/side row clearances so we float over rocks, stay under canopies, and NEVER get shoved into canyon walls!
            float topRowClr = 0f;
            float botRowClr = 0f;
            float leftEdgeClr = 0f;
            float rightEdgeClr = 0f;
            for (int c = 0; c < GridCols; c++)
            {
                topRowClr += _rays[c].RawClearance;
                botRowClr += _rays[(GridRows - 1) * GridCols + c].RawClearance;
            }
            topRowClr /= GridCols;
            botRowClr /= GridCols;
            for (int r = 0; r < GridRows; r++)
            {
                leftEdgeClr += _rays[r * GridCols].RawClearance;
                rightEdgeClr += _rays[r * GridCols + (GridCols - 1)].RawClearance;
            }
            leftEdgeClr /= GridRows;
            rightEdgeClr /= GridRows;

            int bestIdx = (GridRows / 2) * GridCols + (GridCols / 2);
            float bestScore = -99999f;

            for (int i = 0; i < TotalRays; i++)
            {
                PlannerRaySample s = _rays[i];
                s.IsBest = false;

                float rawC = s.RawClearance;
                float smC = s.SmoothClearance;
                float obsTerm = smC * wObs;
                if (rawC < 0.36f)
                    obsTerm -= (0.36f - rawC) * wObs * 4.2f;
                if (rawC < 0.18f)
                    obsTerm -= 14f;

                // Strong centering pull when pushed far off the spline (even in Escape, prefer turning BACK into the canyon!)
                float latUrg = Mathf.Clamp01((Mathf.Abs(lateralOffset) - 20f) / 26f);
                float corAlign = 0.5f * (Vector3.Dot(s.Direction, corridorDir) + 1f);
                float corMult = emergencyMode ? (0.85f + latUrg * 1.4f) : 1.0f;
                float corTerm = corAlign * (wCor + latUrg * 3.8f) * corMult;

                // Penalize heading straight into a narrow trunk spotted in the wide forward tunnel sweep
                if (tunnelThreat)
                {
                    float tunnelAlign = Vector3.Dot(s.Direction, fwd);
                    if (tunnelAlign > 0.94f)
                        obsTerm -= Mathf.InverseLerp(0.94f, 1.0f, tunnelAlign) * 6.5f;
                }

                float itemTerm = 0f;
                if (seekingGem)
                    itemTerm += 0.5f * (Vector3.Dot(s.Direction, targetGemDir) + 1f) * wGem * (emergencyMode ? 0.25f : 1.0f);
                if (seekingPowerup)
                    itemTerm += 0.5f * (Vector3.Dot(s.Direction, targetPowerupDir) + 1f) * wPwr * (emergencyMode ? 0.25f : 1.0f);

                // Floor & rock/trunk-top cushion term
                // When scooping a clear in-corridor powerup (WILL+ sits ~3-6u AGL!), allow descending gently to grab it!
                float altTerm = 0f;
                float lowFloor = seekingPowerup ? 3.5f : ((seekingGem || speed < 30f) ? Mathf.Min(prefAgl, 4.5f) : prefAgl);
                if (curAgl < lowFloor)
                {
                    float lowFrac = Mathf.Clamp01((lowFloor - curAgl) / Mathf.Max(1f, lowFloor));
                    float climbScale = Mathf.Lerp(0.55f, 1.45f, Mathf.InverseLerp(18f, 40f, speed));
                    if (s.Direction.y < 0.0f)
                        altTerm -= lowFrac * (0.04f - s.Direction.y) * 5.2f;
                    else
                        altTerm += lowFrac * Mathf.Min(s.Direction.y, 0.20f) * climbScale;
                }
                else if (!seekingGem && curAgl > prefAgl * 2.4f && s.Direction.y > 0.12f)
                {
                    altTerm -= (s.Direction.y - 0.12f) * 1.35f;
                }

                // Prefer going gently UP/AROUND rather than dipping into treetops when dodging a hazard
                if (s.HazardPenalty <= 0.1f && botRowClr < 0.55f && topRowClr > 0.70f && nearestHazardDist < 75f && s.Row <= 1)
                {
                    altTerm += 0.55f;
                }

                // Forward-bottom repulsion: when terrain/rocks/trunks are close underneath while sky is open, lift gently over!
                if (botRowClr < 0.42f && topRowClr > 0.65f)
                {
                    float botUrg = Mathf.Clamp01((0.42f - botRowClr) / 0.30f);
                    if (s.Row >= GridRows - 2)
                        altTerm -= botUrg * 1.45f;
                    else if (s.Row <= 1 && (emergencyMode || botRowClr < 0.30f))
                        altTerm += botUrg * 0.90f;
                }

                // Energy conservation: discourage steep climbs when slow, EXCEPT when low or blocked underneath
                if (speedFrac < 0.64f && curAgl > 10.5f && botRowClr > 0.38f && !emergencyMode)
                {
                    float energyNeed = (0.64f - speedFrac) * 4.5f;
                    altTerm += Mathf.Clamp(-s.Direction.y, -0.35f, 0.35f) * energyNeed;
                }

                // Hard canyon-wall guard ONLY when it won't push us FURTHER outside the spline curve!
                // (On a right bend while at lat=-45, col 5-6 rays hit the inside corner; don't push back LEFT into -57!)
                bool allowLeftGuard = lateralOffset >= -18f;
                bool allowRightGuard = lateralOffset <= 18f;
                if (allowLeftGuard && leftEdgeClr < 0.28f && s.Col <= 1)
                    obsTerm -= (0.28f - leftEdgeClr) * 16f;
                if (allowRightGuard && rightEdgeClr < 0.28f && s.Col >= GridCols - 2)
                    obsTerm -= (0.28f - rightEdgeClr) * 16f;

                // Energy-saving maneuver penalties: hard yaw & unnecessary climbs bleed massive drag/speed in Lifeslide!
                float turnDragPenalty = Mathf.Abs(s.YawDeg) * 0.022f;
                float climbDragPenalty = (s.PitchDeg > 0f ? s.PitchDeg * 0.036f : Mathf.Abs(s.PitchDeg) * 0.014f);
                if (speedFrac < 0.82f && s.Direction.y > 0.05f && curAgl > 6.5f)
                    climbDragPenalty += (s.Direction.y - 0.05f) * (0.82f - speedFrac) * 4.5f;
                // When ALREADY flying fast (>= 52 u/s), penalize steep dives (> -10 deg) so we never lawn-dart into trees/floors!
                if (speed >= 52f && s.Direction.y < -0.17f)
                    climbDragPenalty += (-0.17f - s.Direction.y) * 9.5f;
                // When dodging a hazard with open side air, avoid zooming up +24 deg and stalling!
                if (nearestHazardDist < 70f && curAgl > 14f && s.Row == 0)
                    climbDragPenalty += 1.6f;

                float pitchPenalty = turnDragPenalty + climbDragPenalty;
                float smoothTerm = _hasSmoothedDir
                    ? 0.5f * (Vector3.Dot(s.Direction, _smoothedDesiredDir) + 1f) * Mathf.Max(wSmooth, 1.15f) * (emergencyMode ? 2.2f : 1.0f)
                    : 0f;

                // Prevent side-to-side flipping during emergency obstacle dodge
                float sideCommit = 0f;
                if (emergencyMode && _escapeSideSign != 0 && Mathf.Abs(s.YawDeg) > 10f)
                {
                    sideCommit = (Mathf.Sign(s.YawDeg) == _escapeSideSign) ? 1.1f : -0.65f;
                }

                // Cap soft distant hazard penalty so canyon walls always win,
                // EXCEPT keep close CarnivorousPlants (< 38u) strongly avoided so we never fly into a plant mouth!
                float hazCap = (nearestHazardDist < 38f && leftEdgeClr > 0.16f && rightEdgeClr > 0.16f) ? 24f : 10f;
                float effHazPen = Mathf.Min(s.HazardPenalty, hazCap);
                float total = obsTerm + corTerm + itemTerm + altTerm + smoothTerm + sideCommit - pitchPenalty - effHazPen;
                s.TotalScore = total;
                _rays[i] = s;

                if (total > bestScore)
                {
                    bestScore = total;
                    bestIdx = i;
                }
            }

            _rays[bestIdx].IsBest = true;
            PlannerRaySample bestRay = _rays[bestIdx];
            if (emergencyMode && Mathf.Abs(bestRay.YawDeg) > 12f)
                _escapeSideSign = bestRay.YawDeg > 0f ? 1 : -1;
            Vector3 desiredDir = bestRay.Direction;

            // Check if straight path toward navDir is free of BOTH terrain obstacles AND nearby hazard bubbles
            float navSegLen = Mathf.Min(lookahead * 0.65f, 75f);
            float navHazPenalty = DoesSegmentHitHazard(pos, pos + navDir * navSegLen, hazardCount);
            bool navHitsHazard = navHazPenalty > 2.5f && nearestHazardDist < 85f;
            bool avoidingHazard = (bestRay.HazardPenalty > 0.5f && nearestHazardDist < 85f) || navHitsHazard;

            // When actively tracking a reachable green Will+ powerup in clear air, steer straight through the orb!
            if (seekingPowerup && !emergencyMode && !diveDanger && centerClearance >= 0.42f && (!closeBlocked || closeHitDist >= 18f))
            {
                desiredDir = Vector3.Slerp(desiredDir, targetPowerupDir, 0.92f).normalized;
            }
            // When the curved-spline multi-lane planner found a verified obstacle-free ribbon AND our immediate
            // forward tunnel is clear, trust it directly (smooth, energy-efficient canyon carving!).
            // If an obstacle juts into our forward tunnel, blend with the reactive 7x5 lattice so we never clip rocks!
            else if (_hasBestLane && _bestLaneClearance >= 0.75f && !emergencyMode && !diveDanger && !tunnelThreat && centerClearance >= 0.68f && (!closeBlocked || closeHitDist >= 20f))
            {
                Vector3 laneFollow = (seekingPowerup || seekingGem) ? navDir : corridorDir;
                desiredDir = Vector3.Slerp(desiredDir, laneFollow, 0.85f).normalized;
            }
            else if (_hasBestLane && _bestLaneClearance >= 0.70f && !emergencyMode && !diveDanger)
            {
                Vector3 laneFollow = (seekingPowerup || seekingGem) ? navDir : corridorDir;
                desiredDir = Vector3.Slerp(desiredDir, laneFollow, 0.45f).normalized;
            }
            // Otherwise do NOT bypass the lattice straight toward navDir if a narrow tree trunk sits in our forward tunnel!
            else
            {
                float minBypassDot = Mathf.Abs(lateralOffset) > 28f ? 0.45f : 0.78f;
                if (!emergencyMode && !tunnelThreat && !navHitsHazard && centerTti > 1.35f && bestRay.RawClearance >= 0.65f && Vector3.Dot(navDir, fwd) > minBypassDot)
                {
                    float navProbeDist = Mathf.Clamp(
                        seekingPowerup ? (targetPowerupDist - 2f) : (seekingGem ? (targetGemDist - 2f) : (lookahead * 0.68f)),
                        10f, lookahead * 0.75f);
                    float navHitDist;
                    if (!FindClosestValidHit(pos + navDir * 1.8f, navDir, navProbeDist, 0.85f, mask, trs, out navHitDist))
                    {
                        float blend = (seekingPowerup || seekingGem) ? 0.72f : 0.76f;
                        desiredDir = Vector3.Slerp(desiredDir, navDir, blend).normalized;
                    }
                }
            }

            // 9. Autopilot state label
            AutopilotState apState = AutopilotState.Navigate;
            if (emergencyMode)
                apState = AutopilotState.Escape;
            else if (navHitsHazard && hazardCount > 0)
                apState = AutopilotState.AvoidHazard;
            else if (bestRay.RawClearance < 0.48f || centerClearance < 0.55f)
                apState = AutopilotState.Avoid;
            else if (seekingPowerup)
                apState = AutopilotState.SeekPowerup;
            else if (seekingGem)
                apState = AutopilotState.SeekTime;

            if (_config.ApStallRecovery.Value && phys.stallCoef >= 0.30f && curAgl > 5.5f && centerClearance > 0.48f)
            {
                apState = AutopilotState.StallRecovery;
                desiredDir = (desiredDir + Vector3.down * Mathf.Clamp(phys.stallCoef * 0.45f, 0.14f, 0.38f)).normalized;
            }

            // Smooth desired direction
            if (!_hasSmoothedDir)
            {
                _smoothedDesiredDir = desiredDir;
                _hasSmoothedDir = true;
            }
            else
            {
                float blendRate = (emergencyMode && centerClearance < 0.32f) ? 22.0f
                    : (emergencyMode ? 12.0f
                    : (seekingPowerup && targetPowerupDist < 95f ? 11.5f
                    : ((apState == AutopilotState.AvoidHazard || centerClearance < 0.62f || botRowClr < 0.30f) ? 9.5f : 4.2f)));
                _smoothedDesiredDir = Vector3.Slerp(_smoothedDesiredDir, desiredDir, Mathf.Clamp01(dt * blendRate)).normalized;
            }

            // 10. Body-frame PD attitude controller (controls the NOSE directly — avoids deep-stall sign inversion!)
            // Note: trs.InverseTransformDirection(trs.forward) is (0,0,1), so tgtYaw/tgtPitchDown are the exact
            // nose rotations needed to point at _smoothedDesiredDir.
            // (Previously using DeltaAngle(velPitchDown, tgtPitchDown) inverted sign at high angle-of-attack,
            // pulling the nose to +29 deg UP while sinking and trapping the plane at 8-11 u/s!)
            Vector3 localTarget = trs.InverseTransformDirection(_smoothedDesiredDir);
            float yawErr = Mathf.Atan2(localTarget.x, Mathf.Max(0.05f, localTarget.z)) * Mathf.Rad2Deg;
            float pitchDownErr = -Mathf.Atan2(localTarget.y, Mathf.Max(0.05f, Mathf.Sqrt(localTarget.x * localTarget.x + localTarget.z * localTarget.z))) * Mathf.Rad2Deg;

            // Gentle glide-slope & energy management based on REAL nose pitch (world pitch) and airspeed:
            // In Lifeslide, a paper plane gains airspeed by pitching nose-down; pitching up drains speed fast.
            float nosePitchUpDeg = Mathf.Asin(Mathf.Clamp(trs.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            float desiredWorldPitchUp = Mathf.Asin(Mathf.Clamp(_smoothedDesiredDir.y, -1f, 1f)) * Mathf.Rad2Deg;

            // When airspeed drops below cruise AND path forward/below is CLEAR, enforce a gentle speed-building glide!
            // Never override obstacle avoidance when walls, cliffs, or low terrain are ahead!
            bool recoveringEnergy = false;
            bool clearToDive = curAgl > 10.5f && !diveDanger && !emergencyMode && centerClearance > 0.55f && botRowClr > 0.36f;
            if (speed < 34f && clearToDive)
            {
                float maxAllowedPitchUp = Mathf.Lerp(-10f, 6f, Mathf.InverseLerp(15f, 34f, speed));
                if (desiredWorldPitchUp > maxAllowedPitchUp)
                {
                    recoveringEnergy = true;
                    float targetDiveErr = nosePitchUpDeg - maxAllowedPitchUp; // positive => pitch nose DOWN
                    pitchDownErr = Mathf.Max(pitchDownErr, targetDiveErr);
                }
            }
            // During cruise, gently bias nose slightly below horizon ONLY when high and completely clear underneath
            else if (speed < 50f && curAgl > 22f && botRowClr > 0.48f && centerClearance > 0.65f && !emergencyMode && !seekingGem && !seekingPowerup && desiredWorldPitchUp > -3f)
            {
                float cruiseBias = Mathf.InverseLerp(50f, 34f, speed) * 3.0f;
                pitchDownErr += cruiseBias;
            }

            // Hard safety: cap upward nose pitch when airspeed is low so the plane never stalls into water/ground!
            // Skip the cap whenever terrain is close below OR an eating plant is right ahead (clear it overhead!).
            bool closingOnGround = (curAgl < 12.0f && vel.y < -12.0f) || botRowClr < 0.25f || (nearestHazardDist < 42f && curAgl < 9.5f);
            if (speed < 40f && curAgl > 3.2f && !diveDanger && !closingOnGround && centerClearance > 0.42f)
            {
                float maxSafePitchUp = Mathf.Lerp(-2f, 10f, Mathf.InverseLerp(18f, 40f, speed));
                if (nosePitchUpDeg > maxSafePitchUp)
                    pitchDownErr = Mathf.Max(pitchDownErr, (nosePitchUpDeg - maxSafePitchUp) * 1.25f);
                else if (desiredWorldPitchUp > maxSafePitchUp)
                    pitchDownErr = Mathf.Max(pitchDownErr, nosePitchUpDeg - maxSafePitchUp);
            }
            else if (nosePitchUpDeg > 16f && speed < 48f && clearToDive)
            {
                pitchDownErr = Mathf.Max(pitchDownErr, (nosePitchUpDeg - 12f) * 1.15f);
            }

            // Do NOT let the high-speed dive limiter block descending slightly to scoop a clear WILL+ orb!
            if (speed >= 50f && nosePitchUpDeg < -11.5f && !seekingGem && !seekingPowerup && topRowClr > 0.45f)
            {
                pitchDownErr = Mathf.Min(pitchDownErr, (nosePitchUpDeg - (-9.0f)) * 1.15f);
            }

            float rawDYaw = Mathf.Clamp((yawErr - _prevYawErr) / dt, -90f, 90f);
            float rawDPitch = Mathf.Clamp((pitchDownErr - _prevPitchErr) / dt, -90f, 90f);
            _prevYawErr = yawErr;
            _prevPitchErr = pitchDownErr;
            _filtDYaw = Mathf.Lerp(_filtDYaw, rawDYaw, Mathf.Clamp01(dt * 8.0f));
            _filtDPitch = Mathf.Lerp(_filtDPitch, rawDPitch, Mathf.Clamp01(dt * 8.0f));

            // Keep D term small (<= 0.008 effective) because Lifeslide steerInput is an ANGULAR VELOCITY command,
            // not torque! Large Kd causes severe counter-steering when closing on a target or dodging a wall.
            float kdYaw = Mathf.Min(_config.ApKdYaw.Value, 0.008f);
            float kdPitch = Mathf.Min(_config.ApKdPitch.Value, 0.008f);
            float steerX = _config.ApKpYaw.Value * yawErr + kdYaw * _filtDYaw;
            float steerY = _config.ApKpPitch.Value * pitchDownErr + kdPitch * _filtDPitch;

            // Prevent unnecessary steep climbs at medium-low speed
            if (recoveringEnergy && steerY < 0.08f && curAgl > 7.5f)
                steerY = Mathf.Max(steerY, 0.22f);
            else if (speedFrac < 0.52f && curAgl > 6.5f && steerY < 0f && !emergencyMode && !diveDanger)
                steerY *= 0.15f;

            // Proportional protective pull-out flare when genuinely diving toward terrain (avoids slamming full nose-up on normal slopes!)
            if (diveDanger)
            {
                float urg = Mathf.Clamp01(Mathf.InverseLerp(8.5f, 3.0f, curAgl));
                float minPullUp = Mathf.Lerp(-0.42f, -0.82f, urg);
                steerY = Mathf.Min(steerY * 1.25f, minPullUp);
            }
            else if (curAgl < 8.5f && vel.y < -10f)
            {
                if (steerY < 0f) steerY *= 1.30f;
                else steerY *= 0.25f;
            }
            if (curAgl < 4.2f && vel.y < -2f && steerY > -0.22f)
            {
                steerY = -0.35f;
            }

            // Early boulder/wall anticipation: only near centerline where straight rays don't misread an inside curve corner!
            float sideAsym = leftEdgeClr - rightEdgeClr;
            if (centerClearance < 0.60f && Mathf.Abs(sideAsym) > 0.22f && Mathf.Abs(lateralOffset) < 20f && !emergencyMode)
            {
                float asymPush = Mathf.Clamp(-sideAsym * 0.90f, -0.52f, 0.52f);
                if (Mathf.Sign(asymPush) == Mathf.Sign(steerX) || Mathf.Abs(steerX) < 0.25f)
                    steerX += asymPush;
            }

            // Hard side-wall pushback if a canyon cliff is within ~16% of lookahead (never push further off-corridor!)
            if (leftEdgeClr < 0.16f && rightEdgeClr > 0.32f && lateralOffset > -20f && steerX < 0.35f)
                steerX = Mathf.Max(steerX, 0.55f);
            else if (rightEdgeClr < 0.16f && leftEdgeClr > 0.32f && lateralOffset < 20f && steerX > -0.35f)
                steerX = Mathf.Min(steerX, -0.55f);

            // Keep Navigate super smooth & energy-efficient, but give Avoid/AvoidHazard/Escape full crisp turn authority
            // so rocks/walls spotted at 50-60u (0.8s away at 68 u/s) are cleared decisively instead of clipped!
            bool tightAhead = (centerClearance < 0.66f) || (leftEdgeClr < 0.42f) || (rightEdgeClr < 0.42f) || tunnelThreat;
            // Slightly damp lateral steering when smoothly merged near the canyon centerline (prevents overshooting into outer walls!)
            if (Mathf.Abs(lateralOffset) < 24f && Mathf.Abs(yawErr) < 25f && !tightAhead && !emergencyMode)
            {
                Vector3 splineFwd = (splineCount >= 4) ? (_splinePoints[3] - _splinePoints[0]).normalized : fwd;
                if (Vector3.Dot(fwd, splineFwd) < 0.94f && Mathf.Abs(yawErr) < 18f)
                    steerX *= 0.85f;
            }
            if (tightAhead && Mathf.Abs(yawErr) > 8f)
                steerX = Mathf.Clamp(steerX * 1.45f, -1.0f, 1.0f);
            float maxSteerYaw = (emergencyMode || tightAhead || apState == AutopilotState.Avoid || apState == AutopilotState.AvoidHazard || seekingPowerup)
                ? (emergencyMode ? 1.0f : (seekingPowerup ? 0.88f : 0.96f))
                : 0.48f;
            float maxSteerDown = emergencyMode ? 0.85f : (seekingPowerup && !diveDanger ? 0.85f : 0.50f);
            float maxSteerUp = (emergencyMode || botRowClr < 0.30f || (curAgl < 10f && vel.y < -6f)) ? 0.92f : (seekingPowerup ? 0.80f : 0.62f);
            Vector2 targetCmd = new Vector2(
                Mathf.Clamp(steerX, -maxSteerYaw, maxSteerYaw),
                Mathf.Clamp(steerY, -maxSteerUp, maxSteerDown));
            float cmdRate = (emergencyMode && centerClearance < 0.32f) ? 22.0f
                : ((emergencyMode || tightAhead || botRowClr < 0.28f || (seekingPowerup && targetPowerupDist < 85f)) ? 10.5f : (apState == AutopilotState.AvoidHazard ? 8.5f : 4.5f));
            _smoothedCommand = Vector2.Lerp(_lastCommand, targetCmd, Mathf.Clamp01(dt * cmdRate));
            _lastCommand = _smoothedCommand;

            // 11. Automatically activate held powerups when tactically smart
            if (_config.AutopilotEnabled.Value && _config.ApAutoUsePowerups.Value && _playerPowerups != null && heldPowerup != null && !heldPowerup.powerupUsed)
            {
                MaybeUsePowerup(heldPowerup, yawErr, centerClearance, curAgl, speedFrac, vel.y, remainingTime, hasTimer, emergencyMode, navHitsHazard);
            }

            // 12. Predicted smooth path arc for visualization
            float arcLen = Mathf.Min(lookahead * 0.78f, Mathf.Max(22f, bestRay.HitDistance * 0.90f));
            for (int i = 0; i < PathArcPoints; i++)
            {
                float t = i / (float)(PathArcPoints - 1);
                Vector3 tangent = Vector3.Slerp(fwd, _smoothedDesiredDir, Mathf.SmoothStep(0f, 1f, t)).normalized;
                if (i == 0)
                    _pathArc[i] = pos;
                else
                    _pathArc[i] = _pathArc[i - 1] + tangent * (arcLen / (PathArcPoints - 1));
            }

            if (!_config.AutopilotEnabled.Value)
                apState = AutopilotState.Off;

            Plan = new AutopilotPlan
            {
                Valid = true,
                Engaged = _config.AutopilotEnabled.Value,
                State = apState,
                PlanePos = pos,
                PlaneForward = fwd,
                PlaneRight = right,
                PlaneUp = frameUp,
                Velocity = vel,
                Speed = speed,
                LookaheadDist = lookahead,
                SplinePoints = _splinePoints,
                SplineCount = splineCount,
                HasSpline = hasSpline,
                CorridorTarget = corridorTarget,
                FarCorridorTarget = farCorridorTarget,
                HasBestLane = _hasBestLane,
                BestLaneKnots = _bestLaneKnots,
                BestLaneKnotCount = _bestLaneKnotCount,
                LateralOffset = lateralOffset,
                CorridorTargetYawDeg = corridorYawDeg,
                CorridorTargetPitchDeg = corridorPitchDeg,
                HasTimeController = hasTimer,
                RemainingTime = remainingTime,
                TimeUrgency = timeUrgency,
                HasTargetGem = seekingGem,
                TargetGemPos = targetGemPos,
                TargetGemDist = targetGemDist,
                TargetGemYawDeg = targetGemYawDeg,
                TargetGemPitchDeg = targetGemPitchDeg,
                UrgentTime = urgentTime,
                VisibleGems = _visibleGems,
                VisibleGemCount = visibleGemCount,
                TargetStreamPoints = _targetStreamPoints,
                TargetStreamCount = targetStreamCount,
                TotalTimeGemsAhead = totalTimeGemsAhead,
                TimeGemsCollected = _timeGemsCollected,
                Hazards = _hazards,
                HazardCount = hazardCount,
                NearestHazardDist = nearestHazardDist,
                AvoidingHazard = avoidingHazard,
                Powerups = _powerups,
                PowerupCount = powerupCount,
                HasTargetPowerup = seekingPowerup,
                TargetPowerupPos = targetPowerupPos,
                TargetPowerupDist = targetPowerupDist,
                TargetPowerupLabel = targetPowerupLabel,
                TargetPowerupYawDeg = targetPowerupYawDeg,
                TargetPowerupPitchDeg = targetPowerupPitchDeg,
                HeldPowerupLabel = heldLabel,
                PowerupsUsed = _powerupsUsed,
                Hoops = _simHoopPos,
                HoopCount = _simHoopCount,
                Rays = _rays,
                RayCount = TotalRays,
                BestIndex = bestIdx,
                BestCol = bestRay.Col,
                BestRow = bestRay.Row,
                DesiredDir = desiredDir,
                SmoothedDir = _smoothedDesiredDir,
                PathArc = _pathArc,
                PathArcCount = PathArcPoints,
                YawErrorDeg = yawErr,
                PitchErrorDeg = -pitchDownErr,
                CommandSteer = _smoothedCommand,
                BestClearance = bestRay.RawClearance,
                CenterClearance = centerClearance,
                BestScore = bestScore,
                AgUnits = curAgl,
                StallCoef = phys.stallCoef,
                CorridorDist = corridorDist
            };
        }

        private void MaybeUsePowerup(
            Powerup held,
            float yawErr,
            float centerClearance,
            float agl,
            float speedFrac,
            float velY,
            float remainingTime,
            bool hasTimer,
            bool emergencyMode,
            bool hazardAhead)
        {
            bool shouldUse = false;
            switch (held.type)
            {
                case Powerup.PowerupType.Will:
                    // Green accelerate item: fire IMMEDIATELY when slow (instant stall rescue!) or promptly when clear.
                    if (speedFrac < 0.72f || (centerClearance >= 0.25f && (!emergencyMode || _heldPowerupTimer >= 0.2f)))
                        shouldUse = true;
                    break;
                    case Powerup.PowerupType.Leap:
                    // Upward leap: fire when low & descending, blocked ahead, slow, or held > 3.5s
                    if ((agl < 6.5f && velY < -3f) || emergencyMode || speedFrac < 0.50f || hazardAhead || _heldPowerupTimer >= 3.5f)
                        shouldUse = true;
                    break;
                case Powerup.PowerupType.Knowledge:
                    // Fire Knowledge IMMEDIATELY when a locked non-automatic Unlockable gate is inside unlockRange!
                    // (Never waste it early out of range — Pain_gate requires firing Knowledge on approach!)
                    if (Unlockable.instances != null)
                    {
                        Vector3 pPos = _playerPowerups != null ? _playerPowerups.transform.position : Vector3.zero;
                        for (int ui = 0; ui < Unlockable.instances.Count; ui++)
                        {
                            Unlockable ul = Unlockable.instances[ui];
                            if (ul == null || ul.isAutomatic || ul.unlocked) continue;
                            float d = Vector3.Distance(pPos, ul.transform.position);
                            if (d <= ul.unlockRange * 0.97f)
                            {
                                shouldUse = true;
                                break;
                            }
                        }
                    }
                    break;
            }

            if (shouldUse && MiPlayerPowerupsUse != null)
            {
                try
                {
                    MiPlayerPowerupsUse.Invoke(_playerPowerups, null);
                    _powerupsUsed++;
                    _heldPowerupTimer = 0f;
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning("[LifeslideGPWS] Powerup Use() failed: " + ex.Message);
                }
            }
        }

        private Vector3 LiftTargetAboveGround(Vector3 target, Vector3 planePos, float minSafeAgl, int mask, Transform ignoreRoot)
        {
            float d;
            if (FindClosestValidHit(target + Vector3.up * 12f, Vector3.down, 140f, 0f, mask, ignoreRoot, out d))
            {
                float groundY = (target.y + 12f) - d;
                float minY = groundY + minSafeAgl;
                if (target.y < minY)
                    target.y = Mathf.Lerp(target.y, minY, 0.85f);
            }

            // Check two intermediate points (35% and 70%) with capped lift so a single tall tree doesn't spike target.y
            float totalLift = 0f;
            for (int k = 1; k <= 2; k++)
            {
                float frac = (k == 1) ? 0.35f : 0.70f;
                Vector3 mp = Vector3.Lerp(planePos, target, frac);
                if (FindClosestValidHit(mp + Vector3.up * 12f, Vector3.down, 140f, 0f, mask, ignoreRoot, out d))
                {
                    float mgY = (mp.y + 12f) - d;
                    float mMinY = mgY + minSafeAgl;
                    if (mp.y < mMinY)
                    {
                        float add = Mathf.Clamp((mMinY - mp.y) * (0.70f / frac), 0f, 14f - totalLift);
                        target.y += add;
                        totalLift += add;
                    }
                }
            }
            return target;
        }

        private int GatherHazardsAhead(Vector3 planePos, Vector3 fwd, float maxDist, out float nearestDist)
        {
            int count = 0;
            nearestDist = 999f;
            float margin = Mathf.Clamp(_config.ApHazardMargin.Value, 2.5f, 16f);

            // 1. CarnivorousPlant (eating plant in Fighting!)
            for (int i = 0; i < _cachedPlants.Length && count < MaxHazards; i++)
            {
                CarnivorousPlant plant = _cachedPlants[i];
                if (plant == null || !plant.isActiveAndEnabled) continue;
                Transform pt = plant.plantTransform != null ? plant.plantTransform : plant.transform;
                // Center hazard bubble around the biting head (+4u above ground root) with generous radius
                Vector3 center = pt.position + Vector3.up * 4.0f;
                float radius = 10.5f + margin;
                Collider col = plant.GetComponentInChildren<Collider>();
                if (col != null)
                {
                    center = Vector3.Lerp(center, col.bounds.center + Vector3.up * 1.5f, 0.70f);
                    radius = Mathf.Max(radius, col.bounds.extents.magnitude * 0.90f + margin);
                }

                Vector3 toH = center - planePos;
                float dist = toH.magnitude;
                if (dist > maxDist + radius || dist < 0.5f) continue;
                if (Vector3.Dot(toH / dist, fwd) < -0.15f) continue;

                nearestDist = Mathf.Min(nearestDist, dist);
                _hazards[count++] = new HazardInfo
                {
                    Center = center,
                    Radius = radius,
                    Distance = dist,
                    IsPlant = true,
                    Label = "PLANT"
                };
            }

            // 2. DamageArea / DirectionalDamageArea
            for (int i = 0; i < _cachedDamageAreas.Length && count < MaxHazards; i++)
            {
                DamageArea area = _cachedDamageAreas[i];
                if (area == null || !area.isActiveAndEnabled || area.damage <= 0.01f) continue;
                Vector3 center = area.transform.position;
                float radius = 4.5f + margin;
                Collider col = area.GetComponentInChildren<Collider>();
                if (col != null)
                {
                    center = col.bounds.center;
                    radius = Mathf.Clamp(col.bounds.extents.magnitude * 0.65f, 3.0f, 18.0f) + margin * 0.7f;
                }

                Vector3 toH = center - planePos;
                float dist = toH.magnitude;
                if (dist > maxDist + radius || dist < 0.5f) continue;
                if (Vector3.Dot(toH / dist, fwd) < -0.15f) continue;

                nearestDist = Mathf.Min(nearestDist, dist);
                _hazards[count++] = new HazardInfo
                {
                    Center = center,
                    Radius = radius,
                    Distance = dist,
                    IsPlant = false,
                    Label = "HAZARD"
                };
            }

            return count;
        }

        private static bool hasGroundDangerCheck(FlightTelemetry telemetry, float velY, float predictedAglIn070)
        {
            if (!telemetry.HasGroundBelow)
                return false;
            // Only flag true imminent ground impact — normal downhill canyon gliding (-12 u/s at 13u AGL) must NOT zoom-climb!
            return (velY < -15f && predictedAglIn070 < 4.5f) || (telemetry.AglUnits < 5.5f && velY < -6f) || (telemetry.AglUnits < 3.6f && velY < -2.5f);
        }

        private float DoesSegmentHitHazard(Vector3 a, Vector3 b, int hazardCount)
        {
            if (hazardCount <= 0)
                return 0f;

            Vector3 ab = b - a;
            float abLenSq = ab.sqrMagnitude;
            if (abLenSq < 0.001f)
                return 0f;

            float maxPenalty = 0f;
            for (int i = 0; i < hazardCount; i++)
            {
                HazardInfo h = _hazards[i];
                // Only penalize hazards reasonably close ahead (distant 85u+ hazards stay soft previews)
                if (h.Distance > 85f)
                    continue;
                float t = Mathf.Clamp01(Vector3.Dot(h.Center - a, ab) / abLenSq);
                Vector3 closest = a + ab * t;
                float d = Vector3.Distance(closest, h.Center);
                if (d < h.Radius)
                {
                    float frac = 1f - (d / h.Radius);
                    float proximityBoost = Mathf.Clamp01(1.10f - h.Distance / 85f);
                    // Smooth quadratic core weighting so brushing the outer edge gently nudges instead of blocking all rays
                    float penalty = (h.IsPlant ? 14f : 9f) * (frac * frac * 1.6f + frac * 0.4f) * (0.35f + 0.85f * proximityBoost);
                    // Also penalize flying low (< 10u above plant center) straight over an eating plant!
                    if (h.IsPlant && closest.y < h.Center.y + 4.5f && d < h.Radius * 1.25f)
                        penalty = Mathf.Max(penalty, 10f * (0.4f + 0.6f * proximityBoost));
                    if (penalty > maxPenalty)
                        maxPenalty = penalty;
                }
            }
            return maxPenalty;
        }

        private bool IsPointNearHazard(Vector3 pt, int hazardCount, float extraPad)
        {
            for (int i = 0; i < hazardCount; i++)
            {
                if (Vector3.Distance(pt, _hazards[i].Center) < _hazards[i].Radius + extraPad)
                    return true;
            }
            return false;
        }

        private bool GatherPowerupsAhead(
            Vector3 planePos,
            Vector3 fwd,
            Vector3 corridorDir,
            Vector3 splineAnchor,
            Vector3 splineRight,
            Powerup heldPowerup,
            int hazardCount,
            int layerMask,
            Transform ignoreRoot,
            out int visCount,
            out Vector3 bestPos,
            out float bestDist,
            out string bestLabel)
        {
            visCount = 0;
            bestPos = Vector3.zero;
            bestDist = -1f;
            bestLabel = string.Empty;

            float maxRange = 175f;
            float maxLat = Mathf.Max(22f, _config.ApMaxGemDetourLateral.Value) + 14f;
            float bestScore = float.MinValue;
            int bestIdx = -1;

            for (int i = 0; i < _cachedPowerups.Length; i++)
            {
                Powerup p = _cachedPowerups[i];
                if (p == null || !p.isActiveAndEnabled || p.powerupUsed) continue;
                if (p == heldPowerup) continue;

                // Skip already-collected world powerups
                if (FiCollectableCollected != null && (bool)FiCollectableCollected.GetValue(p)) continue;
                if (FiPowerupCanCollect != null && !(bool)FiPowerupCanCollect.GetValue(p)) continue;

                // Aim directly at the actual trigger collider center (not just the root anchor) so we fly right through WILL+!
                Vector3 wp = p.transform.position;
                Collider pCol = p.GetComponentInChildren<Collider>();
                if (pCol != null)
                    wp = pCol.bounds.center;
                Vector3 toP = wp - planePos;
                float dist = toP.magnitude;
                if (dist < 3.5f || dist > maxRange) continue;

                Vector3 dir = toP / dist;
                float fwdDot = Vector3.Dot(dir, fwd);
                if (fwdDot < 0.45f) continue;

                string label = FormatPowerupLabel(p.type);
                if (visCount < MaxPowerups)
                {
                    _powerups[visCount++] = new PowerupInfo
                    {
                        Position = wp,
                        Distance = dist,
                        Type = p.type,
                        Label = label,
                        IsTarget = false
                    };
                }

                // Skip powerups sitting directly inside a plant's jaws (allow orbs merely near the soft outer margin!)
                bool insidePlantCore = false;
                for (int hi = 0; hi < hazardCount; hi++)
                {
                    if (Vector3.Distance(wp, _hazards[hi].Center) < 9.5f)
                    {
                        insidePlantCore = true;
                        break;
                    }
                }
                if (insidePlantCore) continue;
                float lat = Mathf.Abs(Vector3.Dot(wp - splineAnchor, splineRight));
                if (dist < 65f && lat > maxLat) continue;
                if (dist >= 65f && lat > maxLat * 2.0f) continue;

                // Check line of sight with a thin center ray stopping 6u short of the orb
                // (avoids false-rejecting low-hovering WILL+ orbs due to ground slope beneath the orb!)
                float hitDist;
                if (dist > 14f && IsPathBlockedByObstacle(planePos + dir * 1.5f, dir, dist - 6.0f, layerMask, ignoreRoot, out hitDist))
                    continue;

                // Prioritize green Will (accelerate) strongly!
                float typeBonus = (p.type == Powerup.PowerupType.Will) ? 65f : ((p.type == Powerup.PowerupType.Leap) ? 32f : 22f);
                float score = typeBonus + fwdDot * 40f + Vector3.Dot(dir, corridorDir) * 20f - dist * 0.40f;
                if (heldPowerup != null && p.type != Powerup.PowerupType.Will)
                    score -= 35f;

                if (score > bestScore && visCount > 0)
                {
                    bestScore = score;
                    bestPos = wp;
                    bestDist = dist;
                    bestLabel = label;
                    bestIdx = visCount - 1;
                }
            }

            if (bestIdx >= 0)
            {
                _powerups[bestIdx].IsTarget = true;
                return true;
            }
            return false;
        }

        private static string FormatPowerupLabel(Powerup.PowerupType t)
        {
            switch (t)
            {
                case Powerup.PowerupType.Will: return "WILL+";
                case Powerup.PowerupType.Leap: return "LEAP";
                case Powerup.PowerupType.Knowledge: return "KNOW";
                default: return t.ToString().ToUpperInvariant();
            }
        }

        private void RefreshWorldReferences(PlayerController player, float dt)
        {
            // Staggered low-frequency scene scans (avoids frame spikes from FindObjectsOfType!)
            _gemRefreshTimer -= dt;
            if (_gemRefreshTimer <= 0f)
            {
                _gemRefreshTimer = 0.75f;
                _cachedGemGroups = UnityEngine.Object.FindObjectsOfType<Gems>();
            }

            _hazardRefreshTimer -= dt;
            if (_hazardRefreshTimer <= 0f)
            {
                _hazardRefreshTimer = 0.90f;
                _cachedPlants = UnityEngine.Object.FindObjectsOfType<CarnivorousPlant>();
                _cachedDamageAreas = UnityEngine.Object.FindObjectsOfType<DamageArea>();
            }

            _powerupRefreshTimer -= dt;
            if (_powerupRefreshTimer <= 0f)
            {
                _powerupRefreshTimer = 0.90f;
                _cachedPowerups = UnityEngine.Object.FindObjectsOfType<Powerup>();
            }

            _hoopRefreshTimer -= dt;
            if (_hoopRefreshTimer <= 0f)
            {
                _hoopRefreshTimer = 0.55f;
                LevelController curLc = LevelController.current;
                bool isBirth = (curLc is BirthController) || (curLc != null && curLc.GetType().Name.IndexOf("Birth", StringComparison.OrdinalIgnoreCase) >= 0);
                if (isBirth || curLc == null)
                {
                    _cachedBirthHoops = UnityEngine.Object.FindObjectsOfType<BirthHoop>();
                    if (_cachedFlightHoops.Length > 0) _cachedFlightHoops = new FlightHoop[0];
                }
                else if (SpaceController.instance != null)
                {
                    _cachedFlightHoops = UnityEngine.Object.FindObjectsOfType<FlightHoop>();
                    if (_cachedBirthHoops.Length > 0) _cachedBirthHoops = new BirthHoop[0];
                }
                else
                {
                    if (_cachedBirthHoops.Length > 0) _cachedBirthHoops = new BirthHoop[0];
                    if (_cachedFlightHoops.Length > 0) _cachedFlightHoops = new FlightHoop[0];
                }
            }

            if (_storyVitality == null && _timeController == null)
            {
                _timeRefreshTimer -= dt;
                if (_timeRefreshTimer <= 0f)
                {
                    _timeRefreshTimer = 0.5f;
                    _storyVitality = player.GetComponentInChildren<PlayerVitalityStory>();
                    if (_storyVitality == null)
                        _storyVitality = UnityEngine.Object.FindObjectOfType<PlayerVitalityStory>();
                    if (_storyVitality == null)
                        _timeController = UnityEngine.Object.FindObjectOfType<TimeController>();
                }
            }
        }

        private bool FindBestTimeStreamAim(
            Vector3 planePos,
            Vector3 fwd,
            Vector3 corridorDir,
            Vector3 splineAnchor,
            Vector3 splineRight,
            float speedFrac,
            float timeUrgency,
            int hazardCount,
            int layerMask,
            Transform ignoreRoot,
            out Vector3 aimWorldPos,
            out float aimDist,
            out int visCount,
            out int streamCount,
            out int totalAhead)
        {
            aimWorldPos = Vector3.zero;
            aimDist = -1f;
            visCount = 0;
            streamCount = 0;
            totalAhead = 0;

            if (FiGemsList == null || FiGemPos == null || FiGemOffset == null || _cachedGemGroups == null)
                return false;

            float maxRange = Mathf.Clamp(_config.ApTimeGemRange.Value, 60f, 240f);
            // Tighter cone when time is abundant (no crazy side-detours!), wider when low on time
            float minCosAngle = Mathf.Lerp(0.76f, 0.55f, timeUrgency);
            float maxLat = _config.ApMaxGemDetourLateral.Value * Mathf.Lerp(0.75f, 1.15f, timeUrgency);
            float maxClimbY = (speedFrac > 0.72f) ? 0.28f : 0.16f;

            StreamCandidate best = default(StreamCandidate);
            bool found = false;
            best.Score = float.MinValue;

            for (int g = 0; g < _cachedGemGroups.Length; g++)
            {
                Gems group = _cachedGemGroups[g];
                if (group == null || !group.isActiveAndEnabled) continue;
                if (group.type != Gems.Type.Time) continue;

                IList list = FiGemsList.GetValue(group) as IList;
                if (list == null || list.Count == 0) continue;

                _streamSortBuf.Clear();
                Transform gTrs = group.transform;

                for (int i = 0; i < list.Count; i++)
                {
                    object gemObj = list[i];
                    if (gemObj == null) continue;
                    if (FiGemCollected != null && (bool)FiGemCollected.GetValue(gemObj)) continue;
                    if (FiGemFollow != null && (bool)FiGemFollow.GetValue(gemObj)) continue;

                    Vector3 localPos = (Vector3)FiGemPos.GetValue(gemObj) + (Vector3)FiGemOffset.GetValue(gemObj);
                    Vector3 worldPos = gTrs.TransformPoint(localPos);
                    Vector3 toGem = worldPos - planePos;
                    float dist = toGem.magnitude;
                    if (dist < 4f || dist > maxRange) continue;

                    Vector3 dir = toGem / dist;
                    float fwdDot = Vector3.Dot(dir, fwd);
                    if (fwdDot < 0.45f) continue;

                    totalAhead++;
                    if (visCount < MaxVisibleGems)
                        _visibleGems[visCount++] = worldPos;

                    if (fwdDot < minCosAngle) continue;
                    if (dir.y > maxClimbY) continue; // Don't climb steeply and stall for a high gem!
                    float lat = Mathf.Abs(Vector3.Dot(worldPos - splineAnchor, splineRight));
                    if (dist < 65f && lat > maxLat) continue;
                    if (dist >= 65f && lat > maxLat * 2.0f) continue;

                    float projAhead = Vector3.Dot(toGem, fwd);
                    _streamSortBuf.Add(new KeyValuePair<float, Vector3>(projAhead, worldPos));
                }

                if (_streamSortBuf.Count == 0) continue;
                _streamSortBuf.Sort((a, b) => a.Key.CompareTo(b.Key));

                int entryIdx = -1;
                for (int k = 0; k < _streamSortBuf.Count; k++)
                {
                    Vector3 wp = _streamSortBuf[k].Value;
                    Vector3 toWp = wp - planePos;
                    float d = toWp.magnitude;
                    if (d >= 10f && Vector3.Dot(toWp / d, fwd) >= minCosAngle)
                    {
                        entryIdx = k;
                        break;
                    }
                }
                if (entryIdx < 0) continue;

                Vector3 entryPos = _streamSortBuf[entryIdx].Value;
                float entryDist = (entryPos - planePos).magnitude;
                Vector3 entryDir = (entryPos - planePos) / entryDist;

                // Smoothly lead down the ribbon
                Vector3 aimPos = entryPos;
                if (entryDist < 26f && entryIdx + 1 < _streamSortBuf.Count)
                {
                    int lookIdx = entryIdx + 1;
                    for (int k = entryIdx + 1; k < _streamSortBuf.Count; k++)
                    {
                        lookIdx = k;
                        if ((_streamSortBuf[k].Value - planePos).magnitude >= 20f)
                            break;
                    }
                    aimPos = _streamSortBuf[lookIdx].Value;
                }
                else if (entryIdx + 2 < _streamSortBuf.Count)
                {
                    aimPos = Vector3.Lerp(entryPos, _streamSortBuf[entryIdx + 2].Value, 0.35f);
                }

                // Skip streams that cut straight through a hazard core (allow streams merely near a far soft outer edge)
                if (IsPointNearHazard(aimPos, hazardCount, 0.25f)) continue;
                if (DoesSegmentHitHazard(planePos, aimPos, hazardCount) > 6.0f) continue;

                Vector3 aimVec = aimPos - planePos;
                float aimD = aimVec.magnitude;
                float hitDist;
                if (aimD > 5f && IsPathBlockedByObstacle(planePos + (aimVec / aimD) * 2.0f, aimVec / aimD, aimD - 3.2f, layerMask, ignoreRoot, out hitDist))
                    continue;

                float densityBonus = Mathf.Min(_streamSortBuf.Count, 24) * 3.0f;
                float distPenalty = entryDist * 0.85f;
                float alignBonus = Vector3.Dot(entryDir, fwd) * 58f + Vector3.Dot(entryDir, corridorDir) * 38f;
                float lockBonus = (_lockedStream == group) ? 28f : 0f;
                float score = densityBonus + alignBonus + lockBonus - distPenalty;

                if (score > best.Score)
                {
                    best = new StreamCandidate
                    {
                        Group = group,
                        Score = score,
                        EntryPos = entryPos,
                        AimPos = aimPos,
                        EntryDist = aimD
                    };
                    found = true;

                    streamCount = 0;
                    for (int k = entryIdx; k < _streamSortBuf.Count && streamCount < MaxStreamPoints; k++)
                        _targetStreamPoints[streamCount++] = _streamSortBuf[k].Value;
                }
            }

            if (found)
            {
                _lockedStream = best.Group;
                aimWorldPos = best.AimPos;
                aimDist = best.EntryDist;
                return true;
            }

            _lockedStream = null;
            return false;
        }

        private static void ProjectAngles(Vector3 dir, Vector3 fwd, Vector3 right, Vector3 frameUp, out float yawDeg, out float pitchDeg)
        {
            Vector3 local = new Vector3(
                Vector3.Dot(dir, right),
                Vector3.Dot(dir, frameUp),
                Vector3.Dot(dir, fwd));
            yawDeg = Mathf.Atan2(local.x, Mathf.Max(0.05f, local.z)) * Mathf.Rad2Deg;
            pitchDeg = Mathf.Atan2(local.y, Mathf.Max(0.05f, Mathf.Sqrt(local.x * local.x + local.z * local.z))) * Mathf.Rad2Deg;
        }

        private bool IsPathBlockedByObstacle(
            Vector3 origin,
            Vector3 direction,
            float distance,
            int layerMask,
            Transform ignoreRoot,
            out float hitDist)
        {
            hitDist = distance + 1f;
            if (distance <= 0.5f) return false;

            int count = Physics.RaycastNonAlloc(
                origin, direction, _hitBuffer, distance, layerMask, QueryTriggerInteraction.Ignore);

            float best = distance + 1f;
            bool found = false;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = _hitBuffer[i];
                if (hit.collider == null || hit.distance <= 0.05f) continue;
                if (ignoreRoot != null && (hit.transform == ignoreRoot || hit.transform.IsChildOf(ignoreRoot))) continue;
                if (hit.distance < best)
                {
                    best = hit.distance;
                    found = true;
                }
            }
            hitDist = best;
            return found;
        }

        private float EvaluateLattice(
            Vector3 origin,
            Vector3 baseDir,
            Vector3 right,
            Vector3 up,
            float maxDist,
            float radius,
            float yawSpanDeg,
            float pitchMinDeg,
            float pitchMaxDeg,
            int layerMask,
            Transform ignoreRoot,
            int hazardCount,
            bool isEmergency,
            out float centerHitDist)
        {
            float centerClearance = 1f;
            centerHitDist = maxDist;
            int midRow = GridRows / 2;
            int midCol = GridCols / 2;

            for (int r = 0; r < GridRows; r++)
            {
                float rv = (GridRows == 1) ? 0.5f : (r / (float)(GridRows - 1));
                float pitchDeg = Mathf.Lerp(pitchMaxDeg, pitchMinDeg, rv);

                for (int c = 0; c < GridCols; c++)
                {
                    float cv = (GridCols == 1) ? 0.5f : (c / (float)(GridCols - 1));
                    float yawDeg = Mathf.Lerp(-yawSpanDeg, yawSpanDeg, cv);

                    Quaternion yawQ = Quaternion.AngleAxis(yawDeg, up);
                    Vector3 dirYaw = (yawQ * baseDir).normalized;
                    Vector3 pitchAxis = Vector3.Cross(up, dirYaw);
                    if (pitchAxis.sqrMagnitude < 0.0001f) pitchAxis = right;
                    else pitchAxis.Normalize();
                    Vector3 dir = (Quaternion.AngleAxis(-pitchDeg, pitchAxis) * dirYaw).normalized;

                    float startOffset = 0.25f;
                    float hitDist;
                    bool hit = FindClosestValidHit(
                        origin + dir * startOffset,
                        dir,
                        maxDist,
                        radius,
                        layerMask,
                        ignoreRoot,
                        out hitDist);

                    // Also check a thin center ray from origin so narrow trunks near the nose never slip past
                    float thinDist;
                    bool thinHit = FindClosestValidHit(
                        origin, dir, Mathf.Min(maxDist, 32f), 0f, layerMask, ignoreRoot, out thinDist);
                    if (thinHit && (!hit || thinDist < (hitDist + startOffset)))
                    {
                        hit = true;
                        hitDist = thinDist - startOffset;
                    }

                    float totalDist = hit ? Mathf.Max(0.25f, hitDist + startOffset) : maxDist;
                    Vector3 endPt = origin + dir * totalDist;
                    float hazPenalty = DoesSegmentHitHazard(origin, endPt, hazardCount);
                    // Keep RawClearance strictly physical so hazards nudge via HazardPenalty without blinding the obstacle planner!
                    float clearance = Mathf.Clamp01(totalDist / maxDist);

                    int idx = r * GridCols + c;
                    _rays[idx] = new PlannerRaySample
                    {
                        Col = c,
                        Row = r,
                        YawDeg = yawDeg,
                        PitchDeg = pitchDeg,
                        Direction = dir,
                        EndPoint = endPt,
                        Hit = hit,
                        HitDistance = totalDist,
                        RawClearance = clearance,
                        SmoothClearance = clearance,
                        HazardPenalty = hazPenalty,
                        TotalScore = 0f,
                        IsBest = false,
                        IsEmergency = isEmergency
                    };

                    if (r == midRow && c == midCol)
                    {
                        centerClearance = clearance;
                        centerHitDist = totalDist;
                    }
                }
            }

            return centerClearance;
        }

        private int SampleCorridorAhead(
            PlayerController player,
            Vector3 playerPos,
            Vector3 fallbackFwd,
            float stepDistance,
            out bool hasSpline)
        {
            hasSpline = false;
            try
            {
                LevelSegment startSeg = (player.projection != null) ? player.projection.levelSegment : null;

                LevelSegment bestSeg = null;
                double bestPct = 0.0;
                float bestDistSq = float.MaxValue;

                LevelGenerator gen = LevelGenerator.instance;
                if (gen != null && gen.segments != null && gen.segments.Count > 0)
                {
                    for (int i = 0; i < gen.segments.Count; i++)
                    {
                        LevelSegment cand = gen.segments[i];
                        if (cand == null) continue;
                        cand.Project(playerPos, _sampleScratch);
                        float dSq = (_sampleScratch.position - playerPos).sqrMagnitude;
                        // Slightly bias toward segments aligned with our heading so hairpins/loops don't snap backward
                        float dirAlign = Vector3.Dot(_sampleScratch.forward, fallbackFwd);
                        float scoreSq = dSq * (dirAlign < 0.0f ? 2.8f : (dirAlign < 0.4f ? 1.4f : 1.0f));
                        if (scoreSq < bestDistSq)
                        {
                            bestDistSq = scoreSq;
                            bestSeg = cand;
                            bestPct = _sampleScratch.percent;
                        }
                    }
                }
                else if (startSeg != null)
                {
                    startSeg.Project(playerPos, _sampleScratch);
                    bestSeg = startSeg;
                    bestPct = _sampleScratch.percent;
                }

                if (bestSeg == null)
                    return 0;

                LevelSegment seg = bestSeg;
                double pct = bestPct;
                int count = 0;

                seg.Evaluate(pct, _sampleScratch);
                _splinePoints[count] = _sampleScratch.position;
                Vector3 f0 = _sampleScratch.forward.sqrMagnitude > 0.001f ? _sampleScratch.forward.normalized : fallbackFwd;
                Vector3 r0 = Vector3.Cross(Vector3.up, f0);
                if (r0.sqrMagnitude < 0.001f) r0 = Vector3.right;
                else r0.Normalize();
                _splineForwards[count] = f0;
                _splineRights[count] = r0;
                _splineArcDist[count] = 0f;
                count++;

                int safety = 0;
                while (count < MaxSplinePoints && seg != null && safety < 140)
                {
                    safety++;
                    float traveled;
                    double nextPct = seg.Travel(pct, stepDistance, Spline.Direction.Forward, out traveled);
                    if (traveled < stepDistance * 0.7f && seg.next != null)
                    {
                        float remaining = stepDistance - traveled;
                        seg = seg.next;
                        pct = 0.0;
                        float dummy;
                        pct = seg.Travel(pct, remaining, Spline.Direction.Forward, out dummy);
                    }
                    else
                    {
                        pct = nextPct;
                        if (pct >= 0.998 && seg.next != null)
                        {
                            seg = seg.next;
                            pct = 0.0;
                        }
                        else if (pct >= 0.998 && seg.next == null)
                        {
                            break;
                        }
                    }

                    seg.Evaluate(pct, _sampleScratch);
                    float segStep = (_sampleScratch.position - _splinePoints[count - 1]).magnitude;
                    if (segStep < 1.0f)
                        continue;
                    Vector3 sf = _sampleScratch.forward.sqrMagnitude > 0.001f ? _sampleScratch.forward.normalized : _splineForwards[count - 1];
                    Vector3 sr = Vector3.Cross(Vector3.up, sf);
                    if (sr.sqrMagnitude < 0.001f)
                        sr = count > 0 ? _splineRights[count - 1] : Vector3.right;
                    else
                        sr.Normalize();
                    _splinePoints[count] = _sampleScratch.position;
                    _splineForwards[count] = sf;
                    _splineRights[count] = sr;
                    _splineArcDist[count] = _splineArcDist[count - 1] + segStep;
                    count++;
                }

                // Extrapolate smoothly along last tangent so 10s MPC always has corridor points
                while (count >= 2 && count < MaxSplinePoints)
                {
                    Vector3 lastF = _splineForwards[count - 1];
                    Vector3 lastR = _splineRights[count - 1];
                    _splinePoints[count] = _splinePoints[count - 1] + lastF * stepDistance;
                    _splineForwards[count] = lastF;
                    _splineRights[count] = lastR;
                    _splineArcDist[count] = _splineArcDist[count - 1] + stepDistance;
                    count++;
                }

                hasSpline = count >= 2;
                return count;
            }
            catch
            {
                hasSpline = false;
                return 0;
            }
        }

        private bool PlanBestCurvedLane(
            Vector3 planePos,
            Vector3 fwd,
            float currentLat,
            float minSafeAgl,
            float speed,
            float speedFrac,
            int hazardCount,
            int mask,
            Transform ignoreRoot,
            out Vector3 aimPoint)
        {
            aimPoint = Vector3.zero;
            int maxIdx = _splinePoints.Length - 1;
            int availIdx = 0;
            for (int i = 0; i < LaneSplineIdx.Length; i++)
            {
                if (LaneSplineIdx[i] <= maxIdx && _splinePoints[LaneSplineIdx[i]].sqrMagnitude > 0.01f)
                    availIdx = i + 1;
            }
            if (availIdx < 4)
            {
                _hasBestLane = false;
                return false;
            }

            float maxAllowedLat = 26f;
            LevelController lc = LevelController.current;
            if (lc != null && lc.constrainDistance.x > 6f)
                maxAllowedLat = Mathf.Clamp(lc.constrainDistance.x * 0.72f, 12f, 34f);

            // Sample approximate floor elevation once per knot spline index so lanes ride cleanly over hills
            float[] floorY = new float[availIdx];
            for (int k = 1; k < availIdx; k++)
            {
                int si = LaneSplineIdx[k];
                Vector3 sp = _splinePoints[si];
                float d;
                if (FindClosestValidHit(sp + Vector3.up * 16f, Vector3.down, 110f, 0f, mask, ignoreRoot, out d))
                    floorY[k] = (sp.y + 16f) - d;
                else
                    floorY[k] = sp.y - 4f;
            }

            float bestScore = -99999f;
            float bestClearance = 0f;
            bool found = false;
            float bestLat = _chosenLaneLat;
            float bestH = _chosenLaneHeight;
            Vector3 bestAim = Vector3.zero;
            float sphereR = 3.20f;

            for (int li = 0; li < LaneLatOffsets.Length; li++)
            {
                float lat = LaneLatOffsets[li];
                if (Mathf.Abs(lat) > maxAllowedLat + 2f) continue;

                for (int hi = 0; hi < LaneHeightOffsets.Length; hi++)
                {
                    float hOff = LaneHeightOffsets[hi];
                    // When slow, skip the highest +19u lane UNLESS hazards ahead require clearing them overhead
                    if (speed < 34f && hi == LaneHeightOffsets.Length - 1 && hazardCount == 0) continue;

                    _laneKnots[0] = planePos;
                    for (int k = 1; k < availIdx; k++)
                    {
                        int si = LaneSplineIdx[k];
                        Vector3 basePt = _splinePoints[si] + _splineRights[si] * lat;
                        float safeY = Mathf.Max(_splinePoints[si].y + hOff * 0.55f, floorY[k] + hOff);
                        basePt.y = safeY;
                        _laneKnots[k] = basePt;
                    }

                    // Check segment-by-segment clearance along this curved ribbon
                    float clearSegs = 0f;
                    float totalSegs = availIdx - 1;
                    float hazPen = 0f;
                    bool blockedEarly = false;

                    for (int k = 0; k < availIdx - 1; k++)
                    {
                        Vector3 a = _laneKnots[k];
                        Vector3 b = _laneKnots[k + 1];
                        Vector3 seg = b - a;
                        float segLen = seg.magnitude;
                        if (segLen < 0.5f) { clearSegs += 1f; continue; }
                        Vector3 sDir = seg / segLen;
                        float hitD;
                        float startPad = (k == 0) ? 0.6f : 0f;
                        bool hit = FindClosestValidHit(a + sDir * startPad, sDir, segLen - startPad, sphereR, mask, ignoreRoot, out hitD);
                        hazPen = Mathf.Max(hazPen, DoesSegmentHitHazard(a, b, hazardCount));
                        if (hit)
                        {
                            clearSegs += Mathf.Clamp01((hitD + startPad) / segLen);
                            if (k <= 1) blockedEarly = true;
                            break;
                        }
                        clearSegs += 1f;
                    }

                    float clearanceFrac = clearSegs / totalSegs;
                    float score = clearanceFrac * 9.5f;
                    if (clearanceFrac < 0.45f) score -= (0.45f - clearanceFrac) * 14f;
                    if (blockedEarly) score -= 5.0f;

                    // Keep hazard avoidance strong without breaking out of canyon walls
                    score -= Mathf.Min(hazPen, 8.0f) * 0.9f;

                    // Energy efficiency & anti-overshoot: don't snap perpendicularly across the canyon!
                    // Prefer merging smoothly along the spline tangent with small lateral steps.
                    float latDelta = Mathf.Abs(lat - currentLat);
                    float prevDelta = Mathf.Abs(lat - _chosenLaneLat);
                    float centerCost = Mathf.Abs(lat) * 0.042f;
                    float turnCost = latDelta * 0.055f + prevDelta * 0.032f;
                    float prefH = Mathf.Max(minSafeAgl, 15.0f);
                    float hCost = Mathf.Abs(hOff - prefH) * 0.14f + (hi == 2 && speedFrac < 0.65f && hazardCount == 0 ? 1.5f : 0f);
                    if (hazPen > 0.5f && hi == 0) hCost += 2.2f; // Don't thread low through teeth of eating plants!
                    score -= (centerCost + turnCost + hCost);

                    // Bonus for riding smoothly along visible Time gems or powerups inside the clear lane
                    if (clearanceFrac > 0.72f)
                    {
                        Vector3 midPt = _laneKnots[Mathf.Min(2, availIdx - 1)];
                        for (int gi = 0; gi < _visibleGems.Length && gi < Plan.VisibleGemCount; gi++)
                        {
                            if ((_visibleGems[gi] - midPt).sqrMagnitude < 16f * 16f)
                            {
                                score += 0.85f;
                                break;
                            }
                        }
                        for (int pi = 0; pi < _powerups.Length && pi < Plan.PowerupCount; pi++)
                        {
                            if ((_powerups[pi].Position - midPt).sqrMagnitude < 18f * 18f)
                            {
                                score += (_powerups[pi].Type == Powerup.PowerupType.Will ? 2.2f : 1.1f);
                                break;
                            }
                        }
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestClearance = clearanceFrac;
                        bestLat = lat;
                        bestH = hOff;
                        int a1 = Mathf.Min(3, availIdx - 1);
                        int a2 = Mathf.Min(4, availIdx - 1);
                        bestAim = Vector3.Lerp(_laneKnots[a1], _laneKnots[a2], 0.45f);
                        for (int k = 0; k < availIdx; k++) _bestLaneKnots[k] = _laneKnots[k];
                        found = true;
                    }
                }
            }

            if (found)
            {
                _chosenLaneLat = bestLat;
                _chosenLaneHeight = bestH;
                _hasBestLane = true;
                _bestLaneKnotCount = availIdx;
                _bestLaneClearance = bestClearance;
                aimPoint = bestAim;
                return true;
            }
            _hasBestLane = false;
            _bestLaneKnotCount = 0;
            _bestLaneClearance = 0f;
            return false;
        }

        private void StepMpcPlanner(
            PlayerController player,
            FlightTelemetry telemetry,
            Vector3 pos,
            Vector3 vel,
            Vector3 fwd,
            Vector3 right,
            Vector3 frameUp,
            float speed,
            float maxSpd,
            float speedFrac,
            float lookahead,
            bool hasSpline,
            int splineCount,
            Vector3 corridorTarget,
            Vector3 farCorridorTarget,
            float lateralOffset,
            float corridorDist,
            Vector3 corridorDir,
            bool hasTimer,
            float remainingTime,
            float timeUrgency,
            bool urgentTime,
            int hazardCount,
            float nearestHazardDist,
            int powerupCount,
            Powerup heldPowerup,
            string heldLabel,
            bool hasTargetPowerup,
            Vector3 targetPowerupPos,
            float targetPowerupDist,
            string targetPowerupLabel,
            float targetPowerupYawDeg,
            float targetPowerupPitchDeg,
            bool hasTargetGem,
            Vector3 targetGemPos,
            float targetGemDist,
            int visibleGemCount,
            int targetStreamCount,
            int totalTimeGemsAhead,
            float targetGemYawDeg,
            float targetGemPitchDeg,
            int mask,
            Transform trs,
            float dt,
            bool doReplan)
        {
            float horizon = Mathf.Clamp(_config.ApMpcHorizonSeconds.Value, 3.0f, 14.0f);
            float dtNear = Mathf.Clamp(_config.ApMpcSimDtNear.Value, 0.04f, 0.14f);
            float curAgl = telemetry.HasGroundBelow ? telemetry.AglUnits : 99f;
            _mpcRemainingTime = hasTimer ? remainingTime : 99f;

            if (doReplan)
            {
                float tStart = Time.realtimeSinceStartup;
                // Pre-sample floor elevation along spline (every 4th waypoint, linearly interpolate in between -> 2x fewer rays)
                if (hasSpline && splineCount >= 2)
                {
                    int lastSampleIdx = 0;
                    for (int i = 0; i < splineCount; i += 4)
                    {
                        Vector3 sp = _splinePoints[i];
                        float d;
                        if (FindClosestValidHit(sp + Vector3.up * 22f, Vector3.down, 140f, 0f, mask, trs, out d))
                            _splineFloorY[i] = (sp.y + 22f) - d;
                        else
                            _splineFloorY[i] = sp.y - 6f;
                        if (i > lastSampleIdx)
                        {
                            float y0 = _splineFloorY[lastSampleIdx];
                            float y1 = _splineFloorY[i];
                            int span = i - lastSampleIdx;
                            for (int k = 1; k < span; k++)
                                _splineFloorY[lastSampleIdx + k] = Mathf.Lerp(y0, y1, k / (float)span);
                        }
                        lastSampleIdx = i;
                    }
                    for (int i = lastSampleIdx + 1; i < splineCount; i++)
                        _splineFloorY[i] = _splineFloorY[lastSampleIdx];
                }

                // Pre-collect flat lists of Time gems & Powerups out to ~680u for zero-alloc pickup simulation
                GatherSimCollectibles(pos, fwd, heldPowerup, horizon * Mathf.Max(45f, maxSpd));

                // Max lateral corridor bound from LevelController (cap wide 130-160u rims at 56u so AP stays in the playable canyon!)
                float maxAllowedLat = 34f;
                LevelController lc = LevelController.current;
                if (lc != null && lc.constrainDistance.x > 6f)
                    maxAllowedLat = Mathf.Clamp(lc.constrainDistance.x, 16f, 56f);

                // Capture live exact PlayerPhysics state & parameters
                MpcPhysicsParams physParams;
                MpcPhysicsState initState;
                MpcPhysicsSim.CaptureLiveState(player, out physParams, out initState);
                _mpcMaxSpd = Mathf.Max(15f, physParams.MaxSpeed);
                if (!_mpcLoggedParams)
                {
                    _mpcLoggedParams = true;
                    UnityEngine.Debug.Log(string.Format(
                        "[LifeslideGPWS] MPC PARAMS: mass={0:F2} drag={1:F2} grav={2:F1}*{3:F2} lift={4:F2} maxSpd={5:F1} fric={6:F2} man={7:F1} cushH={8:F1} fa={9} curves=({10},{11},{12}) cDist=({13:F0},{14:F0}) cCtr=({15:F0},{16:F0}) maxLat={17:F0}",
                        physParams.Mass, physParams.Drag, physParams.Gravity, physParams.GravityWeight,
                        physParams.MultipliedLift, physParams.MaxSpeed, physParams.AirFriction,
                        physParams.Maneuverability, physParams.CushionHeight, physParams.UseFlightAssist,
                        physParams.SpeedPickupCurve != null ? 1 : 0,
                        physParams.SpeedAlignCurve != null ? 1 : 0,
                        physParams.TakeoffCurve != null ? 1 : 0,
                        lc != null ? lc.constrainDistance.x : 0f,
                        lc != null ? lc.constrainDistance.y : 0f,
                        lc != null ? lc.constrainCenter.x : 0f,
                        lc != null ? lc.constrainCenter.y : 0f,
                        maxAllowedLat));
                }

                // Starting ground sample for cushion
                bool initHasGround = telemetry.HasGroundBelow;
                float initGroundDist = telemetry.HasGroundBelow ? telemetry.AglUnits : 99f;
                Vector3 initGroundNormal = (player.avgGroundHit.collider != null && player.avgGroundHit.normal.sqrMagnitude > 0.1f)
                    ? player.avgGroundHit.normal
                    : Vector3.up;

                Vector2 prevCmd = _lastCommand;
                bool holdingKnowledge = (heldPowerup != null && !heldPowerup.powerupUsed && heldPowerup.type == Powerup.PowerupType.Knowledge);
                bool needKnowledgeGate = !holdingKnowledge && HasLockedManualUnlockableAhead(pos, fwd);
                float followLatScale = Mathf.Clamp(maxAllowedLat / 48f, 1.0f, 1.20f);
                int bestIdx = 1;
                float bestScore = -999999f;

                for (int pi = 0; pi < MaxMpcPlans; pi++)
                {
                    MpcPlanSpec spec = MpcSpecs[pi];
                    float followLat = spec.FollowLat * followLatScale;
                    MpcPlanResult res = _mpcPlans[pi];
                    res.Name = spec.Name;
                    res.Index = pi;
                    res.IsBest = false;
                    res.Crashed = false;
                    res.CrashTime = horizon;
                    res.CrashPos = pos;
                    res.CrashNormal = Vector3.up;
                    res.CrashDir = fwd;
                    res.HitHazard = false;
                    res.HazardTime = horizon;
                    res.GemsPredicted = 0;
                    res.PowerupsPredicted = 0;
                    res.HoopsPredicted = 0;
                    res.MinHoopDist = 999f;
                    res.HoopProxScore = 0f;
                    res.CollectedWill = false;
                    res.CollectedKnowledge = false;
                    res.MinKnowledgeDist = 999f;
                    res.MinWillDist = 999f;
                    res.WillCollectChance = 0f;
                    res.GemProxScore = 0f;
                    res.ProgressUnits = 0f;
                    res.AvgSpeed = speed;
                    res.EndSpeed = speed;
                    res.MinSpeed = speed;
                    res.MaxAbsLat = Mathf.Abs(lateralOffset);
                    res.MinClearanceDist = 999f;
                    res.FirstCmd = Vector2.zero;
                    res.HazardPenalty = 0f;
                    res.PointCount = 0;

                    _simStamp++;
                    int stamp = _simStamp;

                    MpcPhysicsState sim = initState;
                    Vector3 lastCastPos = sim.Pos;
                    Vector3 lastSamplePos = sim.Pos;
                    Vector3 prevPos = sim.Pos;
                    bool hasGround = initHasGround;
                    float groundDist = initGroundDist;
                    Vector3 groundNormal = initGroundNormal;
                    int splineCursor = 0;
                    float t = 0f;
                    float sumSpeed = 0f;
                    int stepCount = 0;
                    float stallPenalty = 0f;
                    float energyLossPenalty = 0f;
                    float latPenalty = 0f;
                    float altPenalty = 0f;
                    float initSpeedSim = initState.Vel.magnitude;
                    float startArc = hasSpline ? _splineArcDist[0] : 0f;
                    float maxArc = startArc;
                    bool firstCmdSet = false;
                    float nextRecordT = 0.24f;
                    float lastGroundRayArc = -50f;
                    float distSinceStart = 0f;
                    bool seekGemActive = (spec.Mode == 2) && (_simGemCount > 0);
                    bool seekGemClusterActive = (spec.Mode == 6) && (_simGemCount > 0);
                    bool seekPwrActive = (spec.Mode == 3) && (_simPwrCount > 0);
                    bool seekHoopActive = (_simHoopCount > 0) && ((spec.Mode == 2 && _simGemCount == 0) || (spec.Mode == 3 && _simPwrCount == 0) || (spec.Mode == 6 && _simGemCount == 0));

                    if (res.Points != null && res.Times != null)
                    {
                        res.Points[0] = sim.Pos;
                        res.Times[0] = 0f;
                        res.PointCount = 1;
                    }

                    float manDurScale = Mathf.Clamp(56f / Mathf.Max(28f, physParams.Maneuverability), 0.90f, 1.38f);
                    // Cap climb-only open-loop duration tighter so slow planes never balloon to +29 deg stalls
                    float climbCap = (spec.OpenLoopCmd.y < -0.50f) ? 1.05f : 1.38f;
                    float olDur = (spec.Mode == 4 || spec.Mode == 5) ? (spec.OpenLoopDur * Mathf.Min(manDurScale, climbCap)) : spec.OpenLoopDur;
                    float st2Dur = (spec.Mode == 5) ? (spec.Stage2Dur * manDurScale) : spec.Stage2Dur;

                    // Roll out physics to horizon (10s)
                    while (t < horizon && !res.Crashed)
                    {
                        float simDt = (t < 1.2f) ? Mathf.Max(0.075f, dtNear) : ((t < 3.0f) ? 0.14f : ((t < 6.0f) ? 0.20f : 0.28f));
                        if (t + simDt > horizon) simDt = horizon - t;

                        // Choose control input for this step (full [-1, 1] authority!)
                        Vector2 cmd;
                        if (spec.Mode == 0 && t < spec.OpenLoopDur)
                        {
                            cmd = prevCmd;
                        }
                        else if (spec.Mode == 4 && t < olDur)
                        {
                            cmd = spec.OpenLoopCmd;
                        }
                        else if (spec.Mode == 5 && t < olDur)
                        {
                            cmd = spec.OpenLoopCmd;
                        }
                        else if (spec.Mode == 5 && t < (olDur + st2Dur))
                        {
                            cmd = spec.Stage2Cmd;
                        }
                        else if (seekHoopActive && t < 5.5f)
                        {
                            // Thread cleanly through the nearest unpassed BirthHoop / FlightHoop ring center!
                            Vector3 hTgt;
                            if (FindNextSimHoop(ref sim, stamp, out hTgt))
                                cmd = ComputeMpcBodySteer(ref sim, hTgt, 0.056f, 0.056f);
                            else
                                cmd = ComputeSplineFollowSteer(ref sim, hasSpline, splineCount, ref splineCursor, followLat, spec.FollowAlt);
                        }
                        else if (seekGemActive && t < 5.2f)
                        {
                            // Grab the nearest reachable yellow Time ribbon (~150u), then return smoothly to the spline!
                            Vector3 gTgt;
                            if (FindNextSimGem(ref sim, stamp, hazardCount, false, out gTgt))
                            {
                                // Bias +0.6u above gem center (still deep inside _collectRange=3.60u!) to skim cleanly over bumps
                                gTgt.y += 0.6f;
                                cmd = ComputeMpcBodySteer(ref sim, gTgt, 0.042f, 0.040f);
                                if (hasSpline)
                                {
                                    float simAgl = sim.Pos.y - _splineFloorY[splineCursor];
                                    if (simAgl < 14f && cmd.y > 0.52f) cmd.y = 0.52f;
                                    // Don't nose-dive steeper than ~-8 deg when already low (< 10u) — slice flat down the ribbon!
                                    if (simAgl < 10f && (sim.Rot * Vector3.forward).y < -0.14f && cmd.y > 0f) cmd.y = 0f;
                                }
                            }
                            else
                                cmd = ComputeSplineFollowSteer(ref sim, hasSpline, splineCount, ref splineCursor, followLat, spec.FollowAlt);
                        }
                        else if (seekGemClusterActive && t < 6.2f)
                        {
                            // Steer toward the densest upcoming Time cluster (~200u), then return smoothly to the spline!
                            Vector3 gTgt;
                            if (FindNextSimGem(ref sim, stamp, hazardCount, true, out gTgt))
                            {
                                gTgt.y += 0.6f;
                                cmd = ComputeMpcBodySteer(ref sim, gTgt, 0.042f, 0.040f);
                                if (hasSpline)
                                {
                                    float simAgl = sim.Pos.y - _splineFloorY[splineCursor];
                                    if (simAgl < 14f && cmd.y > 0.52f) cmd.y = 0.52f;
                                    if (simAgl < 10f && (sim.Rot * Vector3.forward).y < -0.14f && cmd.y > 0f) cmd.y = 0f;
                                }
                            }
                            else
                                cmd = ComputeSplineFollowSteer(ref sim, hasSpline, splineCount, ref splineCursor, followLat, spec.FollowAlt);
                        }
                        else if (seekPwrActive && t < (needKnowledgeGate ? 5.0f : 3.8f))
                        {
                            // Hunt reachable powerups (~180u, prioritizing Knowledge for locked gates, then WILL+)!
                            Vector3 pTgt;
                            if (FindNextSimPowerup(ref sim, stamp, hazardCount, needKnowledgeGate, out pTgt))
                                cmd = needKnowledgeGate
                                    ? ComputeMpcBodySteer(ref sim, pTgt, 0.056f, 0.058f)
                                    : ComputeMpcBodySteer(ref sim, pTgt, 0.044f, 0.042f);
                            else
                                cmd = ComputeSplineFollowSteer(ref sim, hasSpline, splineCount, ref splineCursor, followLat, spec.FollowAlt);
                        }
                        else
                        {
                            cmd = ComputeSplineFollowSteer(ref sim, hasSpline, splineCount, ref splineCursor, followLat, spec.FollowAlt);
                        }

                        if (!firstCmdSet)
                        {
                            res.FirstCmd = cmd;
                            firstCmdSet = true;
                        }

                        // Match real-game command slew for the very first step so rollout matches reality closely
                        Vector2 execCmd = cmd;
                        if (t < 0.08f)
                            execCmd = Vector2.Lerp(prevCmd, cmd, Mathf.Clamp01(simDt * 22f));

                        prevPos = sim.Pos;
                        MpcPhysicsSim.Step(ref sim, ref physParams, execCmd, hasGround, groundDist, groundNormal, simDt);
                        t += simDt;

                        float stepMove = (sim.Pos - prevPos).magnitude;
                        distSinceStart += stepMove;
                        float curSpd = sim.Vel.magnitude;
                        float spdFracSim = curSpd / Mathf.Max(10f, physParams.MaxSpeed);
                        sumSpeed += curSpd;
                        stepCount++;
                        if (curSpd < res.MinSpeed) res.MinSpeed = curSpd;
                        if (spdFracSim < 0.58f)
                            stallPenalty += (0.58f - spdFracSim) * 70f * simDt * (t < 2.2f ? 1.10f : 0.65f);
                        // Anti pitch-pump & low-energy stall guard: heavily penalize nose-up when below cruise speed fraction
                        // (plane-agnostic: works identically for 35 u/s starter planes and 70+ u/s fastest planes!)
                        Vector3 simFwdNow = sim.Rot * Vector3.forward;
                        if (spdFracSim < 0.78f && simFwdNow.y > 0.08f)
                        {
                            float wNow = (t < 1.8f) ? 3.8f : 2.15f;
                            stallPenalty += (0.78f - spdFracSim) * 70f * (simFwdNow.y - 0.08f) * simDt * wNow;
                            // Steep nose-up (> ~16 deg) below 78% maxSpeed rapidly drains energy into a stall
                            if (simFwdNow.y > 0.28f)
                                stallPenalty += (0.82f - spdFracSim) * 95f * (simFwdNow.y - 0.28f) * simDt * (t < 2.0f ? 2.4f : 1.4f);
                        }
                        // Strong extra penalty for climbing while already slow (< 50% maxSpeed)
                        if (spdFracSim < 0.50f && cmd.y < -0.10f && t < 1.0f)
                            stallPenalty += (0.50f - spdFracSim) * 70f * (-cmd.y) * simDt * 3.8f;
                        // Directly discourage actions that lose airspeed / kinetic energy (climb & heavy turn drag)
                        if (curSpd < initSpeedSim)
                        {
                            float dropFrac = (initSpeedSim - curSpd) / Mathf.Max(10f, physParams.MaxSpeed);
                            energyLossPenalty += dropFrac * 70f * simDt * (t < 2.2f ? 1.45f : 0.75f);
                        }
                        if (t < 2.0f && cmd.y < -0.15f && spdFracSim < 0.88f)
                            energyLossPenalty += (-cmd.y - 0.15f) * (1.05f - spdFracSim) * 32f * simDt;
                        if (t < 1.5f && Mathf.Abs(cmd.x) > 0.55f && spdFracSim < 0.76f)
                            energyLossPenalty += (Mathf.Abs(cmd.x) - 0.55f) * (0.90f - spdFracSim) * 45f * simDt;

                        // Update spline cursor & approximate ground height for cushion
                        float curLat = 0f;
                        float approxFloorY = sim.Pos.y - 16f;
                        if (hasSpline && splineCount >= 2)
                        {
                            splineCursor = AdvanceSplineCursor(sim.Pos, splineCount, splineCursor);
                            Vector3 sp = _splinePoints[splineCursor];
                            Vector3 sr = _splineRights[splineCursor];
                            curLat = Vector3.Dot(sim.Pos - sp, sr);
                            float absLat = Mathf.Abs(curLat);
                            if (absLat > res.MaxAbsLat) res.MaxAbsLat = absLat;

                            if (absLat > maxAllowedLat * 0.72f)
                            {
                                float over = absLat - maxAllowedLat * 0.72f;
                                latPenalty += over * simDt * 0.35f;
                                if (absLat > maxAllowedLat)
                                    latPenalty += (absLat - maxAllowedLat) * simDt * 2.15f;
                            }

                            if (_splineArcDist[splineCursor] > maxArc)
                                maxArc = _splineArcDist[splineCursor];
                            approxFloorY = _splineFloorY[splineCursor];
                        }
                        else
                        {
                            maxArc += Vector3.Dot(sim.Pos - prevPos, fwd);
                        }

                        // Refresh ground distance for aerodynamic cushion cheaply (skip far rays unless close to floor)
                        float estAgl = sim.Pos.y - approxFloorY;
                        // Keep plane in the productive canyon band; discourage soaring high when low on time!
                        bool chasingHoop = (_simHoopCount > 0);
                        bool chasingItemLow = (spec.Mode == 2 || spec.Mode == 3 || spec.Mode == 6) && (res.GemsPredicted > 0 || res.GemProxScore > 1.2f || res.PowerupsPredicted > 0 || res.MinWillDist < 18f || chasingHoop || (needKnowledgeGate && res.MinKnowledgeDist < 22f));
                        float ceilH = chasingHoop ? 65f : ((remainingTime < 24f) ? 15.5f : ((remainingTime < 34f) ? 21.5f : 27f));
                        float ceilW = chasingHoop ? 0.15f : ((remainingTime < 24f) ? 3.80f : ((remainingTime < 34f) ? 2.00f : 0.85f));
                        if (estAgl > ceilH && !res.CollectedWill && res.GemsPredicted == 0)
                            altPenalty += (estAgl - ceilH) * simDt * ceilW;
                        else if (estAgl < 6.8f && !res.CollectedWill && !chasingItemLow)
                            altPenalty += (6.8f - estAgl) * simDt * ((remainingTime < 22f) ? (estAgl < 3.5f ? 8.5f : 3.2f) : (estAgl < 3.5f ? 11.5f : 5.2f));
                        else if (estAgl < 2.6f)
                            altPenalty += (2.6f - estAgl) * simDt * 10.0f;
                        else if (estAgl < 4.5f && sim.Vel.y < -4f)
                            altPenalty += (4.5f - estAgl) * simDt * 5.0f;
                        if (t < 2.0f && (distSinceStart - lastGroundRayArc) > 26f)
                        {
                            lastGroundRayArc = distSinceStart;
                            float gd;
                            if (FindClosestValidHit(sim.Pos + Vector3.up * 0.5f, Vector3.down, 42f, 0f, mask, trs, out gd))
                            {
                                hasGround = true;
                                groundDist = Mathf.Max(0f, gd - 0.5f);
                                groundNormal = Vector3.up;
                            }
                            else
                            {
                                hasGround = false;
                                groundDist = 99f;
                                groundNormal = Vector3.up;
                            }
                        }
                        else if (t >= 2.0f)
                        {
                            hasGround = estAgl < 45f;
                            groundDist = Mathf.Max(0f, estAgl);
                            groundNormal = Vector3.up;
                        }

                        // Check predicted collectibles (only within 7.8s) AND hazards every physics step (pure math, zero raycasts!)
                        if (t < 7.8f)
                            CheckSimCollectibles(prevPos, sim.Pos, stamp, ref res, ref sim, physParams.MaxSpeed);
                        if (hazardCount > 0)
                        {
                            for (int hi = 0; hi < hazardCount; hi++)
                            {
                                HazardInfo hz = _hazards[hi];
                                float hzPad = hz.Radius * 1.2f;
                                if (Mathf.Abs(hz.Center.x - sim.Pos.x) > hzPad + 16f || Mathf.Abs(hz.Center.z - sim.Pos.z) > hzPad + 16f) continue;
                                float dSq = PointToSegmentDistSq(hz.Center, prevPos, sim.Pos);
                                if (dSq > hzPad * hzPad) continue;
                                float d = Mathf.Sqrt(dSq);
                                float clr = d - hz.Radius;
                                if (clr < res.MinClearanceDist) res.MinClearanceDist = clr;
                                if (d < hz.Radius)
                                {
                                    float penFrac = 1f - (d / hz.Radius);
                                    float nearBoost = Mathf.Lerp(1.45f, 0.50f, Mathf.Clamp01(t / horizon));
                                    if (hz.IsPlant && d < 12.5f)
                                    {
                                        if (!res.HitHazard) { res.HitHazard = true; res.HazardTime = t; }
                                        // One CarnivorousPlant bite costs -12.0s (~26 Time gems!) — strongly avoid!
                                        res.HazardPenalty = Mathf.Max(res.HazardPenalty, 210f * nearBoost);
                                    }
                                    else
                                    {
                                        float soft = (hz.IsPlant ? 42f : 22f) * (penFrac * penFrac) * nearBoost;
                                        if (soft > res.HazardPenalty) res.HazardPenalty = soft;
                                        if (hz.IsPlant && d < hz.Radius * 0.72f && !res.HitHazard)
                                        {
                                            res.HitHazard = true;
                                            res.HazardTime = t;
                                        }
                                    }
                                }
                            }
                        }

                        // Terrain/Obstacle collision check at adaptive distance checkpoints (fast & seam-safe!)
                        // Use 1.65u near radius (3.3u dia) instead of 2.85u (5.7u dia!) so 3.5-5u AGL Time ribbons
                        // stop false-crashing into flat terrain underneath while walls/trunks remain safely buffered!
                        float castInterval = (t < 2.0f) ? 8.0f : ((t < 4.5f) ? 18f : 38f);
                        float castRadius = (t < 2.0f) ? 1.65f : ((t < 4.5f) ? 1.55f : 1.45f);
                        Vector3 segVec = sim.Pos - lastCastPos;
                        float segLen = segVec.magnitude;
                        if (segLen >= castInterval || t >= horizon - 0.001f)
                        {
                            if (segLen > 0.2f)
                            {
                                Vector3 segDir = segVec / segLen;
                                bool isFirstSeg = (lastCastPos == initState.Pos);
                                float startPad = isFirstSeg ? 0.5f : 0f;
                                float hitDist = 0f;
                                bool segHit = segLen > startPad + 0.1f && FindClosestValidHit(lastCastPos + segDir * startPad, segDir, segLen - startPad, castRadius, mask, trs, out hitDist, isFirstSeg);
                                // Catch close walls (< castRadius) hidden by SphereCast distance==0 + skipZeroDist on segment 1
                                // without false-triggering on flat ground directly underneath.
                                if (!segHit && isFirstSeg && segLen > 0.25f)
                                {
                                    segHit = FindClosestValidHit(lastCastPos, segDir, segLen, 0f, mask, trs, out hitDist, true);
                                    if (segHit) startPad = 0f;
                                }
                                if (segHit)
                                {
                                    res.Crashed = true;
                                    res.CrashTime = t - simDt * 0.5f;
                                    res.CrashPos = lastCastPos + segDir * (startPad + hitDist);
                                    res.CrashNormal = _lastHitNormal;
                                    res.CrashDir = segDir;
                                    res.MinClearanceDist = 0f;
                                    if (res.PointCount < MaxMpcSamples)
                                    {
                                        res.Points[res.PointCount] = res.CrashPos;
                                        res.Times[res.PointCount] = res.CrashTime;
                                        res.PointCount++;
                                    }
                                    break;
                                }
                            }
                            lastCastPos = sim.Pos;
                        }

                        // Record sparse trajectory samples for visualization
                        if (t >= nextRecordT && res.PointCount < MaxMpcSamples)
                        {
                            res.Points[res.PointCount] = sim.Pos;
                            res.Times[res.PointCount] = t;
                            res.PointCount++;
                            lastSamplePos = sim.Pos;
                            nextRecordT += (t < 2.5f) ? 0.25f : ((t < 6.0f) ? 0.38f : 0.50f);
                        }
                    }

                    if (!res.Crashed && res.PointCount < MaxMpcSamples && (sim.Pos - lastSamplePos).sqrMagnitude > 1.0f)
                    {
                        res.Points[res.PointCount] = sim.Pos;
                        res.Times[res.PointCount] = t;
                        res.PointCount++;
                    }

                    res.ProgressUnits = Mathf.Max(0f, maxArc - startArc);
                    res.AvgSpeed = stepCount > 0 ? (sumSpeed / stepCount) : speed;
                    res.EndSpeed = sim.Vel.magnitude;

                    // Time-normalize cumulative running penalties so crashing early (c=0.2s) can NEVER beat
                    // surviving longer (c=5.2s) outside maxAllowedLat/ceilH, and long GEM-RUN rollouts aren't
                    // buried at -1100 by post-gem penalties!
                    float aliveDur = Mathf.Max(0.45f, res.Crashed ? res.CrashTime : t);
                    float penNorm = Mathf.Clamp(4.0f / aliveDur, 0.45f, 3.0f);
                    latPenalty *= penNorm;
                    altPenalty *= penNorm;
                    if (latPenalty > 280f) latPenalty = 280f;
                    if (altPenalty > 200f) altPenalty = 200f;
                    if (stallPenalty > 420f) stallPenalty = 420f;

                    // --- Physics-Based Objective Score ---
                    // Convex time-weighted crash penalty: imminent crashes (< 3s) are catastrophic,
                    // whereas a crisp high-speed canyon line surviving 7.5s beats a stalling sky-climb!
                    bool knowledgeDoorExempt = needKnowledgeGate && res.CollectedKnowledge
                        && (!res.Crashed || res.CrashTime >= 3.2f || (res.CrashTime >= 1.0f && Mathf.Abs(res.CrashNormal.y) < 0.35f));
                    float survScore;
                    if (res.Crashed)
                    {
                        float remFrac = Mathf.Clamp01(1f - res.CrashTime / horizon);
                        survScore = -340f * Mathf.Pow(remFrac, 1.75f) - 18f;
                        // Strongly penalize nose-first impacts into walls/rocks so glancing turns beat head-on dives!
                        if (res.CrashTime < 2.4f)
                        {
                            float headOn = Mathf.Clamp01(-Vector3.Dot(res.CrashDir, res.CrashNormal));
                            survScore -= headOn * 36f * (1f - res.CrashTime / 2.4f);
                        }
                        // Don't let distant (> 4.0s = ~190u!) crashes stop item seekers from grabbing reachable gems/WILL+!
                        else if (res.CrashTime >= 4.0f && (res.CollectedWill || (remainingTime < 22f && res.GemsPredicted >= 3)))
                        {
                            survScore *= 0.35f;
                        }
                        else if (res.CrashTime >= 3.0f && remainingTime < 20f && res.GemsPredicted >= 8)
                        {
                            survScore *= 0.50f;
                        }
                        // Grabbing Knowledge when a locked vertical door blocks the path ahead IS how you clear the crash!
                        // Do NOT exempt sloped canyon walls/floors (|CrashNormal.y| >= 0.35) below 3.2s!
                        if (knowledgeDoorExempt)
                            survScore = 10f;
                    }
                    else
                    {
                        survScore = 24f;
                    }
                    float progScore = res.ProgressUnits * 0.36f;
                    float minSpdThresh = physParams.MaxSpeed * 0.62f;
                    float minSpdPen = (res.MinSpeed < minSpdThresh) ? ((minSpdThresh - res.MinSpeed) * 3.8f) : 0f;
                    float energyScale = 70f / Mathf.Max(20f, physParams.MaxSpeed);
                    // Possibility to collect green WILL+ acceleration item cancels out speed loss penalty!
                    // Exact pickup = 100% cancel; near-miss (5.4u .. 19u) = proportional cancel up to 85%.
                    // Crash-gated so imminent collisions (< 2.8s) never use WILL+ to mask speed loss.
                    float willChance = 0f;
                    if (res.CollectedWill)
                    {
                        willChance = 1.0f;
                    }
                    else if (res.MinWillDist < 19.0f)
                    {
                        willChance = Mathf.Clamp01(Mathf.InverseLerp(19.0f, 5.4f, res.MinWillDist)) * 0.85f;
                    }
                    if (res.Crashed && res.CrashTime < 2.8f)
                        willChance *= Mathf.Clamp01((res.CrashTime - 1.0f) / 1.8f);
                    res.WillCollectChance = willChance;

                    float spdLossScale = 1.0f - willChance;
                    float netSpdDrop = Mathf.Max(0f, initSpeedSim - res.EndSpeed) + Mathf.Max(0f, initSpeedSim - res.AvgSpeed) * 1.25f;
                    // Keep physical stall / min-speed guards active so chasing WILL+ never pitches up into a stall!
                    // Only the speed-loss penalty (energyLossPenalty & netSpdDrop) is cancelled out by WILL+ pickup chance
                    // or faded during imminent crash avoidance (< 3.8s) so a 2.3s dive never beats a 3.2s climb over a ridge!
                    float spdLossCrashScale = (res.Crashed && res.CrashTime < 3.8f)
                        ? Mathf.Clamp01((res.CrashTime - 1.0f) / 2.8f)
                        : 1.0f;
                    float effSpdLossScale = spdLossScale * spdLossCrashScale;
                    float effEnergyLossPen = energyLossPenalty * effSpdLossScale;
                    float energyScore = (res.AvgSpeed * 1.45f + res.EndSpeed * 0.70f - netSpdDrop * 1.65f * effSpdLossScale) * energyScale - stallPenalty - effEnergyLossPen - minSpdPen;
                    // Don't let AvgSpeed / Progress let a 0.7s head-on dive outscore a 0.7s glancing escape turn!
                    if (res.Crashed && res.CrashTime < 2.2f)
                    {
                        float survScale = Mathf.Clamp01(res.CrashTime / 2.2f);
                        if (energyScore > 0f) energyScore *= survScale;
                        progScore *= survScale;
                    }
                    // Smoothly escalate yellow Time particle reward as clock runs down;
                    // below 12s remaining, running out of time IS guaranteed failure so chase ribbons aggressively!
                    float gemUnitVal;
                    float gemCap;
                    if (remainingTime < 12f)
                    {
                        float crit = Mathf.Clamp01(Mathf.InverseLerp(12f, 2f, remainingTime));
                        gemUnitVal = Mathf.Lerp(26f, 42f, crit);
                        gemCap = 1100f;
                    }
                    else if (remainingTime < 22f)
                    {
                        float urg = Mathf.Clamp01(Mathf.InverseLerp(22f, 12f, remainingTime));
                        gemUnitVal = Mathf.Lerp(16f, 26f, urg);
                        gemCap = 720f;
                    }
                    else if (remainingTime < 38f)
                    {
                        float warm = Mathf.Clamp01(Mathf.InverseLerp(38f, 22f, remainingTime));
                        gemUnitVal = Mathf.Lerp(7.5f, 16f, warm);
                        gemCap = 450f;
                    }
                    else
                    {
                        gemUnitVal = Mathf.Lerp(3.5f, 7.5f, timeUrgency);
                        gemCap = 260f;
                    }
                    // Keep strong monotonic incentive from 12 -> 34+ gems so 13 gems NEVER ties with 29 gems at the cap!
                    float fullGems = Mathf.Min(res.GemsPredicted, 20);
                    float extraGems = Mathf.Max(0, res.GemsPredicted - 20);
                    float itemScore = Mathf.Min(gemCap, (fullGems + extraGems * 0.45f) * gemUnitVal);
                    // Soft proximity shaping bonus for near-missed yellow Time gems (gives smooth gradient to pull toward ribbons!)
                    float proxBonus = Mathf.Min(60f, res.GemProxScore * Mathf.Lerp(2.0f, 5.5f, timeUrgency));
                    itemScore += proxBonus;
                    // Strong reward for genuinely flying through BirthHoop / FlightHoop circles!
                    if (res.HoopsPredicted > 0)
                        itemScore += res.HoopsPredicted * 280f;
                    if (res.HoopProxScore > 0f)
                        itemScore += Mathf.Min(110f, res.HoopProxScore * 42f);
                    if (_simHoopCount > 0 && res.MinHoopDist < 34f)
                        itemScore += Mathf.Clamp01(1f - res.MinHoopDist / 34f) * 95f;
                    if (res.CollectedWill) itemScore += 145f;
                    else if (willChance > 0.05f) itemScore += willChance * 72f;
                    int otherPwr = res.PowerupsPredicted - (res.CollectedWill ? 1 : 0);
                    if (otherPwr > 0) itemScore += otherPwr * (res.CollectedKnowledge && needKnowledgeGate ? 680f : 30f);
                    else if (needKnowledgeGate && res.MinKnowledgeDist < 18.0f && (!res.Crashed || res.CrashTime >= 1.0f))
                        itemScore += Mathf.Clamp01(Mathf.InverseLerp(18.0f, 3.8f, res.MinKnowledgeDist)) * ((spec.Mode == 3) ? 320f : 140f);
                    // Never let high gem/item rewards mask an imminent crash (< 4.2s when plenty of time, < 3.0s when low)
                    // or a stalling dive-out (< 42% maxSpeed)! Exception: grabbing Knowledge for a locked gate ahead.
                    float itemSafeCrashT = (remainingTime >= 16f) ? 4.2f : 3.0f;
                    float itemZeroCrashT = (remainingTime >= 16f) ? 2.6f : 1.2f;
                    if (res.Crashed && res.CrashTime < itemSafeCrashT && !knowledgeDoorExempt)
                        itemScore *= Mathf.Clamp01((res.CrashTime - itemZeroCrashT) / (itemSafeCrashT - itemZeroCrashT));
                    float minSpdRatio = res.MinSpeed / Mathf.Max(10f, physParams.MaxSpeed);
                    if (minSpdRatio < 0.42f && !res.CollectedWill)
                        itemScore *= Mathf.Clamp01((minSpdRatio - 0.22f) / 0.20f);
                    float effortPenalty = res.FirstCmd.sqrMagnitude * 1.85f; // Mild anti-whip tie-breaker (full authority still available!)
                    // Anti-reversal damping: prevents violent +0.99 <-> -0.85 S-whipping that saws airspeed down!
                    // Keep 100% emergency dodge authority when c <= 1.8s (or c <= 3.5s when fast).
                    if (!res.Crashed || res.CrashTime > 3.5f)
                    {
                        float revX = Mathf.Abs(res.FirstCmd.x - prevCmd.x);
                        effortPenalty += revX * revX * 14f;
                    }
                    else if (res.CrashTime > 1.8f && speed < physParams.MaxSpeed * 0.65f)
                    {
                        float revX = Mathf.Abs(res.FirstCmd.x - prevCmd.x);
                        effortPenalty += revX * revX * 8f;
                    }
                    float stabBonus = res.Crashed ? 0f : spec.StabilityBonus;

                    float effHazPen = res.HazardPenalty;
                    // When critical on time (< 14s), never abandon a 5+ gem cluster over a distant soft bubble (still respect biting plants!)
                    if (remainingTime < 14f && res.GemsPredicted >= 5 && !res.HitHazard)
                        effHazPen *= 0.40f;
                    res.SurvivalScore = survScore;
                    res.ProgressScore = progScore;
                    res.EnergyScore = energyScore;
                    res.ItemScore = itemScore;
                    res.TotalScore = survScore + progScore + energyScore + itemScore + stabBonus - effHazPen - latPenalty - altPenalty - effortPenalty;

                    if (spec.Mode == 3)
                    {
                        _mpcLastPwrPlanInfo = new Vector3(res.TotalScore, res.CrashTime, res.HazardPenalty);
                        _mpcLastPwrWill = res.CollectedWill ? 1 : 0;
                    }

                    _mpcPlans[pi] = res;
                    _mpcRankedIndices[pi] = pi;

                    if (res.TotalScore > bestScore)
                    {
                        bestScore = res.TotalScore;
                        bestIdx = pi;
                    }
                }

                // Insertion sort ranked indices best -> worst (zero alloc!)
                for (int i = 1; i < MaxMpcPlans; i++)
                {
                    int key = _mpcRankedIndices[i];
                    float keyScore = _mpcPlans[key].TotalScore;
                    int j = i - 1;
                    while (j >= 0 && _mpcPlans[_mpcRankedIndices[j]].TotalScore < keyScore)
                    {
                        _mpcRankedIndices[j + 1] = _mpcRankedIndices[j];
                        j--;
                    }
                    _mpcRankedIndices[j + 1] = key;
                }

                // Hysteresis + minimum commit hold: prevents flipping between nearly-tied plans 50x/sec
                // while still allowing IMMEDIATE emergency takeover for imminent crashes or plant bites!
                int chosenIdx = bestIdx;
                if (_mpcHasValidPlan && _mpcCommittedIdx >= 0 && _mpcCommittedIdx < MaxMpcPlans && _mpcCommittedIdx != bestIdx)
                {
                    MpcPlanResult cur = _mpcPlans[_mpcCommittedIdx];
                    MpcPlanResult chal = _mpcPlans[bestIdx];
                    bool curDanger = (cur.Crashed && cur.CrashTime < 2.2f)
                                  || (cur.Crashed && (!chal.Crashed || chal.CrashTime > cur.CrashTime + 0.45f))
                                  || (cur.HitHazard && cur.HazardTime < 2.2f && !chal.HitHazard);
                    bool bigGemGrab = (remainingTime < 34f) && (!chal.Crashed || chal.CrashTime >= 3.5f) && (chal.GemsPredicted >= cur.GemsPredicted + 5);
                    float margin = (_mpcCommitTimer < 0.45f)
                        ? (cur.Crashed ? 28f : ((cur.GemsPredicted >= 10 && chal.GemsPredicted < cur.GemsPredicted) ? 95f : 55f))
                        : 18f;
                    if (!curDanger && !bigGemGrab && (chal.TotalScore - cur.TotalScore) < margin)
                        chosenIdx = _mpcCommittedIdx;
                }
                if (chosenIdx != _mpcCommittedIdx || !_mpcHasValidPlan)
                {
                    _mpcCommittedIdx = chosenIdx;
                    _mpcCommitTimer = 0f;
                }

                // Clear any stale IsBest flags and mark the committed winner
                for (int i = 0; i < MaxMpcPlans; i++)
                    _mpcPlans[i].IsBest = (i == chosenIdx);
                _mpcBestIdx = chosenIdx;
                _mpcBestCmd = _mpcPlans[chosenIdx].FirstCmd;
                _mpcLastBestCrashTime = _mpcPlans[chosenIdx].CrashTime;
                _mpcHasValidPlan = true;
                _mpcLastReplanMs = (Time.realtimeSinceStartup - tStart) * 1000f;
            }

            // Execute winning plan's FIRST input with FULL responsive authority (NO 0.48 yaw clamp!)
            MpcPlanResult best = _mpcPlans[_mpcBestIdx];
            Vector2 targetCmd = new Vector2(
                Mathf.Clamp(_mpcBestCmd.x, -1f, 1f),
                Mathf.Clamp(_mpcBestCmd.y, -1f, 1f));
            // Instinctive flare ONLY when genuinely sinking fast into terrain with healthy airspeed!
            // Never override level low-AGL gem skimming or slow planes (prevents pulling up into a +27 deg stall!).
            float nosePitchUpDegNow = Mathf.Asin(Mathf.Clamp(trs.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            if (curAgl < 4.5f && vel.y < -9.0f && speed > maxSpd * 0.56f && nosePitchUpDegNow < 6f)
                targetCmd.y = Mathf.Min(targetCmd.y, -0.55f);
            // Hard anti-stall & low-energy recovery (real-aviation: push nose gently down ONLY when open sky ahead!):
            // Never fight a climb plan over a rising canyon wall or mushroom ledge when CENTER crashes within 4.0s!
            bool centerClearAhead = (!_mpcPlans[3].Crashed || _mpcPlans[3].CrashTime > 4.0f);
            bool safeToRecoverEnergy = (!best.Crashed || best.CrashTime > 5.0f) && centerClearAhead;
            if (curAgl < 4.5f && nosePitchUpDegNow > 4f && targetCmd.y < -0.45f && best.CrashTime > 1.2f)
                targetCmd.y = -0.45f;
            if (curAgl > 2.5f && speed < maxSpd * 0.85f && targetCmd.y < -0.68f && best.CrashTime > 1.4f)
                targetCmd.y = -0.68f;
            if (safeToRecoverEnergy && curAgl > 8.5f && nosePitchUpDegNow >= 4f && speed < maxSpd * 0.66f && targetCmd.y < 0.24f)
                targetCmd.y = 0.24f;
            if (safeToRecoverEnergy && curAgl > 5.0f && nosePitchUpDegNow >= 10f && speed < maxSpd * 0.72f && targetCmd.y < 0f)
                targetCmd.y = 0f;
            if (safeToRecoverEnergy && curAgl > 3.5f && nosePitchUpDegNow >= 15f && speed < maxSpd * 0.78f && targetCmd.y < 0f)
                targetCmd.y = 0f;
            if (safeToRecoverEnergy && curAgl > 7.5f && nosePitchUpDegNow >= 18f && speed < maxSpd * 0.76f && targetCmd.y < 0.26f)
                targetCmd.y = 0.26f;
            // Backside-of-power-curve guard: stop ballooning +14 -> +32 deg while slow,
            // gated gently by AGL so we never slam nose-first into a low slide/floor (e.g. Slide_A at 2.1u AGL!).
            if (nosePitchUpDegNow >= 14f && speed < maxSpd * 0.60f && targetCmd.y < 0f)
                targetCmd.y = 0f;
            if (curAgl > 6.5f && nosePitchUpDegNow >= 12f && speed < maxSpd * 0.54f && targetCmd.y < 0.35f)
                targetCmd.y = 0.35f;
            if (curAgl > 5.0f && nosePitchUpDegNow >= 18f && speed < maxSpd * 0.68f && targetCmd.y < 0.32f)
                targetCmd.y = 0.32f;
            if (nosePitchUpDegNow >= 22f && speed < maxSpd * 0.80f && targetCmd.y < 0.38f)
                targetCmd.y = 0.38f;
            bool urgentTurn = best.CrashTime < 2.5f || best.HitHazard || best.CollectedWill || best.Index >= 9;
            float cmdRate = urgentTurn ? 26f : 18f;
            _smoothedCommand = Vector2.Lerp(_lastCommand, targetCmd, Mathf.Clamp01(dt * cmdRate));
            _lastCommand = _smoothedCommand;

            // Map winning plan into legacy telemetry fields for HUD/powerup/GPWS compatibility
            bool emergencyMode = best.CrashTime < 1.1f || (curAgl < 4.5f && vel.y < -8f);
            bool centerOk = best.CrashTime > 2.2f;
            float bestClr = Mathf.Clamp01(best.CrashTime / horizon);
            AutopilotState apState = AutopilotState.Navigate;
            if (best.CrashTime < 1.5f)
                apState = AutopilotState.Escape;
            else if (best.HitHazard || best.HazardPenalty > 15f)
                apState = AutopilotState.AvoidHazard;
            else if (best.Name == "PWR-RUN" || best.CollectedWill)
                apState = AutopilotState.SeekPowerup;
            else if (best.Name == "GEM-RUN" || best.Name == "GEM-CLU" || best.GemsPredicted >= 3)
                apState = AutopilotState.SeekTime;
            else if (best.Name.Contains("SNAP") || best.Name.Contains("SWING") || best.Name.Contains("CLMB") || best.Name.Contains("DIVE") || best.Name.StartsWith("S-") || best.Name == "D->UP")
                apState = AutopilotState.Avoid;

            if (_config.ApStallRecovery.Value && player.physics.stallCoef >= 0.45f && curAgl > 6.5f)
                apState = AutopilotState.StallRecovery;

            // Auto-use held powerups (green WILL+ boost immediately when clear!)
            if (_config.AutopilotEnabled.Value && _config.ApAutoUsePowerups.Value && _playerPowerups != null && heldPowerup != null && !heldPowerup.powerupUsed)
            {
                MaybeUsePowerup(heldPowerup, 0f, centerOk ? 0.85f : 0.25f, curAgl, speedFrac, vel.y, remainingTime, hasTimer, emergencyMode, best.HitHazard);
            }

            // Copy winning trajectory into PathArc for minimal mode
            int arcCopy = Mathf.Min(PathArcPoints, best.PointCount);
            if (arcCopy >= 2)
            {
                for (int i = 0; i < arcCopy; i++)
                {
                    int src = Mathf.RoundToInt((i / (float)(arcCopy - 1)) * (best.PointCount - 1));
                    _pathArc[i] = best.Points[src];
                }
            }

            Vector3 bestDir = fwd;
            if (best.PointCount >= 2)
            {
                Vector3 d = best.Points[Mathf.Min(3, best.PointCount - 1)] - pos;
                if (d.sqrMagnitude > 0.1f) bestDir = d.normalized;
            }
            float yawErr, pitchErr;
            ProjectAngles(bestDir, fwd, right, frameUp, out yawErr, out pitchErr);
            float corYaw, corPitch;
            ProjectAngles(corridorDir, fwd, right, frameUp, out corYaw, out corPitch);

            if (!_config.AutopilotEnabled.Value)
                apState = AutopilotState.Off;

            Plan = new AutopilotPlan
            {
                Valid = true,
                Engaged = _config.AutopilotEnabled.Value,
                State = apState,
                PlanePos = pos,
                PlaneForward = fwd,
                PlaneRight = right,
                PlaneUp = frameUp,
                Velocity = vel,
                Speed = speed,
                LookaheadDist = horizon * Mathf.Max(30f, speed),
                SplinePoints = _splinePoints,
                SplineCount = splineCount,
                HasSpline = hasSpline,
                CorridorTarget = corridorTarget,
                FarCorridorTarget = farCorridorTarget,
                HasBestLane = false,
                BestLaneKnots = _bestLaneKnots,
                BestLaneKnotCount = 0,
                LateralOffset = lateralOffset,
                CorridorTargetYawDeg = corYaw,
                CorridorTargetPitchDeg = corPitch,
                UseMpc = true,
                MpcHorizonSeconds = horizon,
                MpcPlans = _mpcPlans,
                MpcPlanCount = MaxMpcPlans,
                MpcRankedIndices = _mpcRankedIndices,
                MpcBestIndex = _mpcBestIdx,
                MpcBestName = best.Name,
                MpcBestCrashTime = best.CrashTime,
                MpcBestGemsPredicted = best.GemsPredicted,
                MpcBestWillPredicted = best.CollectedWill,
                MpcShowAllScores = _config.ApMpcShowAllScores.Value,
                HasTimeController = hasTimer,
                RemainingTime = remainingTime,
                TimeUrgency = timeUrgency,
                HasTargetGem = hasTargetGem,
                TargetGemPos = targetGemPos,
                TargetGemDist = targetGemDist,
                TargetGemYawDeg = targetGemYawDeg,
                TargetGemPitchDeg = targetGemPitchDeg,
                UrgentTime = urgentTime,
                VisibleGems = _visibleGems,
                VisibleGemCount = visibleGemCount,
                TargetStreamPoints = _targetStreamPoints,
                TargetStreamCount = targetStreamCount,
                TotalTimeGemsAhead = totalTimeGemsAhead,
                TimeGemsCollected = _timeGemsCollected,
                Hazards = _hazards,
                HazardCount = hazardCount,
                NearestHazardDist = nearestHazardDist,
                AvoidingHazard = best.HitHazard,
                Powerups = _powerups,
                PowerupCount = powerupCount,
                HasTargetPowerup = hasTargetPowerup,
                TargetPowerupPos = targetPowerupPos,
                TargetPowerupDist = targetPowerupDist,
                TargetPowerupLabel = targetPowerupLabel,
                TargetPowerupYawDeg = targetPowerupYawDeg,
                TargetPowerupPitchDeg = targetPowerupPitchDeg,
                HeldPowerupLabel = heldLabel,
                PowerupsUsed = _powerupsUsed,
                Hoops = _simHoopPos,
                HoopCount = _simHoopCount,
                Rays = _rays,
                RayCount = 0,
                BestIndex = -1,
                DesiredDir = bestDir,
                SmoothedDir = bestDir,
                PathArc = _pathArc,
                PathArcCount = arcCopy,
                YawErrorDeg = yawErr,
                PitchErrorDeg = pitchErr,
                CommandSteer = _smoothedCommand,
                BestClearance = bestClr,
                CenterClearance = bestClr,
                BestScore = best.TotalScore,
                AgUnits = curAgl,
                StallCoef = player.physics.stallCoef,
                CorridorDist = corridorDist
            };
        }

        private void GatherSimCollectibles(Vector3 planePos, Vector3 fwd, Powerup heldPowerup, float maxDist)
        {
            _simGemCount = 0;
            _simPwrCount = 0;
            _simHoopCount = 0;

            if (_config.ApCollectTimeGems.Value && FiGemsList != null && FiGemPos != null && FiGemOffset != null && _cachedGemGroups != null)
            {
                // Two-pass fill: near gems (<= 260u) ALWAYS get slots first, then mid/far gems up to maxDist!
                float maxDistSq = maxDist * maxDist;
                for (int pass = 0; pass < 2 && _simGemCount < MaxSimGems; pass++)
                {
                    float minSq = (pass == 0) ? 0f : (260f * 260f);
                    float curMaxSq = (pass == 0) ? (260f * 260f) : maxDistSq;
                    for (int g = 0; g < _cachedGemGroups.Length && _simGemCount < MaxSimGems; g++)
                    {
                        Gems group = _cachedGemGroups[g];
                        if (group == null || !group.isActiveAndEnabled || group.type != Gems.Type.Time) continue;
                        IList list = FiGemsList.GetValue(group) as IList;
                        if (list == null) continue;
                        Transform gTrs = group.transform;
                        float gRange = _realGemCollectRange;
                        if (!_loggedGemRange && FiGemsCollectRange != null)
                        {
                            try
                            {
                                PlatformSpecificFloat psf = FiGemsCollectRange.GetValue(group) as PlatformSpecificFloat;
                                if (psf != null)
                                {
                                    float rVal = (float)psf;
                                    if (rVal > 0.5f && rVal < 20f)
                                    {
                                        gRange = rVal;
                                        _realGemCollectRange = rVal;
                                    }
                                }
                            }
                            catch { }
                        }
                        if (!_loggedGemRange && gRange > 0.5f)
                        {
                            _loggedGemRange = true;
                            UnityEngine.Debug.Log("[LifeslideGPWS] AUTOTEST: Exact Gems._collectRange = " + gRange.ToString("F2"));
                        }
                        for (int i = 0; i < list.Count && _simGemCount < MaxSimGems; i++)
                        {
                            object gemObj = list[i];
                            if (gemObj == null) continue;
                            if (FiGemCollected != null && (bool)FiGemCollected.GetValue(gemObj)) continue;
                            if (FiGemFollow != null && (bool)FiGemFollow.GetValue(gemObj)) continue;
                            Vector3 wp = gTrs.TransformPoint((Vector3)FiGemPos.GetValue(gemObj) + (Vector3)FiGemOffset.GetValue(gemObj));
                            Vector3 d = wp - planePos;
                            float dSq = d.sqrMagnitude;
                            if (dSq < minSq || dSq > curMaxSq || Vector3.Dot(d, fwd) < -10f) continue;
                            if (_simGemCount == 0) { _simGemMin = wp; _simGemMax = wp; }
                            else
                            {
                                if (wp.x < _simGemMin.x) _simGemMin.x = wp.x; else if (wp.x > _simGemMax.x) _simGemMax.x = wp.x;
                                if (wp.y < _simGemMin.y) _simGemMin.y = wp.y; else if (wp.y > _simGemMax.y) _simGemMax.y = wp.y;
                                if (wp.z < _simGemMin.z) _simGemMin.z = wp.z; else if (wp.z > _simGemMax.z) _simGemMax.z = wp.z;
                            }
                            _simGemRange[_simGemCount] = gRange;
                            _simGemPos[_simGemCount++] = wp;
                        }
                    }
                }

                // Pre-compute local gem density ONCE per replan (eliminates O(N^2) inner loop inside rollout!)
                for (int i = 0; i < _simGemCount; i++)
                {
                    Vector3 gp = _simGemPos[i];
                    int cnt = 0;
                    for (int j = 0; j < _simGemCount; j++)
                    {
                        if (j == i) continue;
                        Vector3 o = _simGemPos[j];
                        if (Mathf.Abs(o.x - gp.x) > 28f || Mathf.Abs(o.z - gp.z) > 28f || Mathf.Abs(o.y - gp.y) > 28f) continue;
                        if ((o - gp).sqrMagnitude < 28f * 28f)
                        {
                            cnt++;
                            if (cnt >= 12) break;
                        }
                    }
                    _simGemDensity[i] = cnt;
                }
            }

            if (_config.ApCollectPowerups.Value && _cachedPowerups != null)
            {
                float maxDistSq = maxDist * maxDist;
                for (int i = 0; i < _cachedPowerups.Length && _simPwrCount < MaxSimPowerups; i++)
                {
                    Powerup p = _cachedPowerups[i];
                    if (p == null || !p.isActiveAndEnabled || p.powerupUsed || p == heldPowerup) continue;
                    if (FiCollectableCollected != null && (bool)FiCollectableCollected.GetValue(p)) continue;
                    if (FiPowerupCanCollect != null && !(bool)FiPowerupCanCollect.GetValue(p)) continue;
                    Vector3 wp = p.transform.position;
                    Collider col = p.GetComponentInChildren<Collider>();
                    if (col != null) wp = col.bounds.center;
                    Vector3 d = wp - planePos;
                    if (d.sqrMagnitude > maxDistSq || Vector3.Dot(d, fwd) < -8f) continue;
                    if (_simPwrCount == 0) { _simPwrMin = wp; _simPwrMax = wp; }
                    else
                    {
                        if (wp.x < _simPwrMin.x) _simPwrMin.x = wp.x; else if (wp.x > _simPwrMax.x) _simPwrMax.x = wp.x;
                        if (wp.y < _simPwrMin.y) _simPwrMin.y = wp.y; else if (wp.y > _simPwrMax.y) _simPwrMax.y = wp.y;
                        if (wp.z < _simPwrMin.z) _simPwrMin.z = wp.z; else if (wp.z > _simPwrMax.z) _simPwrMax.z = wp.z;
                    }
                    _simPwrPos[_simPwrCount] = wp;
                    _simPwrType[_simPwrCount] = p.type;
                    _simPwrCount++;
                }
            }

            float hoopMaxSq = Mathf.Max(maxDist, 520f);
            hoopMaxSq *= hoopMaxSq;
            if (_cachedBirthHoops != null && _cachedBirthHoops.Length > 0)
            {
                for (int i = 0; i < _cachedBirthHoops.Length && _simHoopCount < MaxSimHoops; i++)
                {
                    BirthHoop bh = _cachedBirthHoops[i];
                    if (bh == null || !bh.isActiveAndEnabled) continue;
                    if (FiBirthHoopPassed != null && (bool)FiBirthHoopPassed.GetValue(bh)) continue;
                    Vector3 hp = bh.transform.position;
                    Collider col = bh.GetComponentInChildren<Collider>();
                    if (col != null) hp = col.bounds.center;
                    Vector3 d = hp - planePos;
                    if (d.sqrMagnitude > hoopMaxSq || Vector3.Dot(d, fwd) < -2f) continue;
                    if (_simHoopCount == 0) { _simHoopMin = hp; _simHoopMax = hp; }
                    else
                    {
                        if (hp.x < _simHoopMin.x) _simHoopMin.x = hp.x; else if (hp.x > _simHoopMax.x) _simHoopMax.x = hp.x;
                        if (hp.y < _simHoopMin.y) _simHoopMin.y = hp.y; else if (hp.y > _simHoopMax.y) _simHoopMax.y = hp.y;
                        if (hp.z < _simHoopMin.z) _simHoopMin.z = hp.z; else if (hp.z > _simHoopMax.z) _simHoopMax.z = hp.z;
                    }
                    _simHoopPos[_simHoopCount] = hp;
                    _simHoopCount++;
                }
            }
            if (_cachedFlightHoops != null && _cachedFlightHoops.Length > 0)
            {
                for (int i = 0; i < _cachedFlightHoops.Length && _simHoopCount < MaxSimHoops; i++)
                {
                    FlightHoop fh = _cachedFlightHoops[i];
                    if (fh == null || !fh.isActiveAndEnabled) continue;
                    if (FiFlightHoopPassed != null && (bool)FiFlightHoopPassed.GetValue(fh)) continue;
                    Vector3 hp = fh.transform.position;
                    Collider col = fh.GetComponentInChildren<Collider>();
                    if (col != null) hp = col.bounds.center;
                    Vector3 d = hp - planePos;
                    if (d.sqrMagnitude > hoopMaxSq || Vector3.Dot(d, fwd) < -2f) continue;
                    if (_simHoopCount == 0) { _simHoopMin = hp; _simHoopMax = hp; }
                    else
                    {
                        if (hp.x < _simHoopMin.x) _simHoopMin.x = hp.x; else if (hp.x > _simHoopMax.x) _simHoopMax.x = hp.x;
                        if (hp.y < _simHoopMin.y) _simHoopMin.y = hp.y; else if (hp.y > _simHoopMax.y) _simHoopMax.y = hp.y;
                        if (hp.z < _simHoopMin.z) _simHoopMin.z = hp.z; else if (hp.z > _simHoopMax.z) _simHoopMax.z = hp.z;
                    }
                    _simHoopPos[_simHoopCount] = hp;
                    _simHoopCount++;
                }
            }
        }

        private bool FindNextSimHoop(ref MpcPhysicsState sim, int stamp, out Vector3 targetPos)
        {
            targetPos = Vector3.zero;
            Vector3 bfwd = sim.Rot * Vector3.forward;
            float bestDistSq = float.MaxValue;
            bool found = false;
            for (int i = 0; i < _simHoopCount; i++)
            {
                if (_simHoopStamp[i] == stamp) continue;
                Vector3 hp = _simHoopPos[i];
                Vector3 toH = hp - sim.Pos;
                float dSq = toH.sqrMagnitude;
                if (dSq < 4f * 4f || dSq > 480f * 480f) continue;
                if (Vector3.Dot(toH, bfwd) < 2f) continue;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    targetPos = hp;
                    found = true;
                }
            }
            return found;
        }

        private bool FindNextSimGem(ref MpcPhysicsState sim, int stamp, int hazardCount, bool preferDenseCluster, out Vector3 targetPos)
        {
            targetPos = Vector3.zero;
            Vector3 bfwd = sim.Rot * Vector3.forward;
            float bestScore = float.MinValue;
            bool found = false;
            float maxD = preferDenseCluster ? 340f : 300f;
            float minDot = preferDenseCluster ? 0.22f : 0.25f;

            for (int i = 0; i < _simGemCount; i++)
            {
                if (_simGemStamp[i] == stamp) continue;
                Vector3 gp = _simGemPos[i];
                Vector3 toG = gp - sim.Pos;
                float dSq = toG.sqrMagnitude;
                if (dSq < 5f * 5f || dSq > maxD * maxD) continue;
                float dist = Mathf.Sqrt(dSq);
                float fDot = Vector3.Dot(toG / dist, bfwd);
                if (fDot < minDot) continue;

                // Don't steer straight into an eating plant's jaws for a gem (1 bite = -12s = ~26 gems!)
                bool inPlant = false;
                for (int hi = 0; hi < hazardCount; hi++)
                {
                    if (_hazards[hi].IsPlant && (gp - _hazards[hi].Center).sqrMagnitude < 12.5f * 12.5f)
                    {
                        inPlant = true;
                        break;
                    }
                }
                if (inPlant) continue;

                float sc;
                if (preferDenseCluster)
                {
                    // Distinct cluster seeker: uses precomputed density to pull toward richest upcoming ribbon
                    // (skips isolated near singletons so GEM-CLU diverges meaningfully from GEM-RUN!)
                    if (dSq < 32f * 32f && _simGemDensity[i] < 4) continue;
                    sc = fDot * 28f + _simGemDensity[i] * 20f - dist * 0.16f;
                }
                else
                {
                    sc = fDot * 52f - dist * 0.48f;
                }
                if (sc > bestScore)
                {
                    bestScore = sc;
                    targetPos = gp;
                    found = true;
                }
            }
            return found;
        }

        private bool HasLockedManualUnlockableAhead(Vector3 planePos, Vector3 fwd)
        {
            if (Unlockable.instances == null || Unlockable.instances.Count == 0) return false;
            for (int i = 0; i < Unlockable.instances.Count; i++)
            {
                Unlockable ul = Unlockable.instances[i];
                if (ul == null || ul.isAutomatic || ul.unlocked) continue;
                Vector3 d = ul.transform.position - planePos;
                if (d.sqrMagnitude <= 450f * 450f && Vector3.Dot(d, fwd) > -10f)
                    return true;
            }
            return false;
        }

        private bool FindNextSimPowerup(ref MpcPhysicsState sim, int stamp, int hazardCount, bool needKnowledge, out Vector3 targetPos)
        {
            targetPos = Vector3.zero;
            Vector3 bfwd = sim.Rot * Vector3.forward;
            float bestScore = float.MinValue;
            bool found = false;

            for (int i = 0; i < _simPwrCount; i++)
            {
                if (_simPwrStamp[i] == stamp) continue;
                Vector3 pp = _simPwrPos[i];
                Vector3 toP = pp - sim.Pos;
                float dSq = toP.sqrMagnitude;
                if (dSq < 5f * 5f || dSq > 250f * 250f) continue;
                float dist = Mathf.Sqrt(dSq);
                float fDot = Vector3.Dot(toP / dist, bfwd);
                if (fDot < 0.38f) continue;

                bool inPlant = false;
                for (int hi = 0; hi < hazardCount; hi++)
                {
                    if (_hazards[hi].IsPlant && (pp - _hazards[hi].Center).sqrMagnitude < 9.5f * 9.5f)
                    {
                        inPlant = true;
                        break;
                    }
                }
                if (inPlant) continue;

                float typeBonus = (_simPwrType[i] == Powerup.PowerupType.Knowledge && needKnowledge) ? 185f
                    : ((_simPwrType[i] == Powerup.PowerupType.Will) ? 85f
                    : ((_simPwrType[i] == Powerup.PowerupType.Leap) ? 35f : 25f));
                float sc = typeBonus + fDot * 45f - dist * 0.38f;
                if (sc > bestScore)
                {
                    bestScore = sc;
                    targetPos = pp;
                    found = true;
                }
            }
            return found;
        }

        private void CheckSimCollectibles(
            Vector3 a, Vector3 b, int stamp, ref MpcPlanResult res, ref MpcPhysicsState sim, float maxSpeed)
        {
            if (_simGemCount > 0)
            {
                const float gPad = 14f;
                if (b.x >= _simGemMin.x - gPad && b.x <= _simGemMax.x + gPad &&
                    b.z >= _simGemMin.z - gPad && b.z <= _simGemMax.z + gPad &&
                    b.y >= _simGemMin.y - gPad && b.y <= _simGemMax.y + gPad)
                {
                    for (int i = 0; i < _simGemCount; i++)
                    {
                        if (_simGemStamp[i] == stamp) continue;
                        Vector3 gp = _simGemPos[i];
                        if (Mathf.Abs(gp.x - b.x) > 13f || Mathf.Abs(gp.z - b.z) > 13f || Mathf.Abs(gp.y - b.y) > 13f) continue;
                        float r = _simGemRange[i] > 0.5f ? _simGemRange[i] : 3.6f;
                        float rOuter = r * 2.8f;
                        float dSq = PointToSegmentDistSq(gp, a, b);
                        if (dSq <= r * r)
                        {
                            _simGemStamp[i] = stamp;
                            res.GemsPredicted++;
                        }
                        else if (dSq <= rOuter * rOuter)
                        {
                            float d = Mathf.Sqrt(dSq);
                            float prox = 1f - (d - r) / (rOuter - r);
                            res.GemProxScore += prox * prox * 0.65f;
                        }
                    }
                }
            }

            if (_simPwrCount > 0)
            {
                const float pPad = 24f;
                if (b.x >= _simPwrMin.x - pPad && b.x <= _simPwrMax.x + pPad &&
                    b.z >= _simPwrMin.z - pPad && b.z <= _simPwrMax.z + pPad &&
                    b.y >= _simPwrMin.y - pPad && b.y <= _simPwrMax.y + pPad)
                {
                    // Match real Powerup trigger radius (~3.6-4.0u) so MPC never grazes 5u past Knowledge or WILL+!
                    const float pwrPickupSq = 3.8f * 3.8f;
                    const float willNearSq = 5.6f * 5.6f;
                    for (int i = 0; i < _simPwrCount; i++)
                    {
                        if (_simPwrStamp[i] == stamp) continue;
                        Vector3 pp = _simPwrPos[i];
                        if (Mathf.Abs(pp.x - b.x) > 22f || Mathf.Abs(pp.z - b.z) > 22f || Mathf.Abs(pp.y - b.y) > 22f) continue;
                        float dSq = PointToSegmentDistSq(pp, a, b);
                        if (_simPwrType[i] == Powerup.PowerupType.Will && dSq < res.MinWillDist * res.MinWillDist)
                            res.MinWillDist = Mathf.Sqrt(dSq);
                        else if (_simPwrType[i] == Powerup.PowerupType.Knowledge && dSq < res.MinKnowledgeDist * res.MinKnowledgeDist)
                            res.MinKnowledgeDist = Mathf.Sqrt(dSq);
                        float hitSq = (_simPwrType[i] == Powerup.PowerupType.Will) ? willNearSq : pwrPickupSq;
                        if (dSq <= hitSq)
                        {
                            _simPwrStamp[i] = stamp;
                            res.PowerupsPredicted++;
                            if (_simPwrType[i] == Powerup.PowerupType.Will)
                            {
                                res.CollectedWill = true;
                                res.MinWillDist = 0f;
                                sim.WillBoostTimer = 2.6f;
                                Vector3 bfwd = sim.Rot * Vector3.forward;
                                sim.Vel = Vector3.ClampMagnitude(sim.Vel + bfwd * 14f, maxSpeed * 1.18f);
                            }
                            else if (_simPwrType[i] == Powerup.PowerupType.Knowledge)
                            {
                                res.CollectedKnowledge = true;
                                res.MinKnowledgeDist = 0f;
                            }
                        }
                    }
                }
            }

            if (_simHoopCount > 0)
            {
                const float hPad = 32f;
                if (b.x >= _simHoopMin.x - hPad && b.x <= _simHoopMax.x + hPad &&
                    b.z >= _simHoopMin.z - hPad && b.z <= _simHoopMax.z + hPad &&
                    b.y >= _simHoopMin.y - hPad && b.y <= _simHoopMax.y + hPad)
                {
                    const float hoopHitSq = 5.5f * 5.5f;
                    const float hoopOuterSq = 30.0f * 30.0f;
                    for (int i = 0; i < _simHoopCount; i++)
                    {
                        if (_simHoopStamp[i] == stamp) continue;
                        Vector3 hp = _simHoopPos[i];
                        if (Mathf.Abs(hp.x - b.x) > 32f || Mathf.Abs(hp.z - b.z) > 32f || Mathf.Abs(hp.y - b.y) > 32f) continue;
                        float dSq = PointToSegmentDistSq(hp, a, b);
                        if (dSq < res.MinHoopDist * res.MinHoopDist)
                            res.MinHoopDist = Mathf.Sqrt(dSq);
                        if (dSq <= hoopHitSq)
                        {
                            _simHoopStamp[i] = stamp;
                            res.HoopsPredicted++;
                            res.MinHoopDist = 0f;
                        }
                        else if (dSq <= hoopOuterSq)
                        {
                            float d = Mathf.Sqrt(dSq);
                            float prox = 1f - (d - 5.5f) / 24.5f;
                            res.HoopProxScore += prox * prox * 0.55f;
                        }
                    }
                }
            }
        }

        private int AdvanceSplineCursor(Vector3 pos, int splineCount, int cursor)
        {
            int best = cursor;
            float bestSq = (pos - _splinePoints[cursor]).sqrMagnitude;
            int end = Mathf.Min(splineCount - 1, cursor + 6);
            for (int i = cursor + 1; i <= end; i++)
            {
                float dSq = (pos - _splinePoints[i]).sqrMagnitude;
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    best = i;
                }
            }
            return best;
        }

        private Vector2 ComputeSplineFollowSteer(
            ref MpcPhysicsState sim, bool hasSpline, int splineCount, ref int cursor, float latOff, float altOff)
        {
            Vector3 target;
            if (hasSpline && splineCount >= 2)
            {
                int lookIdx = Mathf.Min(splineCount - 1, cursor + 5);
                Vector3 sp = _splinePoints[lookIdx];
                Vector3 sr = _splineRights[lookIdx];
                float floorY = _splineFloorY[lookIdx];
                float spd = sim.Vel.magnitude;
                float spdFrac = spd / Mathf.Max(10f, _mpcMaxSpd);
                // Keep speed brisk when slow, and stay inside the Time-gem altitude band (~8-12u) when clock gets low!
                // Preserve SOAR-32 (altOff >= 29f) as an elevated escape option over rock walls/plants.
                float effAlt = (spdFrac < 0.58f && (sim.Pos.y - floorY) > 10f) ? Mathf.Min(altOff, 9.0f) : altOff;
                if (_mpcRemainingTime < 22f)
                    effAlt = (altOff >= 29f) ? Mathf.Min(effAlt, 18.0f) : Mathf.Min(effAlt, 8.5f);
                else if (_mpcRemainingTime < 32f)
                    effAlt = (altOff >= 29f) ? Mathf.Min(effAlt, 22.0f) : Mathf.Min(effAlt, 12.5f);
                float tgtY = Mathf.Max(sp.y + effAlt * 0.30f, floorY + effAlt);
                // Clamp vertical target whip so follower stays smooth instead of +50/-48 deg roller-coasters!
                tgtY = Mathf.Clamp(tgtY, sim.Pos.y - 18f, sim.Pos.y + 15f);
                target = sp + sr * latOff;
                target.y = tgtY;
            }
            else
            {
                target = sim.Pos + (sim.Rot * Vector3.forward) * 75f;
            }
            return ComputeMpcBodySteer(ref sim, target, 0.038f, 0.032f);
        }

        private static Vector2 ComputeMpcBodySteer(ref MpcPhysicsState sim, Vector3 targetWorld, float kpYaw, float kpPitch)
        {
            Vector3 diff = targetWorld - sim.Pos;
            if (diff.sqrMagnitude < 0.01f) return Vector2.zero;
            Vector3 local = Quaternion.Inverse(sim.Rot) * diff.normalized;
            float yawErr = Mathf.Atan2(local.x, Mathf.Max(0.05f, local.z)) * Mathf.Rad2Deg;
            float pitchDownErr = -Mathf.Atan2(local.y, Mathf.Max(0.05f, Mathf.Sqrt(local.x * local.x + local.z * local.z))) * Mathf.Rad2Deg;
            return new Vector2(
                Mathf.Clamp(yawErr * kpYaw, -1f, 1f),
                Mathf.Clamp(pitchDownErr * kpPitch, -1f, 1f));
        }

        private static float PointToSegmentDistSq(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 0.0001f) return (p - a).sqrMagnitude;
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSq);
            Vector3 c = a + ab * t;
            return (p - c).sqrMagnitude;
        }

        private bool FindClosestValidHit(
            Vector3 origin,
            Vector3 direction,
            float maxDistance,
            float radius,
            int layerMask,
            Transform ignoreRoot,
            out float closestDistance,
            bool skipZeroDist = true)
        {
            int count;
            if (radius > 0.01f)
            {
                count = Physics.SphereCastNonAlloc(
                    origin, radius, direction, _hitBuffer, maxDistance, layerMask, QueryTriggerInteraction.Ignore);
            }
            else
            {
                count = Physics.RaycastNonAlloc(
                    origin, direction, _hitBuffer, maxDistance, layerMask, QueryTriggerInteraction.Ignore);
            }

            float best = maxDistance + 1f;
            Vector3 bestNorm = Vector3.up;
            bool found = false;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = _hitBuffer[i];
                if (hit.collider == null) continue;
                if (skipZeroDist && hit.distance <= 0.01f) continue;
                if (ignoreRoot != null && (hit.transform == ignoreRoot || hit.transform.IsChildOf(ignoreRoot))) continue;
                if (hit.distance < best)
                {
                    best = hit.distance;
                    bestNorm = hit.normal.sqrMagnitude > 0.01f ? hit.normal : Vector3.up;
                    found = true;
                }
            }

            if (found) _lastHitNormal = bestNorm;
            closestDistance = best;
            return found;
        }
    }
}
