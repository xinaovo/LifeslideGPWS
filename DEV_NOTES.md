# Lifeslide GPWS + Smart Autopilot — Development & Handoff Notes

**Snapshot:** `v4.0-mpc21` (compiled `136 KB`, 0 errors / 0 warnings, installed in game directory)  
**Date:** 2026-12-29  
**Status:** **Completed `"Fighting"` (`LEVEL_TITLE_13`, index `12`) to `100%` progress** on the 2nd fastest plane (`Plane_3`, `maxSpd=47.5`, `39s` start timer) with **`0.0` damage, `0` collisions, `113` Time gems, `3` `WILL+` + `1` `LEAP` used, `7s` left on the clock**, and **`~3.0–6.6 ms` replans** (~`0.4 ms/frame` amortized). No `Lifeslide.exe` process is running.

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
- **Smart Autopilot — 10s Physics-Simulation MPC (`v4.0`, `src/MpcPhysicsSim.cs` + `src/AutopilotController.cs`)**
  - Hooks `PlayerPhysics.steerInputOverride` (no Harmony patches, no physics/save modifications).
  - **Exact zero-allocation forward simulator (`MpcPhysicsSim.cs`)**: mirrors `PlayerPhysics::FixedUpdate`, `CalculateCushion`, `HandleRotation`, `HandleVelocity`, and `GetVelocity` (including `_velocityAlign = Vector3.Dot(velNorm, Vector3.down)`), reading live `mass`, `drag`, `gravity`, `lift`, `airFriction`, `maneuverability`, `maxSpeed`, `AnimationCurve`s, and cushion state via cached reflection.
  - **25 genuinely diverse 10-second candidate plans**:
    - `PREV` (warm-start continuation with crash-gated stability bonus)
    - 5 full-width lateral lanes (`W-LEFT -32u`, `MID-L`, `CENTER`, `MID-R`, `W-RIGHT +32u`)
    - 3 vertical altitude profiles (`LOW-SPD 6.5u`, `HIGH-24`, `SOAR-32`)
    - 3 dynamic multi-stream / bend-safe item seekers (`GEM-RUN` `t<3.2s`, `GEM-CLU` `t<4.2s` using precomputed density, `PWR-RUN` `t<3.8s`, then smooth spline return)
    - 10 bold single-stage arcs (`L/R-SNAP`, `L/R-SWING`, `DIVE-L/C/R`, `CLMB-L/C/R`)
    - 3 two-stage maneuvers (`S-L->R`, `S-R->L`, `D->UP`)
  - **Accurate physics, seam-safe collision & plant-bite protection**:
    - `MultipliedLift` fallback reads live `stats.lift * liftMultiplier` (`2.21` on `Plane_3`, fixing frame-1 `0.00` read).
    - `SphereCastNonAlloc` (`r = 1.65u` near / `1.55u` mid / `1.45u` far; only skips `hit.distance <= 0.01f` on the first segment attached to the plane) — trims false floor-scrape crashes on `3.5–5.5u AGL` yellow Time ribbons while safely buffering walls/trunks.
    - Head-on wall-normal penalty + `survScale` damping on `energyScore`/`progScore` for `< 2.2s` crashes so glancing escapes beat head-on dives.
    - Pure-math per-step `CarnivorousPlant` / `DamageArea` checks with **`12.5u` plant core (`210f * nearBoost`)** — eliminates `-12.0s` (`~26`-gem) plant bites.
  - **Energy/speed-loss discipline + `WILL+` cancellation + full `[-1, 1]` authority**:
    - Possibility to collect green `WILL+` (`CollectedWill` = `100%`, near-miss `5.4–19u` up to `85%`, crash-gated `< 2.8s`) cancels out `energyLossPenalty` and `netSpdDrop` while preserving physical `stallPenalty` / `minSpdPen` guards; simulated `Will+` boost allows `maxSpeed * 1.18f` (`47.5 → 56.0 u/s` matching live game).
    - `MaybeUsePowerup` fires `Will` immediately when `speedFrac < 0.72f` (instant stall rescue) or when clear (`>= 0.25`).
    - Tightened instinctive low-AGL flare (`curAgl < 4.5f && vel.y < -9f && speed > 56% && pitch < 6°`) and added anti-stall climb clamp (`pitch >= +14° && speed < 74%`).
  - **Exact Time-gem scoring & low-time altitude band**:
    - Uses exact live `Gems._collectRange` (`3.60u`) + soft proximity gradient out to `2.8×` range.
    - Scales yellow Time-gem reward up to `26–42 pts/gem` (cap `480`) below `12s` remaining (crash-gated `< 3.0s`, stall-gated `< 42%` unless `WILL+`).
    - Lowers spline-follow tail altitude to `8.5u` when `< 22s` left (`12.5u` when `< 32s`, keeping `SOAR-32` elevated as an escape lane) and clamps low-AGL gem dive past `-8°`.
  - **Performance & calm hysteresis (`~0.4 ms/frame` amortized)**:
    - Precomputed `_simGemDensity` once per replan (eliminated `O(N²)` rollout inner loop).
    - Fast-path on non-replan MPC ticks (`6` calm = `8.3 Hz`, `3` urgent = `16.7 Hz` when `crashTime < 2.2s` or hazard `< 42u` below `16u AGL`), skipping spline/hazard/powerup/gem-reflection scans and rollouts.
    - Staggered `FindObjectsOfType` (`0.75–0.90s`), tight AABBs, `MaxSimGems = 160`, collectibles checked for `t < 6.5s`, `4`-waypoint floor sampling, `castInterval = 8/18/38u`.
    - `EventType.Repaint`-only early return in `OnGUI` and `AutopilotVisualizer.Draw`, plus every-2nd-point rendering for non-best paths.
    - Commit hold `0.45s` (`+55` safe / `+95` for active `10+` gem lines / `+28` crashing; `+18` after), immediate override on `< 2.2s` crash or plant bite.
  - **Clean MPC visualization (`src/AutopilotVisualizer.cs`)**: draws all 25 colored predicted trajectories (worst→best layering, crash `X` markers, glowing winning path with 2s time ticks) + ranked top-right **25-row MPC leaderboard**. Floating 3D text pills on individual paths are **off by default** (`MpcShowAllScores = false`).
  - **Legacy fallback**: `UseMpcPlanner = false` keeps the `v3.2.5` curved-spline 7×3 multi-lane + 7×5 VFH lattice available for comparison.
