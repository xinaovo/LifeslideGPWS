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

Current status: **`v3.2.5`** (in active tuning on `"Fighting"` / `LEVEL_TITLE_13`; best verified progress so far `25%`, `0.0` eating-plant damage, `56.8–70.0 u/s` cruise — see [DEV_NOTES.md](DEV_NOTES.md)).

- **Native input hook**: `PlayerPhysics.steerInputOverride` (no Harmony patches).
- **Curved-Spline Multi-Lane Corridor Planner**: directly projects the plane onto the nearest `Dreamteck.Forever.LevelSegment` and checks **21 curved ribbons** (`7` lateral lanes × `3` height layers, `r = 3.20u` spherecasts) bending around canyon turns.
- **Short-range reactive safety shield**: `7×5` VFH/lattice planner (`±46°` normal, `±64°` escape) + `2.05u`-radius forward tunnel sweep for narrow trunks + instant close-wall escape when `center < 0.32`.
- **Direct nose-attitude PD & energy management**: controls nose attitude directly (avoiding high-AoA stall inversion), keeps `Navigate` steering gentle (`0.48` yaw cap, `SmoothnessWeight = 1.25`), caps steep dives above `50 u/s`, and limits low-speed climbing over open water/valleys.
- **Hazard avoidance**: actively routes around `CarnivorousPlant` (trigger collider invisible to physics raycasts) and `DamageArea`/`DirectionalDamageArea`, clearing plant clusters overhead when open sky allows.
- **Time-particle & powerup seeking**: pursues `Gems.Type.Time` calmly scaled by `PlayerVitalityStory.time` urgency; targets `Will` (green accelerate), `Leap`, and `Knowledge` powerups and auto-activates held items via `PlayerPowerups.Use()`.
- **Enlarged in-game visualization**:
  - Cyan spline corridor + `CORRIDOR`/`HORIZON` markers, glowing **green chosen curved lane ribbon**.
  - Magenta/red `PLANT`/`HAZARD` danger bubbles, green `WILL+` / cyan `LEAP` / violet `KNOW` markers, golden Time-gem stream ribbon.
  - All 35 sensor rays, planned arc, aim reticle, and top-right **7×5 heatmap card** (`326×342`, `40×24` cells, `64×64` stick box, live `TIME`/`ITEM`/`USED`/`URG` readouts).
  - Set `F5` to **`Always`** to inspect the planner live while flying manually.

## Configuration

Edit `<Lifeslide>/BepInEx/config/com.lifeslide.gpws.cfg` to adjust `[General]`, `[Modes]`, `[Thresholds]`, `[Autopilot]`, `[Hotkeys]`, or `[Debug]` (`LogTelemetry`).

Key `[Autopilot]` defaults (`v3.2.5`):
- `LookaheadDistance = 88`, `PreferredAglUnits = 14.5`, `CorridorWeight = 2.15`, `ObstacleWeight = 4.8`, `SmoothnessWeight = 1.25`
- `KpYaw = 0.032`, `KdYaw = 0.004`, `KpPitch = 0.030`, `KdPitch = 0.005`
- `TimeGemWeight = 1.9`, `TimeGemRange = 160`, `UrgentTimeSeconds = 22`, `MaxGemDetourLateral = 26`
- `AvoidHazards = true`, `HazardMargin = 6.5`, `CollectPowerups = true`, `AutoUsePowerups = true`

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
