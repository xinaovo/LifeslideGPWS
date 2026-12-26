using UnityEngine;

namespace LifeslideGPWS
{
    public struct FlightTelemetry
    {
        public bool Valid;
        public float SpeedUnits;
        public float MaxSpeedUnits;
        public float SpeedRatio;
        public float AglUnits;
        public float AglFeet;
        public bool HasGroundBelow;
        public float VerticalSpeedUnits;
        public float VerticalSpeedFpm;
        public float PitchDeg;
        public float BankDeg;
        public float StallCoef;
        public float ForwardImpactDist;
        public float ForwardTtiSeconds;
        public bool HasForwardHit;
        public float AccelSpike;
        public bool OverFire;
        public bool OverWater;
        public bool WithinCushion;
        public string LastTriggerReason;
    }

    public sealed class GpwsEvaluator
    {
        private static readonly int[] AltitudeCalloutsFeet = new int[]
        {
            1000, 500, 400, 300, 200, 100, 50, 40, 30, 20, 10
        };

        private readonly bool[] _calloutArmed = new bool[AltitudeCalloutsFeet.Length];
        private bool _minimumsArmed = false;

        private readonly RaycastHit[] _hitBuffer = new RaycastHit[24];
        private readonly GpwsConfig _config;
        private readonly GpwsAudioEngine _audio;

        private Vector3 _prevVelocity = Vector3.zero;
        private bool _hasPrevVelocity = false;
        private float _prevAglFeet = -1f;
        private float _recentMaxClimbFpm = 0f;
        private float _recentClimbDecayTimer = 0f;
        private float _stallHoldTimer = 0f;
        private float _overspeedHoldTimer = 0f;
        private float _bankHoldTimer = 0f;
        private float _sinkHoldTimer = 0f;
        private float _pullUpHoldTimer = 0f;
        private float _terrainHoldTimer = 0f;
        private float _smoothedAccelSpike = 0f;
        private float _sessionWarmupTimer = 0f;

        public FlightTelemetry Current { get; private set; }

        public GpwsEvaluator(GpwsConfig config, GpwsAudioEngine audio)
        {
            _config = config;
            _audio = audio;
            Reset();
        }

        public void Reset()
        {
            _hasPrevVelocity = false;
            _prevVelocity = Vector3.zero;
            _prevAglFeet = -1f;
            _recentMaxClimbFpm = 0f;
            _recentClimbDecayTimer = 0f;
            _stallHoldTimer = 0f;
            _overspeedHoldTimer = 0f;
            _bankHoldTimer = 0f;
            _sinkHoldTimer = 0f;
            _pullUpHoldTimer = 0f;
            _terrainHoldTimer = 0f;
            _smoothedAccelSpike = 0f;
            _sessionWarmupTimer = 2.5f;
            for (int i = 0; i < _calloutArmed.Length; i++)
                _calloutArmed[i] = false;
            _minimumsArmed = false;
            Current = default(FlightTelemetry);
        }

