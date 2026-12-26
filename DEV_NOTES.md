# Lifeslide GPWS + Smart Autopilot — Development & Handoff Notes

**Snapshot:** `v3.2.5` (compiled `93 KB`, 0 errors / 0 warnings, installed in game directory)  
**Date:** 2026-12-26  
**Status:** Paused at user request (`STOP dev now and document everything`). No `Lifeslide.exe` process is running.

---

## 1. Current State Summary

### What Works & Is Verified
- **GPWS / EGPWS (`v1.1+`)**
  - 4 switchable audio sets under `BepInEx/plugins/LifeslideGPWS/sounds/` (93 WAVs, 22050 Hz 16-bit mono PCM): `airbus_a220` (default), `modern_boeing`, `honeywell_mk8` (currently selected in user config), `synth`.
  - Calm defaults (`AlertCooldownMultiplier = 1.6`, narrow TAWS forward cone, cushion grace, `DontSink`/`Windshear`/`Minimums` disabled by default).
  - Remains **enabled** when Autopilot is engaged (`ForceMuteAudio` is an in-memory flag used only during automated headless runs so user config is never mutated).
  - Hotkeys: `F5` viz mode, `F6` AP toggle, `F7` mute, `F8` HUD toggle, `F9` sample callout + telemetry log, `F10` cycle sound pack.
- **Enlarged HUD & Visualization (`v2.2.0` + `v3.1.0`)**
  - Alert banner `480×56` (`28px`), bottom telemetry strip `820×36` (`16px`).
  - Top-right AP planner card `326×342` (`40×24` heatmap cells, `64×64` stick box, `15/13/12px` bold fonts).
  - World overlays: cyan level spline + `CORRIDOR` / `HORIZON` markers, glowing **emerald-green chosen curved lane ribbon** (`v3.1.0`), magenta/red `PLANT` / `HAZARD` bubbles, green `WILL+` / cyan `LEAP` / violet `KNOW` markers, golden Time-gem stream ribbon, thick lines and dark-pill labels.
- **Smart Autopilot (`v3.2.5`, tested on `"Fighting"` / `LEVEL_TITLE_13` index `12`)**
  - Hooks `PlayerPhysics.steerInputOverride` (no Harmony patches, no physics/save modifications).
  - **Direct body-frame nose-attitude PD controller** (fixed deep-stall sign inversion from `DeltaAngle(velPitch, tgtPitch)` and excessive `KdYaw`/`KdPitch` counter-steering).
  - **Energy conservation**: smooth `Navigate` steering cap (`maxSteerYaw = 0.48`, `cmdRate = 4.5`), `SmoothnessWeight = 1.25`, speed-aware `minSafeAgl`, high-speed dive limiter (`>= 50 u/s` stays above `-11.5°`), low-speed climb cap (prevents stalling over water/valleys), induced turn/climb drag penalties.
  - **Curved-Spline Multi-Lane Corridor Planner (`v3.0–v3.2`)**: evaluates `7 × 3 = 21` curved ribbons (`lat ∈ {-26,-17,-8.5,0,+8.5,+17,+26}`, `hOff ∈ {9.5,15.5,23.0}`) along exact spline knots `{0,1,2,4,6,9}` (`0,12,24,48,72,108u`) using `r = 3.20u` spherecasts, hazard penalties, energy costs, and Time-gem / powerup bonuses.
  - **Short-range reactive safety shield**: `7×5` VFH/lattice planner (`±46°` normal, `±64°` escape), `2.05u`-radius forward tunnel sweep (`45–80u`), close-wall instant escape (`blendRate`/`cmdRate = 22` when `center < 0.32`), hard wall guards gated so curved-bend corners never shove the plane further off-corridor.
  - **Hazard avoidance (`CarnivorousPlant` + `DamageArea`)**: confirmed via `OverlapSphere` diagnostic that `Carnivorous_Plant_1` is a trigger collider (`L=2, trg=1, inM=0`) invisible to `player.collisionMask = 17` (`1|16`). Bubble centered on biting head (`+4u` up, `r = 10.5 + margin`), low-pass penalty, overhead clearance lanes enabled when hazards are present.
  - **Yellow Time-particle seeker (`Gems.Type.Time`)**: stream-aware urgency curve driven by `PlayerVitalityStory.time` (exact counts via `PlayerGemCollector.onCollectGem`).
  - **Powerup seeker & auto-use (`Will`, `Leap`, `Knowledge`)**: targets child `Collider.bounds.center`, un-clamps `SeekPowerup` steering (`0.88` yaw, `0.80` pitch), drops `lowFloor` to `3.5u` to scoop low-hovering `WILL+` orbs, invokes `PlayerPowerups.Use()`, and hooks `onCollectPowerup` / `onUsePowerup` in autotest.

