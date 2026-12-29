using System;
using System.Reflection;
using UnityEngine;

namespace LifeslideGPWS
{
    public struct MpcPlanResult
    {
        public string Name;
        public int Index;
        public bool IsBest;
        public bool Crashed;
        public float CrashTime;
        public Vector3 CrashPos;
        public Vector3 CrashNormal;
        public Vector3 CrashDir;
        public bool HitHazard;
        public float HazardTime;
        public int GemsPredicted;
        public int PowerupsPredicted;
        public int HoopsPredicted;
        public float MinHoopDist;
        public float HoopProxScore;
        public bool CollectedWill;
        public bool CollectedKnowledge;
        public float MinKnowledgeDist;
        public float MinWillDist;
        public float WillCollectChance;
        public float GemProxScore;
        public float ProgressUnits;
        public float AvgSpeed;
        public float EndSpeed;
        public float MinSpeed;
        public float MaxAbsLat;
        public float MinClearanceDist;
        public Vector2 FirstCmd;
        public float TotalScore;
        public float SurvivalScore;
        public float ProgressScore;
        public float EnergyScore;
        public float ItemScore;
        public float HazardPenalty;
        public Vector3[] Points;
        public float[] Times;
        public int PointCount;
    }

    public struct MpcPhysicsParams
    {
        public float Mass;
        public float Drag;
        public float Gravity;
        public float GravityWeight;
        public float MultipliedLift;
        public float LiftPercentStat;
        public float MaxSpeed;
        public float MaxLiftSpeed;
        public float AirFriction;
        public float Maneuverability;
        public float CushionForce;
        public float AidCushionForce;
        public float CushionForceMultiplier;
        public float CushionHeight;
        public float LiftMultiplier;
        public float CompressionBoost;
        public float FlightAssistCompressionBoost;
        public float CushionPercentOverride;
        public bool UseFlightAssist;
        public bool RestrictPitch;
        public float PitchRestriction;
        public float PitchRestrictionSmoothness;

        public AnimationCurve SpeedPickupCurve;
        public AnimationCurve SpeedAlignCurve;
        public AnimationCurve TakeoffCurve;
        public AnimationCurve CushionLevelCurve;
        public AnimationCurve FlightAssistCushionCurve;
        public PlatformSpecificCurve CushionCurve;
    }

    public struct MpcPhysicsState
    {
        public Vector3 Pos;
        public Vector3 Vel;
        public Quaternion Rot;
        public Vector3 NormalVectorDamped;
        public Vector3 IdealNormalVector;
        public Vector3 NormalVectorMoveVel;
        public float CushionPercent;
        public float CushionPercentMove;
        public float CushionPercentLerp;
        public float GroundAlign;
        public float GroundTiltDot;
        public float LiftPercent;
        public float StallCorrection;
        public float UpDot;
        public float ForwardDot;
        public float WillBoostTimer;
    }

    /// <summary>
    /// Exact zero-allocation forward simulator mirroring Lifeslide's PlayerPhysics::FixedUpdate,
    /// CalculateCushion, HandleRotation, HandleVelocity, and GetVelocity equations.
    /// </summary>
    public static class MpcPhysicsSim
    {
        private static readonly BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static readonly FieldInfo FiNormalDamped = typeof(PlayerPhysics).GetField("_normalVectorDamped", BF);
        private static readonly FieldInfo FiIdealNormal = typeof(PlayerPhysics).GetField("_idealNormalVector", BF);
        private static readonly FieldInfo FiNormalMoveVel = typeof(PlayerPhysics).GetField("_normalVectorMoveVelocity", BF);
        private static readonly FieldInfo FiMultipliedLift = typeof(PlayerPhysics).GetField("_multipliedLift", BF);
        private static readonly FieldInfo FiLiftPercent = typeof(PlayerPhysics).GetField("_liftPercent", BF);
        private static readonly FieldInfo FiStallCorrection = typeof(PlayerPhysics).GetField("_stallCorrection", BF);
        private static readonly FieldInfo FiCushionPercent = typeof(PlayerPhysics).GetField("_cushionPercent", BF);
        private static readonly FieldInfo FiCushionPercentMove = typeof(PlayerPhysics).GetField("cushionPercentMove", BF);
        private static readonly FieldInfo FiCushionPercentLerp = typeof(PlayerPhysics).GetField("cushionPercentLerp", BF);
        private static readonly FieldInfo FiGroundAlign = typeof(PlayerPhysics).GetField("groundAlign", BF);
        private static readonly FieldInfo FiGroundTiltDot = typeof(PlayerPhysics).GetField("_groundTildDot", BF);
        private static readonly FieldInfo FiUpDot = typeof(PlayerPhysics).GetField("_upDot", BF);
        private static readonly FieldInfo FiForwardDot = typeof(PlayerPhysics).GetField("_forwardDot", BF);
        private static readonly FieldInfo FiGameSettings = typeof(PlayerPhysics).GetField("_gameSettings", BF);
        private static readonly PropertyInfo PiGameplaySettings = typeof(GameSettings).GetProperty("gameplaySettings", BF);
        private static readonly PropertyInfo PiUseFlightAssist = typeof(GameplaySettings).GetProperty("useFlightAssist", BF);

