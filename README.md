# Lifeslide GPWS Mod

A **Ground Proximity Warning System (GPWS / EGPWS)** + **Smart Autopilot** mod for **Lifeslide** (Unity 2020.3.36f1 Mono, running via Proton on CachyOS / Arch Linux).

Built on **BepInEx 5.4.23.6** — zero Harmony patches, does not modify game physics, saves, leaderboards, or `ACTk` obscured values.

See [DEV_NOTES.md](DEV_NOTES.md) for current autopilot tuning status, reverse-engineering findings, benchmark logs, and next steps.

## Features

- **4 switchable warning audio sets** (press **`F10`** in-game to cycle, saved automatically to config):
  - `airbus_a220` *(default)* — Real modern Airbus A220 (CS100) EGPWS voice callouts (`LScrpCM/Airbus-A220-GPWS`), with modern fill-ins for `200`/`300`/`400`, stall, and overspeed clacker.
  - `modern_boeing` — Crisp modern Boeing / airliner recordings (`avramovic/GeoFS-alerts`, X-Plane 11 alert pack, A220 cautions).
  - `honeywell_mk8` — Unified Honeywell Mk.VIII EGPWS sound bank (`FlightGear/fgdata` `Sounds/mk-viii`).
  - `synth` — Lightweight synthesized backup pack (`espeak-ng` + DSP).
- **Drop-in custom audio sets**: add any subfolder containing `*.wav` files under `BepInEx/plugins/LifeslideGPWS/sounds/<your_pack>/` and press `F10` to switch to it.
- **Calm, Lifeslide-tuned warning thresholds** (remains active while Autopilot is engaged):
  - Narrow forward TAWS cone (`0.55` radius, `±3.5°` spread, `+4°` pitch-down) so canyon walls and gentle skims stay quiet.
  - Suppresses nuisance warnings while smoothly skimming inside Lifeslide's ground cushion.
  - Longer hold times and calmer repeat intervals (`AlertCooldownMultiplier = 1.6`).
  - `DontSink`, `Windshear`, and `Minimums` are off by default for relaxed gliding (re-enable anytime in config).
- **Priority-arbitrated alerts**: higher-priority warnings interrupt lower-priority callouts; equal/lower alerts wait cleanly.
- **Built-in synchronous WAV loader** (no `UnityWebRequest` quirks under Wine/Proton).
- **Enlarged cockpit HUD strip & flashing annunciator**: alert banner (`480×56`, `28px`) and bottom telemetry strip (`820×36`, `16px`) showing active pack, `RA`, `VS`, `SPD`, `BNK`, and `TTI`.

## Dependencies (Arch Linux / CachyOS)

```bash
./install_deps_arch_linux.sh
```

(Uses `pacman -S --needed` for `mono`, `espeak-ng`, `ffmpeg`, `python`, `unzip`, `curl`. No `dotnet-sdk` required.)

## Build & Install

```bash
./build.sh
./install_to_game.sh
# To reset an existing config to the latest defaults:
RESET_CONFIG=1 ./install_to_game.sh
```

### Required Steam Launch Option (Proton)

Right-click **Lifeslide** in Steam → **Properties** → **General** → **Launch Options**:

```text
WINEDLLOVERRIDES="winhttp=n,b" %command%
```

## Hotkeys

| Key | Action |
|-----|--------|
| `F5` | Cycle autopilot algorithm visualization (`Full` / `Minimal` / `Always` / `Off`) |
| `F6` | Toggle smart terrain-navigating autopilot ON / OFF |
| `F7` | Mute / unmute GPWS audio |
| `F8` | Toggle compact cockpit HUD overlay |
| `F9` | Play sample callout from active pack + log live telemetry snapshot |
| `F10` | Cycle warning audio set (`airbus_a220` / `modern_boeing` / `honeywell_mk8` / `synth` / custom) |

## Smart Autopilot (`F6`) & Algorithm Visualization (`F5`)

Current status: **`v4.0-mpc21`** (**completed `"Fighting"` / `LEVEL_TITLE_13` to `100%`** on the 2nd fastest plane `Plane_3`, `maxSpd=47.5`, `39s` start timer: **`137.8s`, `0` damage / `0` collisions / `0` stalls, `113` Time gems, `3` `WILL+` + `1` `LEAP` used, `7s` left on the clock** — see [DEV_NOTES.md](DEV_NOTES.md)).