### What Is NOT Yet Complete
1. **`"Fighting"` (`LEVEL_TITLE_13`, index `12`) has not yet reached `100%` (`LEVEL_COMPLETED`)** — best verified progress so far is **`prog = 25%`** (`z ≈ 1228`, `13.6s` completely damage-free at `56.8–70.0 u/s`).
2. **`WILL+` green accelerate item has been locked & chased down to `7–12u`, but NOT yet collected/activated (`pwrUsed = 0`)** in automated `"Fighting"` runs.
3. **Diagnostic logging in `LifeslideGpwsPlugin.cs`** (`AUTOTEST` hooks for `onDamage`, `onPlayerCollision` `OverlapSphere`, `onCollectPowerup`, `onUsePowerup`, `PlayerProgress`) is strictly gated under `LIFESLIDE_GPWS_AUTOTEST=1` so normal play is unaffected.
4. **User config check:** `[General] Enabled` in `<Lifeslide>/BepInEx/config/com.lifeslide.gpws.cfg` is currently `false` (likely toggled with `F7` during live play; `SoundPack = honeywell_mk8`, `MasterVolume = 0.65`). Confirm whether the user wants it left as-is or re-enabled (`F7` toggles it back on).

---

## 2. Game Engine & Reverse-Engineering Findings

- **Unity version / build:** `2020.3.36f1` Mono, PE32+ x64 (`Lifeslide.exe`, Steam App ID `956140`). Uses `ACTk.Runtime.dll` (`ObscuredFloat`/`ObscuredBool`).
- **Steering sign convention** (verified in `PlayerPhysics::HandleRotation` IL):
  - `finalSteer` is an **angular velocity** command (NOT torque):
    - `finalSteer.x > 0` → `AngleAxis(+, _rbUp)` → **turn RIGHT**.
    - `finalSteer.y > 0` → `AngleAxis(+, _rbRight)` → **pitch DOWN**.
- **Aerodynamics** (verified in `PlayerPhysics::HandleVelocity` IL):
  - Drag opposes `-localVelocity.y * rb.up` and `-localVelocity.x * rb.right * Lerp(0.75, 0.90, liftPercent)`.
  - Large steering inputs (banking hard or pulling nose up) bleed speed rapidly into aerodynamic drag.
  - Nose-down pitch converts altitude directly into forward airspeed; high angle-of-attack (`p > +10°` while `fwd.y < -0.25`) parachutes the plane vertically into the ground.
- **Level mapping:** `"Fighting"` = localization key `LEVEL_TITLE_13` = index `12` in `LevelData.GetAll()`. Procedural variation shifts spawns/props slightly between runs (`x` mirrored on some seeds).
- **Layers & collision masks** (verified via live `OverlapSphere` in `Fighting`):
  - `player.collisionMask = 17` (`1 | 16`, layers `0` and `4` = terrain, rocks, trees, `Water`).
  - `Body` = layer `10`.
  - `Carnivorous_Plant_1`, `Time Gems(Clone)`, `Matter Gems(Clone)` = layer `2`, `isTrigger = 1`, `inMask = 0`.
- **Key APIs:**
  - `PlayerVitalityStory.time` — real Story Mode countdown timer.
  - `PlayerProgress.progress` — level completion ratio `0..1` (component on player).
  - `LevelController.current` — exposes `constrainCenter`, `constrainDistance`.
  - `PlayerPowerups.Use()` — `public` method (also fires `onCollectPowerup` / `onUsePowerup`).
  - `PlayerGemCollector.onCollectGem` — `Action<Gems.Type>` for exact collected gem counts.
  - `PlayerController.onPlayerCollision` — `PlayerCollision` (`name`, `normal`, `contact`, `relativeVelocity`).
- **Scratch reverse-engineering artifacts** (persist outside repo):
  - `/home/litiansuo/.gemini/antigravity/brain/0d6def04-0938-4c6d-a381-0c2c0eee7465/scratch/Managed/` (113 DLLs)
  - `/home/litiansuo/.gemini/antigravity/brain/0d6def04-0938-4c6d-a381-0c2c0eee7465/scratch/Assembly-CSharp.il` (17 MB)
  - `/home/litiansuo/.gemini/antigravity/brain/0d6def04-0938-4c6d-a381-0c2c0eee7465/scratch/run_autotest.py` (reusable Proton autotest runner with guaranteed `Lifeslide.exe` cleanup)

---

## 3. Root Causes Found & Fixed