        public void Evaluate(PlayerController player, float dt)
        {
            if (player == null || player.physics == null || player.trs == null || dt <= 0.0001f)
            {
                Current = default(FlightTelemetry);
                return;
            }

            if (_sessionWarmupTimer > 0f)
                _sessionWarmupTimer -= dt;

            PlayerPhysics phys = player.physics;
            Transform trs = player.trs;
            Vector3 pos = trs.position;
            Vector3 vel = phys.velocity;
            float speed = phys.magnitude;
            if (speed < 0.01f)
                speed = vel.magnitude;

            float maxSpeed = (player.stats != null && player.stats.maxSpeed > 0.1f) ? player.stats.maxSpeed : 20f;
            float ftPerUnit = Mathf.Max(0.1f, _config.FeetPerUnit.Value);
            int mask = player.collisionMask.value;
            if (mask == 0)
                mask = ~0;

            // 1. Radio Altimeter (straight down raycast, ignoring player's own colliders)
            float aglUnits = 999f;
            bool hasGround = FindClosestValidHit(pos, Vector3.down, 500f, 0f, mask, trs, out aglUnits);
            if (!hasGround && player.hasGroundUnderneath)
            {
                aglUnits = player.groundHit.distance;
                hasGround = true;
            }
            float aglFeet = hasGround ? Mathf.Max(0f, aglUnits * ftPerUnit) : 9999f;

            // 2. Forward TAWS/EGPWS collision prediction (tighter, calmer cone along flight path)
            Vector3 fwdDir = speed > 0.5f ? (vel / speed) : trs.forward;
            float probeRadius = Mathf.Clamp(_config.ForwardProbeRadius.Value, 0.1f, 4.0f);
            float maxFwdDist = Mathf.Clamp(_config.ForwardMaxDistance.Value, 15f, 300f);

            float bestFwdDist = maxFwdDist + 1f;
            bool hasFwdHit = false;

            // Center flight-path probe (spherecast)
            float d;
            if (FindClosestValidHit(pos + fwdDir * (probeRadius + 0.8f), fwdDir, maxFwdDist, probeRadius, mask, trs, out d))
            {
                float adj = d + probeRadius + 0.8f;
                if (adj < bestFwdDist) { bestFwdDist = adj; hasFwdHit = true; }
            }

            // Gentle pitch-down probe (+4 deg) to catch steep approaching slopes without nagging flat ground
            Vector3 downDir = (Quaternion.AngleAxis(4f, trs.right) * fwdDir).normalized;
            if (FindClosestValidHit(pos + downDir * 1.0f, downDir, maxFwdDist * 0.75f, probeRadius * 0.5f, mask, trs, out d))
            {
                float adj = d + 1.0f;
                if (adj < bestFwdDist) { bestFwdDist = adj; hasFwdHit = true; }
            }

            // Narrow left/right probes (+/-3.5 deg) so canyon walls you pass safely don't trigger alerts
            Vector3 leftDir = (Quaternion.AngleAxis(-3.5f, Vector3.up) * fwdDir).normalized;
            Vector3 rightDir = (Quaternion.AngleAxis(3.5f, Vector3.up) * fwdDir).normalized;
            if (FindClosestValidHit(pos + leftDir * 1.0f, leftDir, maxFwdDist * 0.6f, 0f, mask, trs, out d))
            {
                float adj = d + 1.0f;
                if (adj < bestFwdDist) { bestFwdDist = adj; hasFwdHit = true; }
            }
            if (FindClosestValidHit(pos + rightDir * 1.0f, rightDir, maxFwdDist * 0.6f, 0f, mask, trs, out d))
            {
                float adj = d + 1.0f;
                if (adj < bestFwdDist) { bestFwdDist = adj; hasFwdHit = true; }
            }

            float tti = (hasFwdHit && speed > 0.5f) ? (bestFwdDist / speed) : 99f;

            // 3. Vertical speed & acceleration spike (windshear)
            float vsUnits = vel.y;
            float vsFpm = vsUnits * ftPerUnit * 60f;
            float accelSpike = 0f;
            if (_hasPrevVelocity)
            {
                Vector3 dv = (vel - _prevVelocity) / dt;
                accelSpike = dv.magnitude;
            }
            _prevVelocity = vel;
            _hasPrevVelocity = true;
            _smoothedAccelSpike = Mathf.Lerp(_smoothedAccelSpike, accelSpike, Mathf.Clamp01(dt * 8f));

            // Track recent climb for Mode 3 DON'T SINK
            if (vsFpm > 650f)
            {
                _recentMaxClimbFpm = Mathf.Max(_recentMaxClimbFpm, vsFpm);
                _recentClimbDecayTimer = 4.0f;
            }
            else if (_recentClimbDecayTimer > 0f)
            {
                _recentClimbDecayTimer -= dt;
                if (_recentClimbDecayTimer <= 0f)
                    _recentMaxClimbFpm = 0f;
            }

            Current = new FlightTelemetry
            {
                Valid = true,
                SpeedUnits = speed,
                MaxSpeedUnits = maxSpeed,
                SpeedRatio = speed / maxSpeed,
                AglUnits = hasGround ? aglUnits : -1f,
                AglFeet = aglFeet,
                HasGroundBelow = hasGround,
                VerticalSpeedUnits = vsUnits,
                VerticalSpeedFpm = vsFpm,
                PitchDeg = phys.pitchAngle,
                BankDeg = phys.modelTiltAngle,
                StallCoef = phys.stallCoef,
                ForwardImpactDist = hasFwdHit ? bestFwdDist : -1f,
                ForwardTtiSeconds = tti,
                HasForwardHit = hasFwdHit,
                AccelSpike = _smoothedAccelSpike,
                OverFire = player.overFire,
                OverWater = player.overWater,
                WithinCushion = player.withinCushion,
                LastTriggerReason = _audio.ActiveText
            };

            // Do not fire alerts during spawn/respawn warmup or when nearly stationary
            if (_sessionWarmupTimer > 0f || speed < _config.MinSpeedForAlerts.Value)
            {
                _prevAglFeet = hasGround ? aglFeet : -1f;
                return;
            }

            // Ignore gentle ground-skimming inside Lifeslide's aerodynamic cushion unless diving sharply
            bool benignSkim = player.withinCushion && vsFpm > -900f;

            // --- Priority 1: Forward Terrain Collision (PULL UP / TERRAIN TERRAIN) ---
            if (_config.EnableTerrainWarnings.Value)
            {
                bool pullingUp = vsFpm > 800f;
                bool pullUpCond = hasFwdHit && !benignSkim && tti <= _config.PullUpTtiSeconds.Value && !pullingUp;
                _pullUpHoldTimer = pullUpCond ? _pullUpHoldTimer + dt : 0f;

                if (_pullUpHoldTimer >= 0.18f)
                {
                    _audio.TryTrigger("pull_up", "PULL UP", AlertPriority.PullUp, AlertSeverity.Warning, 2.0f);
                }
                else
                {
                    bool terrainCond = hasFwdHit && !benignSkim && tti <= _config.TerrainTtiSeconds.Value && vsFpm < -250f;
                    _terrainHoldTimer = terrainCond ? _terrainHoldTimer + dt : 0f;
                    if (_terrainHoldTimer >= 0.28f)
                    {
                        _audio.TryTrigger("terrain_terrain", "TERRAIN, TERRAIN", AlertPriority.TerrainTerrain, AlertSeverity.Warning, 3.0f);
                    }
                    else if (hasGround && !benignSkim && aglFeet <= _config.TooLowAglFeet.Value && vsFpm <= -(_config.SinkRateFpm.Value * 0.78f))
                    {
                        _audio.TryTrigger("too_low_terrain", "TOO LOW, TERRAIN", AlertPriority.TooLowTerrain, AlertSeverity.Caution, 3.4f);
                    }
                    else if (hasFwdHit && !benignSkim && tti <= (_config.TerrainTtiSeconds.Value * 1.25f) && vsFpm < -1200f)
                    {
                        _audio.TryTrigger("caution_terrain", "CAUTION, TERRAIN", AlertPriority.CautionTerrain, AlertSeverity.Caution, 4.0f);
                    }
                }
            }

            // --- Priority 2: Stall Warning ---
            if (_config.EnableStallWarning.Value)
            {
                bool stallCond = phys.stallCoef >= _config.StallCoefThreshold.Value && !player.withinCushion;
                _stallHoldTimer = stallCond ? _stallHoldTimer + dt : 0f;
                if (_stallHoldTimer >= 0.50f)
                {
                    _audio.TryTrigger("stall", "STALL", AlertPriority.Stall, AlertSeverity.Warning, 3.2f);
                }
            }

            // --- Priority 3: Windshear ---
            if (_config.EnableWindshear.Value && _smoothedAccelSpike >= _config.WindshearAccelThreshold.Value && aglFeet < 600f)
            {
                _audio.TryTrigger("windshear", "WINDSHEAR", AlertPriority.Windshear, AlertSeverity.Warning, 4.0f);
            }

            // --- Priority 4: Fire Warning (Lifeslide overFire bonus) ---
            if (_config.EnableFireWarning.Value && player.overFire)
            {
                _audio.TryTrigger("fire", "CAUTION, FIRE", AlertPriority.Fire, AlertSeverity.Warning, 4.2f);
            }

            // --- Priority 5: Mode 1 Sink Rate ---
            if (_config.EnableSinkRate.Value)
            {
                float altFactor = Mathf.Clamp(aglFeet / 260f, 0.85f, 1.6f);
                bool sinkCond = hasGround && !benignSkim && aglFeet < 600f && aglFeet > 35f && vsFpm <= -(_config.SinkRateFpm.Value * altFactor);
                _sinkHoldTimer = sinkCond ? _sinkHoldTimer + dt : 0f;
                if (_sinkHoldTimer >= 0.55f)
                {
                    _audio.TryTrigger("sink_rate", "SINK RATE", AlertPriority.SinkRate, AlertSeverity.Caution, 3.6f);
                }
            }

            // --- Priority 6: Mode 3 Don't Sink ---
            if (_config.EnableDontSink.Value && hasGround && !benignSkim)
            {
                if (_recentMaxClimbFpm >= 900f && aglFeet < 200f && aglFeet > 35f && vsFpm < -1200f)
                {
                    _audio.TryTrigger("dont_sink", "DON'T SINK", AlertPriority.DontSink, AlertSeverity.Caution, 4.0f);
                }
            }

            // --- Priority 7: Overspeed ---
            if (_config.EnableOverspeed.Value)
            {
                bool osCond = (speed / maxSpeed) >= _config.OverspeedRatio.Value;
                _overspeedHoldTimer = osCond ? _overspeedHoldTimer + dt : 0f;
                if (_overspeedHoldTimer >= 0.60f)
                {
                    _audio.TryTrigger("overspeed", "OVERSPEED", AlertPriority.Overspeed, AlertSeverity.Caution, 3.6f);
                }
            }

            // --- Priority 8: Bank Angle ---
            if (_config.EnableBankAngle.Value)
            {
                bool bankCond = hasGround && !benignSkim && aglFeet <= _config.BankAngleMaxAglFeet.Value && Mathf.Abs(phys.modelTiltAngle) >= _config.BankAngleDeg.Value;
                _bankHoldTimer = bankCond ? _bankHoldTimer + dt : 0f;
                if (_bankHoldTimer >= 0.55f)
                {
                    _audio.TryTrigger("bank_angle", "BANK ANGLE", AlertPriority.BankAngle, AlertSeverity.Caution, 3.8f);
                }
            }

            // --- Priority 9: Mode 6 Radio Altimeter Callouts & Minimums ---
            if (hasGround)
            {
                bool descending = vsFpm < -280f;
                if (_config.EnableMinimums.Value)
                {
                    float minFt = _config.MinimumsFeet.Value;
                    if (aglFeet > minFt * 1.35f)
                        _minimumsArmed = true;
                    else if (_minimumsArmed && descending && aglFeet <= minFt && (_prevAglFeet < 0f || _prevAglFeet > minFt))
                    {
                        _minimumsArmed = false;
                        _audio.TryTrigger("minimums", "MINIMUMS", AlertPriority.Altitude, AlertSeverity.Info, 4.0f);
                    }
                }

                if (_config.EnableAltitudeCallouts.Value)
                {
                    for (int i = 0; i < AltitudeCalloutsFeet.Length; i++)
                    {
                        int thresh = AltitudeCalloutsFeet[i];
                        float rearm = thresh * 1.35f + 10f;
                        if (aglFeet >= rearm)
                        {
                            _calloutArmed[i] = true;
                        }
                        else if (_calloutArmed[i] && descending && aglFeet <= thresh && (_prevAglFeet < 0f || _prevAglFeet > thresh))
                        {
                            _calloutArmed[i] = false;
                            for (int j = 0; j < i; j++)
                                _calloutArmed[j] = false;
                            _audio.TryTrigger(
                                "alt_" + thresh,
                                thresh.ToString() + " FT",
                                AlertPriority.Altitude,
                                AlertSeverity.Info,
                                1.2f);
                            break;
                        }
                    }
                }
                _prevAglFeet = aglFeet;
            }
            else
            {
                _prevAglFeet = -1f;
            }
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
                if (hit.collider == null || hit.distance <= 0.01f)
                    continue;
                if (ignoreRoot != null && (hit.transform == ignoreRoot || hit.transform.IsChildOf(ignoreRoot)))
                    continue;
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