- **Autotest harness (`LIFESLIDE_GPWS_AUTOTEST=1` only)**:
  - Selects the **2nd fastest plane** in memory (`Plane_3`, `maxSpeedValue = 70.0`, `st = 57`; loads at `maxSpd = 47.5` in Story Mode).
  - Marks all **7 `TutorialType` prompts** as passed in memory (`IGameStateData.RecordTutorial(tt, true)` + disables `PlayerTutorials`) so first-collect popups never pause autotest runs. Never modifies the user's save file.

### What Is NOT Yet Complete / Optional Follow-Ups
1. **Repeat-seed reliability test on `"Fighting"`**: `v4.0-mpc21` hit **`100%`** (`0` dmg, `113` gems, `7s` left) on its very first run; run 2–3 additional seeds to verify consistency across procedural variations and tune edge cases if any appear.
2. **User config check:** `[General] Enabled` in `<Lifeslide>/BepInEx/config/com.lifeslide.gpws.cfg` is left untouched (`false` from prior `F7` toggle; `SoundPack = honeywell_mk8`, `MasterVolume = 0.65`). `MpcShowAllScores` is `false`.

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
| `v4.0-mpc1` | `18.9s` | `19%` | `15.9` | `44.3°` | `0.00` | `0` | `0` | First 10s MPC (18 plans); exposed receding-horizon pitch-pump |
| `v4.0-mpc2` | `34.6s` | `27%` | `0.2` | `45.3°` | `1.00` | `0` | `0` | 20 plans; `33.7s` dmg-free, stalled on nose-up tail |
| `v4.0-mpc3` | `31.5s` | `38%` | `47.5` | `45°` | `0.00` | `0` | `0` | 24 diverse plans; `50–70 u/s`, `tm=0s` after 3 scrapes |
| `v4.0-mpc4` | `29.6s` | `36%` | `41.6` | `36.2°` | `0.00` | `0` | **`1`** | Seam-safe `SphereCast`: **first `WILL+` collected & used** (`29.6s` dmg-free!) |
| `v4.0-mpc5` | `53.3s` | `54%` | `34.8` | `40°` | `0.00` | `6` | **`2`** | Per-step hazards + floor-skim margin; `48s` dmg-free, `tm=0s` |
| `v4.0-mpc6` | `76.7s` | `41%` | `0.9` | `42.3°` | `0.94` | **`86`** | **`2`** | Dynamic `GEM-RUN`/`PWR-RUN` chaining (`maxSpd=35` starter plane); **`75.8s` dmg-free!** |
| `v4.0-mpc7` | `59.4s` | `43%` | `21.0` | `39°` | `0.00` | `33` | **`2`** | `Plane_3` (`maxSpd=47.5`, `39s` start, 7 tutorials suppressed); **`0` dmg entire run!** |
| `v4.0-mpc8` | **`67.9s`** | **`56%`** | **`24.8`** | `39°` | `0.00` | **`58`** | **`4`** | **Speed-loss penalty + crash-gated low-time ramp + clean viz**: **`0` dmg, `0` collisions, `4` `WILL+`, `58` gems, `tm=0s`!** |
| `v4.0-mpc9` | `61.3s` | `52%` | — | `39°` | `0.00` | **`58`** | `3` | **Plan commit hysteresis (`12.5 Hz` calm / `50 Hz` urgent)**: smooth holds, **`0` dmg, `0` collisions**, `43.7–47.5 u/s`, `tm=0s` |
| `v4.0-mpc10` | `31.5s` | `25%` | `16.8` | `39°` | — | `0` | `1` | `GEM-CLU` + `_collectRange * 0.88` (`3.17u`): starved sparse rollouts of gem hits |
| `v4.0-mpc11` | `54.7s` | `42%` | `28.7` | `43°` | `0.00` | **`68`** | `2` | **`WILL+` speed-loss cancel + `maxSpd*1.18` + exact `3.60u` + prox + `lift=2.21`**: hit `Jungle_Rock_Big` on `c=0.7s` dive bias |
| `v4.0-mpc12` | `48.2s` | `33%` | `2.0` | `42.6°` | `0.67` | `58` | `1` | `survScale` + wall-normal penalty; `WILL+` stall-pen relaxation let `p=+27°` stall |
| `v4.0-mpc13` | `53.3s` | `35%` | `1.6` | `42.6°` | `0.82` | **`87`** | `0` | Full stall/minSpd guard restored; instinctive flare overrode low gem skim into `+27°` stall |
| `v4.0-mpc14` | `65.5s` | `53%` | — | — | `0.00` | `48` | `2` | Tightened flare + steep-climb guard: **`0` dmg, `0` stalls**, `tm=0s` |
| `v4.0-mpc17` | `76.0s` | `61%` | `25.5` | `42.0°` | `0.00` | **`93`** | `3` | Precomputed density + fast-path + `Repaint`-only GUI (`2.6–6.5 ms`) + shorter seeker windows |
| `v4.0-mpc19` | `65.2s` | `53%` | — | — | `0.00` | `74` | **`4`** | **`castRadius = 1.65/1.55/1.45u`**: `GEM-RUN`/`GEM-CLU` jumped from `c=1.2s, g=0` to **`c=5–10s, g=13–27`**, **`4/4` `WILL+`** |
| `v4.0-mpc20` | `69.5s` | `54%` | `25.3` | `42.6°` | `0.00` | `83` | `1` | Low-AGL `-8°` dive clamp + `10+` gem commit shield; found `-12s` plant bite regression (`8.5u` core) |
| **`v4.0-mpc21`** | **`137.8s`** | **`100%`** | **`21.5`** | — | **`0.00`** | **`113`** | **`3` `WILL+` + `1` `LEAP`** | **Restored `12.5u` plant core (`210f * nearBoost`) + `replanStride=3` near hazards: `0` damage, `0` collisions, `0` stalls, `tm=7s` left, `3.0–6.6 ms` replans!** |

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