| Version | Root Cause Discovered | Fix Applied |
|---------|----------------------|-------------|
| `v1.x` | `player.projection.result.percent` lagged ~130u behind plane | Direct projection onto `LevelGenerator.instance.segments` |
| `v1.4.1` | Autotest wrote `Enabled=false` / `MasterVolume=0` to BepInEx config | Added in-memory `GpwsAudioEngine.ForceMuteAudio` |
| `v2.2.1` | `HazardPenalty` clamped `RawClearance` to `0.28f` across all 35 rays near stacked hazards → violent `±62°` flips down to `2.9 u/s`; `Escape` `maxDist=90f` self-fed `centerTti < 1.35s` | Separated physical `RawClearance` from quadratic `HazardPenalty`; un-clipped `centerDist` & added `_escapeSideSign` hysteresis; smoothed `corridorTarget` |
| `v2.2.2` | `DeltaAngle(velPitchDown, tgtPitchDown)` inverted sign at high AoA (`p=+9°`, `fwd.y=-0.48`) → pulled nose to `+29°` deep stall | Switched to direct body-frame nose attitude (`yawErr = tgtYaw`, `pitchDownErr = tgtPitchDown`) + world-pitch airspeed recovery |
| `v2.3.0` | `KdYaw = 0.030` / `KdPitch = 0.028` acted as ~7× counter-steering on angular-velocity `steerInput` (e.g. only `-0.35` steer for `-64°` wall dodge) | Low-pass filtered derivative, capped effective `Kd <= 0.008`, tuned `KpYaw=0.032 / KdYaw=0.004 / KpPitch=0.030 / KdPitch=0.005` |
| `v2.3.1` | Fixed `12u` target over open water stalled slow plane (`35 → 10 u/s` into `Water`) | Speed-aware `minSafeAgl` + low-speed upward pitch cap (`-2° @ 18 u/s → +10° @ 40 u/s`), bypassed when closing on ground/plants |
| `v2.4.0` | Hard banking (`±46°`) & `Escape` zoom-climbs on normal downhill glides wasted huge speed | Tightened `diveDanger`, capped `Navigate` steering (`0.48–0.52`), boosted `SmoothnessWeight = 1.25`, added drag penalties & high-speed dive limiter (`-11.5°` @ `>= 50 u/s`) |
| `v3.0–v3.1.3` | Straight-line rays lured plane outside sharp bends into `Collider 9` / `Jungle_D`; `0.55f` knot blend missed `Rock_Square_crk_s_02` | Curved-spline multi-lane planner (`7×3 = 21` ribbons), exact unblended knots `{0,1,2,4,6,9}`, `r = 3.20u` spherecast, hit buffer `24 → 64` |
| `v3.1.4–v3.1.5` | Side-wall guards & `sideAsym` misread inside corners at `lat = -40..-55`, trapping plane on outer wall | Gated wall guards & `sideAsym` so they never push further off-corridor |
| `v3.1.6` | Ground-level `CarnivorousPlant` trigger bites (`agl = 1.6–4.4u`) | Head-centered bubble (`+4u`, `r = 10.5 + margin`), low-pass penalty, high lanes enabled when hazards present → **`0.0` plant damage** |
| `v3.2.0–v3.2.5` | `WILL+` orbs sit low (`~3.7–5u` AGL) and `0.85u` LOS spherecast false-rejected them over slopes | Aim at child `Collider.bounds.center`, un-clamp `SeekPowerup` steering, `lowFloor = 3.5u` during scoop, thin ray LOS stopping `6u` short, hooked `onCollectPowerup` / `onUsePowerup` |

---

## 4. Key Benchmark Runs on `"Fighting"` (`LEVEL_TITLE_13`, idx `12`)