        public static void CaptureLiveState(PlayerController player, out MpcPhysicsParams p, out MpcPhysicsState s)
        {
            PlayerPhysics phys = player.physics;
            PlayerStats stats = player.stats;
            PlaneDefinition def = player.definition;
            Rigidbody rb = phys.rigidbodyComponent;

            p = default(MpcPhysicsParams);
            p.Mass = (rb != null && rb.mass > 0.05f) ? rb.mass : 1f;
            p.Drag = (rb != null) ? Mathf.Max(0f, rb.drag) : 0f;
            p.Gravity = phys.gravity;
            p.GravityWeight = phys.gravityWeight;
            p.LiftPercentStat = (stats != null) ? stats.liftPercent : 0.5f;
            p.MaxSpeed = (stats != null && stats.maxSpeed > 5f) ? stats.maxSpeed : 70f;
            p.MaxLiftSpeed = (def != null && def.maxLiftSpeed > 1f) ? def.maxLiftSpeed : 32f;
            p.AirFriction = (stats != null) ? stats.airFriction : 0.08f;
            p.Maneuverability = (stats != null) ? stats.maneuverability : 75f;
            p.CushionForce = (stats != null) ? stats.cushionForce : 4f;
            p.AidCushionForce = (stats != null) ? stats.aidCushionForce : 2f;
            p.CushionForceMultiplier = phys.cushionForceMultiplier;
            p.CushionHeight = phys.cushionHeight;
            p.LiftMultiplier = phys.liftMultiplier;
            p.CompressionBoost = phys.compressionBoost;
            p.FlightAssistCompressionBoost = phys.flightAssistCompressionBoost;
            p.CushionPercentOverride = phys.cushionPercentOverride;
            p.RestrictPitch = (bool)phys.restrictPitch;
            p.PitchRestriction = (stats != null) ? stats.pitchRestriction : 60f;
            p.PitchRestrictionSmoothness = phys.pitchRestrictionSmoothness;

            float baseLift = (stats != null) ? stats.lift : 1.0f;
            float reflLift = ReadFloat(FiMultipliedLift, phys, baseLift * p.LiftMultiplier);
            p.MultipliedLift = (reflLift > 0.001f) ? reflLift : (baseLift * p.LiftMultiplier);

            p.SpeedPickupCurve = phys.speedPickupCurve;
            p.SpeedAlignCurve = phys.speedAlignCurve;
            p.TakeoffCurve = phys.takeoffCurve;
            p.CushionLevelCurve = phys.cushionLevelCurve;
            p.FlightAssistCushionCurve = phys.flightAssistCushionCurve;
            p.CushionCurve = phys.cushionCurve;

            p.UseFlightAssist = false;
            try
            {
                if (FiGameSettings != null && PiGameplaySettings != null && PiUseFlightAssist != null)
                {
                    object gs = FiGameSettings.GetValue(phys);
                    if (gs != null)
                    {
                        object gp = PiGameplaySettings.GetValue(gs, null);
                        if (gp != null)
                            p.UseFlightAssist = (bool)PiUseFlightAssist.GetValue(gp, null);
                    }
                }
            }
            catch { }

            s = default(MpcPhysicsState);
            s.Pos = (rb != null) ? rb.position : player.trs.position;
            s.Vel = (rb != null) ? rb.velocity : phys.velocity;
            s.Rot = (rb != null) ? rb.rotation : player.trs.rotation;
            s.NormalVectorDamped = ReadVec3(FiNormalDamped, phys, Vector3.up);
            if (s.NormalVectorDamped.sqrMagnitude < 0.01f) s.NormalVectorDamped = Vector3.up;
            s.IdealNormalVector = ReadVec3(FiIdealNormal, phys, Vector3.up);
            if (s.IdealNormalVector.sqrMagnitude < 0.01f) s.IdealNormalVector = Vector3.up;
            s.NormalVectorMoveVel = ReadVec3(FiNormalMoveVel, phys, Vector3.zero);
            s.CushionPercent = ReadFloat(FiCushionPercent, phys, phys.cushionPercent);
            s.CushionPercentMove = ReadFloat(FiCushionPercentMove, phys, s.CushionPercent);
            s.CushionPercentLerp = ReadFloat(FiCushionPercentLerp, phys, s.CushionPercent);
            s.GroundAlign = ReadFloat(FiGroundAlign, phys, 1f);
            s.GroundTiltDot = ReadFloat(FiGroundTiltDot, phys, 1f);
            s.LiftPercent = ReadFloat(FiLiftPercent, phys, phys.liftPercent);
            s.StallCorrection = ReadFloat(FiStallCorrection, phys, phys.stallCorrection);
            s.UpDot = ReadFloat(FiUpDot, phys, Vector3.Dot(s.Rot * Vector3.up, Vector3.up));
            s.ForwardDot = ReadFloat(FiForwardDot, phys, Vector3.Dot(s.Rot * Vector3.forward, Vector3.up));
            s.WillBoostTimer = 0f;
        }