- **Native input hook**: `PlayerPhysics.steerInputOverride` (no Harmony patches).
- **10-Second Physics-Simulation MPC Rollout Planner (`src/MpcPhysicsSim.cs`)**: mirrors Lifeslide's exact `PlayerPhysics` equations (`CalculateCushion`, `HandleRotation`, `HandleVelocity`, `GetVelocity`) with live reflection-cached plane parameters (including `MultipliedLift` fallback and `maxSpeed * 1.18f` `Will+` overspeed).
- **25 diverse candidate trajectories**: `PREV`, 5 full-width canyon lanes (`W-LEFT -32u` .. `W-RIGHT +32u`), 3 vertical profiles (`LOW-SPD`, `HIGH-24`, `SOAR-32`), dynamic chaining `GEM-RUN` (`t<3.2s`), `GEM-CLU` (`t<4.2s`, precomputed density), & `PWR-RUN` (`t<3.8s`) seekers returning smoothly to the spline, 10 bold single-stage arcs (`SNAP`/`SWING`/`DIVE`/`CLMB`), and 3 two-stage weaves (`S-L->R`, `S-R->L`, `D->UP`).
- **Energy/speed-loss discipline + `WILL+` cancellation**: full `[-1, 1]` authority; penalizes speed loss while cancelling `energyLossPenalty` & `netSpdDrop` proportionally to green `WILL+` pickup chance (`100%` hit / up to `85%` near-miss), while keeping physical stall guards active and firing `WILL+` immediately when slow (`speedFrac < 0.72f`).
- **Exact Time-gem collection & low-time band**: uses live `Gems._collectRange` (`3.60u`) + soft proximity gradient, scales gem reward up to `26–42 pts/gem` (cap `480`) below `12s` left (crash- & stall-gated), trims `castRadius` to `1.65/1.55/1.45u` so low-AGL yellow ribbons stop false-crashing, and keeps cruising altitude in the `8.5u` gem band under `22s` left.
- **Hazard avoidance & performance**: per-step `CarnivorousPlant` (`12.5u` core, `210f * nearBoost`) / `DamageArea` checks; precomputed gem density, `8.3 Hz` calm / `16.7 Hz` urgent replans with fast-path non-replan ticks, staggered `FindObjectsOfType` (`0.75–0.90s`), tight AABBs, and `Repaint`-only `OnGUI` (`~3.0–6.6 ms` replans, `< 0.5 ms/frame` amortized).
- **Clean MPC visualization (`src/AutopilotVisualizer.cs`)**: renders all 25 color-coded predicted trajectories (every 2nd point for non-best paths), crash `X` markers, winning path with 2s time ticks, hazard bubbles, powerup/Time markers, and a ranked top-right **25-row MPC leaderboard** (`MpcShowAllScores = false` by default).
  - Set `F5` to **`Always`** to inspect the planner live while flying manually.
- **Legacy fallback**: set `UseMpcPlanner = false` in config to compare against the `v3.2.5` curved-spline 7×3 multi-lane + 7×5 VFH lattice.

## Configuration

Edit `<Lifeslide>/BepInEx/config/com.lifeslide.gpws.cfg` to adjust `[General]`, `[Modes]`, `[Thresholds]`, `[Autopilot]`, `[Hotkeys]`, or `[Debug]` (`LogTelemetry`).

Key `[Autopilot]` defaults (`v4.0 MPC`):
- `UseMpcPlanner = true`, `MpcHorizonSeconds = 10.0`, `MpcSimDtNear = 0.08`, `MpcShowAllScores = false`
- `CollectTimeGems = true`, `TimeGemRange = 160`, `UrgentTimeSeconds = 22`, `MaxGemDetourLateral = 26`
- `AvoidHazards = true`, `HazardMargin = 6.5`, `CollectPowerups = true`, `AutoUsePowerups = true`
- Legacy lattice keys (`LookaheadDistance`, `CorridorWeight`, `ObstacleWeight`, `SmoothnessWeight`, `Kp/Kd`) remain active when `UseMpcPlanner = false`.

## Automated Testing (Zero-Intervention, Proton)

Strictly gated behind `LIFESLIDE_GPWS_AUTOTEST=1` (never modifies Story Mode save file or user `[General]` audio settings):

```bash
LIFESLIDE_GPWS_AUTOTEST=1 LIFESLIDE_GPWS_AUTOTEST_LEVEL=Fighting ...
```

The test harness loads the target level in memory, tracks `PlayerProgress`, collisions (`OverlapSphere` layer info), damage, Time gems, and powerup events, logs `AUTOTEST SUMMARY`, and terminates cleanly.

## Audio Credits

- Airbus A220 (CS100) GPWS clips: `LScrpCM/Airbus-A220-GPWS`
- Modern airliner callouts & warnings: `avramovic/GeoFS-alerts`
- Honeywell Mk.VIII EGPWS & aircraft stall/overspeed clips: `FlightGear/fgdata` (`Sounds/mk-viii`, `Sounds/`)
- Windshear/pull-up extras: `andrewhawkes/x-plane-11-alert-sounds`

## Uninstall

```bash
./uninstall_from_game.sh        # removes LifeslideGPWS only
./uninstall_from_game.sh --all  # also removes BepInEx loader
```
