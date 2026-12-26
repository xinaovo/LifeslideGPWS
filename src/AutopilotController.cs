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
        public const int MaxSplinePoints = 24;
        public const int PathArcPoints = 14;
        public const int MaxVisibleGems = 40;
        public const int MaxStreamPoints = 20;
        public const int MaxHazards = 20;
        public const int MaxPowerups = 16;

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
        private readonly SplineSample _sampleScratch = new SplineSample();

        private readonly Vector3[] _splinePoints = new Vector3[MaxSplinePoints];
        private readonly Vector3[] _splineRights = new Vector3[MaxSplinePoints];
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
        private static readonly MethodInfo MiPlayerPowerupsUse =
            typeof(PlayerPowerups).GetMethod("Use", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // Cached scene object lists (refreshed gently every ~0.25-0.4s)
        private Gems[] _cachedGemGroups = new Gems[0];
        private CarnivorousPlant[] _cachedPlants = new CarnivorousPlant[0];
        private DamageArea[] _cachedDamageAreas = new DamageArea[0];
        private Powerup[] _cachedPowerups = new Powerup[0];
        private float _gemRefreshTimer = 0f;
        private float _hazardRefreshTimer = 0f;
        private float _powerupRefreshTimer = 0f;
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

        public AutopilotController(GpwsConfig config)
        {
            _config = config;
            _overrideDelegate = OnSteerInputOverride;
            _onCollectGemDelegate = OnCollectGem;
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
            _gemRefreshTimer = 0f;
            _hazardRefreshTimer = 0f;
            _powerupRefreshTimer = 0f;
            _timeRefreshTimer = 0f;
            _lockedStream = null;
            _timeController = null;
            _storyVitality = null;
            _timeGemsCollected = 0;
            _powerupsUsed = 0;
            _heldPowerupTimer = 0f;
            _lastHeldPowerup = null;
            Plan = new AutopilotPlan
            {
                SplinePoints = _splinePoints,
                Rays = _rays,
                PathArc = _pathArc,
                VisibleGems = _visibleGems,
                TargetStreamPoints = _targetStreamPoints,
                Hazards = _hazards,
                Powerups = _powerups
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

            // 1. Long-horizon Dreamteck level spline corridor (24 waypoints x 12u = ~288u ahead!)
            int splineCount = SampleCorridorAhead(player, pos, fwd, 12f, out bool hasSpline);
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
            if (_config.ApAvoidHazards.Value)
                hazardCount = GatherHazardsAhead(pos, fwd, lookahead * 1.15f, out nearestHazardDist);

            // 2b. Curved-Spline Multi-Lane Planner (7 lateral x 3 vertical ribbons bending AROUND canyon curves!)
            // Prevents straight-line rays from lured-turning outside bends into cliff walls like Collider 9 / Jungle_D.
            if (hasSpline && splineCount >= 5)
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

            if (_config.ApCollectTimeGems.Value && !lowEnergy)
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
                    // Green accelerate item: fire promptly when clear for a big free speed & time-margin boost!
                    if (centerClearance >= 0.30f && (!emergencyMode || _heldPowerupTimer >= 0.3f))
                        shouldUse = true;
                    break;
                case Powerup.PowerupType.Leap:
                    // Upward leap: fire when low & descending, blocked ahead, or slow
                    if ((agl < 6.5f && velY < -3f) || emergencyMode || speedFrac < 0.48f || hazardAhead || _heldPowerupTimer >= 5.0f)
                        shouldUse = true;
                    break;
                case Powerup.PowerupType.Knowledge:
                    if (!emergencyMode && centerClearance >= 0.50f && _heldPowerupTimer >= 1.8f)
                        shouldUse = true;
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
                if (lat > maxLat) continue;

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
            _gemRefreshTimer -= dt;
            if (_gemRefreshTimer <= 0f)
            {
                _gemRefreshTimer = 0.25f;
                _cachedGemGroups = UnityEngine.Object.FindObjectsOfType<Gems>();
            }

            _hazardRefreshTimer -= dt;
            if (_hazardRefreshTimer <= 0f)
            {
                _hazardRefreshTimer = 0.30f;
                _cachedPlants = UnityEngine.Object.FindObjectsOfType<CarnivorousPlant>();
                _cachedDamageAreas = UnityEngine.Object.FindObjectsOfType<DamageArea>();
            }

            _powerupRefreshTimer -= dt;
            if (_powerupRefreshTimer <= 0f)
            {
                _powerupRefreshTimer = 0.35f;
                _cachedPowerups = UnityEngine.Object.FindObjectsOfType<Powerup>();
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
                    if (lat > maxLat) continue;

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
                _splinePoints[count++] = _sampleScratch.position;

                int safety = 0;
                while (count < MaxSplinePoints && seg != null && safety < 96)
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
                    }

                    seg.Evaluate(pct, _sampleScratch);
                    if (count > 0 && (_sampleScratch.position - _splinePoints[count - 1]).sqrMagnitude < 1.0f)
                        continue;
                    Vector3 sr = Vector3.Cross(Vector3.up, _sampleScratch.forward);
                    if (sr.sqrMagnitude < 0.001f)
                        sr = count > 0 ? _splineRights[count - 1] : Vector3.right;
                    else
                        sr.Normalize();
                    _splinePoints[count] = _sampleScratch.position;
                    _splineRights[count] = sr;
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

        private bool FindClosestValidHit(
            Vector3 origin,
            Vector3 direction,
            float maxDistance,
            float radius,
            int layerMask,
            Transform ignoreRoot,
            out float closestDistance)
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
            bool found = false;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = _hitBuffer[i];
                if (hit.collider == null || hit.distance <= 0.01f) continue;
                if (ignoreRoot != null && (hit.transform == ignoreRoot || hit.transform.IsChildOf(ignoreRoot))) continue;
                if (hit.distance < best)
                {
                    best = hit.distance;
                    found = true;
                }
            }

            closestDistance = best;
            return found;
        }
    }
}