        public static void Step(
            ref MpcPhysicsState s,
            ref MpcPhysicsParams p,
            Vector2 steer,
            bool hasGround,
            float groundDist,
            Vector3 groundNormal,
            float dt)
        {
            if (dt <= 0.0001f) return;

            float invMass = 1f / p.Mass;
            Vector3 rbUp = s.Rot * Vector3.up;
            Vector3 rbRight = s.Rot * Vector3.right;
            Vector3 rbForward = s.Rot * Vector3.forward;
            Quaternion invRot = Quaternion.Inverse(s.Rot);

            // --- CalculateCushion ---
            s.CushionPercent = 0f;
            float cushionH = p.CushionHeight * s.LiftPercent;
            if (hasGround && cushionH > 0.01f && groundDist < cushionH)
            {
                float inv = Mathf.InverseLerp(cushionH, 0f, groundDist);
                float gDot = Mathf.Clamp01(Vector3.Dot(groundNormal, rbUp));
                s.GroundAlign = p.CushionLevelCurve != null ? p.CushionLevelCurve.Evaluate(gDot) : gDot;
                if (inv > 0f)
                {
                    float cVal = p.CushionCurve != null ? p.CushionCurve.Evaluate(inv) : inv;
                    s.CushionPercent = cVal * s.GroundAlign;
                }
            }
            s.CushionPercentMove = Mathf.MoveTowards(s.CushionPercentMove, s.CushionPercent, dt * 4f);
            s.CushionPercentLerp = Mathf.Lerp(s.CushionPercentLerp, s.CushionPercentMove, Mathf.Clamp01(dt * 5f));

            Vector3 localG = invRot * groundNormal;
            localG.z = 0f;
            if (localG.sqrMagnitude > 0.0001f) localG.Normalize();
            else localG = Vector3.up;
            Vector3 tiltedG = s.Rot * localG;
            s.GroundTiltDot = Vector3.Dot(tiltedG, Vector3.up);
            if (hasGround && groundDist < cushionH && s.GroundTiltDot < 0.95f && s.GroundTiltDot >= 0.5f)
                s.IdealNormalVector = Vector3.Slerp(Vector3.up, tiltedG, Mathf.Clamp01(s.CushionPercentLerp * 3f));
            else
                s.IdealNormalVector = Vector3.up;

            // --- Lift percent ---
            Vector3 localVel = invRot * s.Vel;
            if (p.TakeoffCurve != null && p.MaxLiftSpeed > 0.1f)
                s.LiftPercent = p.TakeoffCurve.Evaluate(localVel.z / p.MaxLiftSpeed);
            else
                s.LiftPercent = Mathf.Clamp01(localVel.z / Mathf.Max(1f, p.MaxLiftSpeed));

            // --- HandleRotation ---
            float steerX = Mathf.Clamp(steer.x, -1f, 1f);
            float steerY = Mathf.Clamp(steer.y, -1f, 1f);

            Quaternion yawQ = Quaternion.AngleAxis(steerX * p.Maneuverability * dt, rbUp);
            Quaternion pitchQ = Quaternion.AngleAxis(steerY * p.Maneuverability * dt, rbRight);

            float cushionCompression = 0f;
            if (s.CushionPercent > 0f)
            {
                Vector3 vNormPre = s.Vel.sqrMagnitude > 0.01f ? s.Vel.normalized : rbForward;
                float compDot = Mathf.Clamp01(Vector3.Dot(-vNormPre, groundNormal) * (-s.Vel.y) * 0.5f);
                float liftLerpPre = Mathf.Lerp(0.5f, 1f, s.LiftPercent);
                cushionCompression = compDot * s.GroundAlign * s.CushionPercent * liftLerpPre * (1f - Mathf.Clamp01(s.ForwardDot * 2f));
            }

            float dampFactor = Mathf.Lerp(80f, 40f, s.LiftPercent * s.CushionPercent) - 10f * cushionCompression;
            if (s.GroundTiltDot > 0.95f) dampFactor *= 0.5f;
            float smoothTime = Mathf.Max(0.05f, dt * Mathf.Max(1f, dampFactor));
            s.NormalVectorDamped = Vector3.SmoothDamp(s.NormalVectorDamped, s.IdealNormalVector, ref s.NormalVectorMoveVel, smoothTime, 999f, dt);
            Vector3 dampedNorm = s.NormalVectorDamped.sqrMagnitude > 0.001f ? s.NormalVectorDamped.normalized : Vector3.up;

            Quaternion newRot = (yawQ * pitchQ) * s.Rot;
            Vector3 newFwd = newRot * Vector3.forward;
            float upSign = s.UpDot >= 0f ? 1f : -1f;
            Vector3 targetUp = Vector3.Slerp(rbUp, dampedNorm * upSign, Mathf.Clamp01(Mathf.Abs(s.UpDot)));
            if (newFwd.sqrMagnitude > 0.001f && targetUp.sqrMagnitude > 0.001f)
                newRot = Quaternion.LookRotation(newFwd, targetUp);

            // Stall nose-drop alignment
            float spdPre = s.Vel.magnitude;
            float stallEst = s.StallCorrection;
            if (spdPre < 22f)
                stallEst = Mathf.Max(stallEst, Mathf.InverseLerp(22f, 8f, spdPre) * 0.35f);
            else
                stallEst = Mathf.MoveTowards(stallEst, 0f, dt * 1.8f);
            s.StallCorrection = stallEst;

            if (s.StallCorrection > 0.001f && spdPre > 0.5f)
            {
                Quaternion velRot = Quaternion.LookRotation(s.Vel / spdPre);
                newRot = Quaternion.RotateTowards(newRot, velRot, dt * s.StallCorrection * 190f);
            }

            // --- HandleVelocity (uses pre-MoveRotation basis matching Unity FixedUpdate) ---
            Vector3 vel = s.Vel;

            // 1. Gravity (Acceleration)
            if (p.GravityWeight > 0f)
                vel += Vector3.down * (p.Gravity * p.GravityWeight * dt);

            // 2. Lift + side drag (AddRelativeForce, Force)
            localVel = invRot * vel;
            float sideDrag = Mathf.Lerp(0.75f, 0.90f, p.LiftPercentStat);
            Vector3 aeroLocal = Vector3.up * (-localVel.y) + Vector3.right * (-localVel.x * sideDrag);
            Vector3 aeroWorld = (s.Rot * aeroLocal) * (p.MultipliedLift * 0.5f);
            vel += aeroWorld * (dt * invMass);

            // 3. Ground cushion push (Acceleration) & compression boost (Force)
            float liftLerp = Mathf.Lerp(0.5f, 1f, s.LiftPercent);
            if (s.CushionPercent > 0f)
            {
                if (localVel.y < 0f)
                {
                    float gFactor = s.GroundAlign * liftLerp * p.LiftMultiplier;
                    float cEff = s.CushionPercentLerp * Mathf.Lerp(gFactor, 1f, p.CushionPercentOverride);
                    vel += groundNormal * (cEff * (-localVel.y) * p.CushionForce * p.CushionForceMultiplier * dt);

                    if (p.UseFlightAssist && p.FlightAssistCushionCurve != null)
                    {
                        float faVal = p.FlightAssistCushionCurve.Evaluate(s.CushionPercentLerp * gFactor);
                        vel += groundNormal * (faVal * (-localVel.y) * p.AidCushionForce * dt);
                    }
                }
                float boost = p.UseFlightAssist ? p.FlightAssistCompressionBoost : p.CompressionBoost;
                vel += rbForward * (cushionCompression * (-localVel.y) * boost * p.LiftMultiplier * dt * invMass);
            }

            // 4. Pitch-to-forward speed conversion (Force) — exact GetVelocity(): _velocityAlign = Dot(velNorm, Vector3.down)
            float velMag = vel.magnitude;
            Vector3 velNorm = velMag > 0.9f ? (vel / velMag) : rbForward;
            float velAlign = Vector3.Dot(velNorm, Vector3.down);
            float alignVal = p.SpeedAlignCurve != null ? p.SpeedAlignCurve.Evaluate(velAlign) : Mathf.Clamp(velAlign, -1f, 1f);
            float speedRatio = localVel.z / p.MaxSpeed;
            float pickupVal = p.SpeedPickupCurve != null ? p.SpeedPickupCurve.Evaluate(speedRatio) : 1f;
            float pickup = (-vel.y) * alignVal * pickupVal;
            if (pickup < 0f)
                pickup *= 0.5f * (1f - s.CushionPercent * s.GroundAlign);
            vel += rbForward * (pickup * p.GravityWeight * dt * invMass);

            // 5. Inverted drag
            if (s.UpDot < 0f)
                vel += (-rbForward) * (p.GravityWeight * localVel.z * (-s.UpDot) * 0.2f * dt * invMass);

            // 6. Reverse speed damping (Acceleration)
            if (localVel.z < 0f)
                vel += rbForward * (-localVel.z * dt);

            // 7. Air friction (Force)
            vel += (-rbForward) * (localVel.z * p.AirFriction * dt * invMass);

            // 8. Simulated Will+ boost carryover if predicted collected during rollout
            float speedCap = p.MaxSpeed;
            if (s.WillBoostTimer > 0f)
            {
                s.WillBoostTimer = Mathf.Max(0f, s.WillBoostTimer - dt);
                vel += rbForward * (10.5f * dt);
                // Real game allows Will+ accelerate orb to exceed nominal maxSpeed (~+18%, e.g. 47.5 -> 56.1 u/s)
                speedCap = p.MaxSpeed * 1.18f;
            }

            // 9. Unity Rigidbody.drag
            if (p.Drag > 0.0001f)
                vel *= Mathf.Clamp01(1f - p.Drag * dt);

            // 10. Clamp to speedCap (nominal maxSpeed, or boosted during Will+)
            vel = Vector3.ClampMagnitude(vel, speedCap);

            s.Vel = vel;
            s.Rot = newRot;
            s.Pos += vel * dt;
            s.UpDot = Vector3.Dot(rbUp, Vector3.up);
            s.ForwardDot = Vector3.Dot(rbForward, Vector3.up);
        }

        private static float ReadFloat(FieldInfo fi, object obj, float fallback)
        {
            if (fi == null || obj == null) return fallback;
            try { return (float)fi.GetValue(obj); }
            catch { return fallback; }
        }

        private static Vector3 ReadVec3(FieldInfo fi, object obj, Vector3 fallback)
        {
            if (fi == null || obj == null) return fallback;
            try { return (Vector3)fi.GetValue(obj); }
            catch { return fallback; }
        }
    }
}