| Version | Time | Progress | `minSpd` | `maxBank` | `maxStall` | `gotTimeGems` | `pwrUsed` | Outcome / Notes |
|---------|------|----------|----------|-----------|------------|---------------|-----------|-----------------|
| `v2.0.0` | `10.4s` | — | — | — | — | `0` | `0` | Terrain damage (`agl=0.4u`) |
| `v2.2.0` | `18.2s` | — | `2.9` | — | — | `0` | `0` | Hazard-blinded oscillation → `Jungle_C` |
| `v2.2.1` | `28.9s` | — | `3.4` | `45.6°` | `0.55` | `0` | `0` | High-AoA deep stall after `Jungle_Tree_1` |
| `v2.2.2` | `11.5s` | — | `20.4` | `36.5°` | `0.00` | `0` | `0` | `70 u/s` cruise fixed; dive-recovery hit `Jungle_A` |
| `v2.4.0` | `17.9s` | — | `12.6` | `29.9°` | `0.00` | `0` | `0` | Silky launch (`66.7–69.9 u/s`, `lat: -46→+7`) |
| `v2.4.1` | `28.5s` | — | `0.0` | `39.9°` | `1.00` | **`11`** | `0` | Reached `z=1152`, first Fighting Time gems, `0.0` plant dmg |
| `v2.4.2` | `19.7s` | — | **`39.9`** | `44.7°` | `0.00` | `0` | `0` | Reached `z=1228` at `62 u/s` avg |
| `v3.1.4` | `23.3s` | `24%` | `20.4` | `34.8°` | `0.00` | `0` | `0` | `13.6s` clean; Layer diag found `Carnivorous_Plant_1` `trg=1` |
| `v3.2.1` | `21.3s` | **`25%`** | `17.2` | `45°` | — | `0` | `0` | **`13.6s` zero dmg (`56.8–70.0 u/s`)**, chased `WILL+` to `7u` |
| `v3.2.4` | `15.8s+` | `17%+` | `16.6` | `41°` | — | `0` | `0` | **`0.0` plant dmg** past `haz=4(11u)` & `haz=5(13u)` |
| `v3.2.5` | `19.2s` | `17%` | `4.2` | `44°` | — | `0` | `0` | **`WILL+` tracked `171 → 12u d=(6, 1, 11)`**; missed slightly high/right when `Escape` pulled `-0.09,-0.55` |

*(For reference, Chapter 1 on `v1.4.0` collected **78 Time gems** in 17s with `55.0s` timer capped, `0` stalls, and live GPWS callouts firing while AP engaged.)*

---

## 5. Exact Open Issues & Next Steps for Resume

1. **Close the final ~4–6u miss on `WILL+` (`v3.2.5` `task-888` `t=14.0s`)**
   - In `task-888`, `WILL+` was tracked continuously from `171u` down to **`12u` (`d = (6, 1, 11)`)** right before `Escape` fired `(-0.09, -0.55)` at `agl = 3.8u` (pulling over the orb).
   - Check actual pickup collider radius (`SphereCollider.radius`) of `WillPowerup` in game and verify `p.transform.position` vs `OrbitingParticles` / trigger offset; consider checking `PlayerPowerups.Collect(...)` behavior only for understanding pickup geometry (do NOT cheat/auto-collect!).
   - Also check why `t=0.6..1.8s` `pu=2/0` wasn't targeted on `task-888` (add a 1-time diagnostic log for skipped `Powerup` entries: `lat`, `fwdDot`, `hitDist`, `type`).
2. **Prevent `Rock_Square_crk_s_02 (2)` & `Jungle_Curved_Tree_Trunk_2` early hits (`t=2.7s` / `t=4.2s`)**
   - Mirror-symmetric start rock `Rock_Square_crk_s_02 (2)` appears near `z ≈ 396–403` when the plane cuts across the launch curve (`lat: -47 → -3`) and still carries lateral momentum when turning left.
   - `Jungle_Curved_Tree_Trunk_2` curves horizontally across mid-canyon (`agl = 7–15u`). Testing a **multi-sphere lateral width** or **2-step forward velocity-predicted cone** (`pos + vel * 0.45s` as origin for an extra `r = 2.5u` check) can catch curving trunks earlier without hard `Escape` banks.
3. **Keep `Fighting` run energy high past `prog = 25%` to `100%`**
   - Note current `run_autotest.py` timeout is `160s` (`LifeslideGpwsPlugin` flight cap `115s`). At `55–68 u/s`, `"Fighting"` (`~5×` the `1200u` distance to `24%` ≈ `~5000u`) should complete in `~75–95s`.
   - Once `"Fighting"` reliably navigates past `25%`, tune `TimeGemWeight` / `CorridorWeight` / `HazardMargin` so `tm` stays comfortably `> 20s` via yellow Time streams + green `Will+` boosts.
4. **Cleanup before final release**
   - Confirm `[General] Enabled` preference with user (`false` right now in `com.lifeslide.gpws.cfg`).
   - Run clean rebuild & install; verify `ps -C Lifeslide.exe` shows none running.

---

## 6. Quick Commands to Resume

```bash
# Build inside sandbox using scratch Managed DLLs
LIFESLIDE_MANAGED_DIR=/home/litiansuo/.gemini/antigravity/brain/0d6def04-0938-4c6d-a381-0c2c0eee7465/scratch/Managed ./build.sh

# Install (preserves com.lifeslide.gpws.cfg) and run zero-intervention Fighting autotest
./install_to_game.sh && python3 /home/litiansuo/.gemini/antigravity/brain/0d6def04-0938-4c6d-a381-0c2c0eee7465/scratch/run_autotest.py Fighting 160

# Verify no stray game process remains
ps -C Lifeslide.exe
```
