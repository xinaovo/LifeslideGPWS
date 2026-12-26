#!/usr/bin/env python3
"""
Assemble switchable GPWS audio packs under dist/BepInEx/plugins/LifeslideGPWS/sounds/<pack>/.
Converts real modern GPWS recordings from third_party/real_gpws/ to clean 22050 Hz 16-bit mono WAV,
with gentle lead-in silence trimming and consistent peak loudness.
"""

import glob
import os
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.abspath(__file__))
RAW = os.path.join(ROOT, "third_party", "real_gpws")
SOUNDS_ROOT = os.path.join(ROOT, "dist", "BepInEx", "plugins", "LifeslideGPWS", "sounds")
SAMPLE_RATE = 22050


def convert_clip(src, dst, max_dur=None, trim_lead=True):
    if not os.path.exists(src):
        raise FileNotFoundError(f"Missing source clip: {src}")
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    filters = []
    if trim_lead:
        filters.append("silenceremove=start_periods=1:start_threshold=-45dB:start_silence=0.015")
    if max_dur is not None:
        filters.append(f"atrim=0:{max_dur:.3f}")
        filters.append(f"afade=t=out:st={max(0.05, max_dur - 0.10):.3f}:d=0.10")
    filters.append("dynaudnorm=f=120:g=7:p=0.88:m=6")
    filters.append("alimiter=limit=0.89")

    cmd = [
        "ffmpeg", "-y", "-loglevel", "error",
        "-i", src,
        "-af", ",".join(filters),
        "-ar", str(SAMPLE_RATE),
        "-ac", "1",
        "-c:a", "pcm_s16le",
        dst,
    ]
    subprocess.run(cmd, check=True)


def build_pack(pack_name, mapping):
    out_dir = os.path.join(SOUNDS_ROOT, pack_name)
    if os.path.isdir(out_dir):
        shutil.rmtree(out_dir)
    os.makedirs(out_dir, exist_ok=True)
    print(f"Building pack '{pack_name}' -> {out_dir}")
    for dst_name, spec in sorted(mapping.items()):
        if isinstance(spec, tuple):
            src, max_dur = spec
        else:
            src, max_dur = spec, None
        convert_clip(src, os.path.join(out_dir, dst_name), max_dur=max_dur)
    print(f"  {len(mapping)} clips ready")


def main():
    if shutil.which("ffmpeg") is None:
        print("ERROR: ffmpeg not found.", file=sys.stderr)
        sys.exit(1)

    a220 = lambda f: os.path.join(RAW, "a220", f)
    geofs = lambda f: os.path.join(RAW, "geofs", f)
    mk8 = lambda f: os.path.join(RAW, "mk8", f)
    extra = lambda f: os.path.join(RAW, "extra", f)

    # Move legacy flat synthesized WAVs into sounds/synth/ if present
    synth_dir = os.path.join(SOUNDS_ROOT, "synth")
    flat_wavs = sorted(glob.glob(os.path.join(SOUNDS_ROOT, "*.wav")))
    if flat_wavs:
        os.makedirs(synth_dir, exist_ok=True)
        for p in flat_wavs:
            shutil.move(p, os.path.join(synth_dir, os.path.basename(p)))
        print(f"Moved {len(flat_wavs)} legacy synthesized WAVs into sounds/synth/")

    # 1. Real modern Airbus A220 (CS100) EGPWS (default)
    build_pack("airbus_a220", {
        "pull_up.wav": a220("pullup.wav"),
        "terrain_terrain.wav": a220("terrainX2.wav"),
        "caution_terrain.wav": a220("caution-terrain.wav"),
        "too_low_terrain.wav": a220("toolow-terrain.wav"),
        "sink_rate.wav": a220("sinkrate.wav"),
        "dont_sink.wav": a220("dont-sink.wav"),
        "bank_angle.wav": a220("bank-angle.wav"),
        "windshear.wav": a220("windshear.wav"),
        "minimums.wav": a220("minimums.wav"),
        "gpws_test.wav": a220("approaching-minimums.wav"),
        "stall.wav": (geofs("airbus-stall-warning.mp3"), 1.75),
        "overspeed.wav": (geofs("md-80-overspeed.mp3"), 1.25),
        "alt_1000.wav": a220("1000.wav"),
        "alt_500.wav": a220("500.wav"),
        "alt_400.wav": geofs("400.mp3"),
        "alt_300.wav": geofs("300.mp3"),
        "alt_200.wav": geofs("200.mp3"),
        "alt_100.wav": a220("100.wav"),
        "alt_50.wav": a220("50.wav"),
        "alt_40.wav": a220("40.wav"),
        "alt_30.wav": a220("30.wav"),
        "alt_20.wav": a220("20.wav"),
        "alt_10.wav": a220("10.wav"),
    })

    # 2. Modern Boeing / Airliner (crisp 44.1 kHz recordings)
    build_pack("modern_boeing", {
        "pull_up.wav": geofs("terrain-terrain-pull-up.mp3"),
        "terrain_terrain.wav": (extra("xp_pull.wav"), 1.25),
        "caution_terrain.wav": a220("caution-terrain.wav"),
        "too_low_terrain.wav": a220("toolow-terrain.wav"),
        "sink_rate.wav": geofs("sink-rate.mp3"),
        "dont_sink.wav": mk8("dont-sink.wav"),
        "bank_angle.wav": geofs("bank-angle-bank-angle.mp3"),
        "windshear.wav": extra("xp_windshear.wav"),
        "minimums.wav": geofs("minimums.mp3"),
        "gpws_test.wav": geofs("minimums.mp3"),
        "stall.wav": (geofs("airbus-stall-warning.mp3"), 1.75),
        "overspeed.wav": (geofs("md-80-overspeed.mp3"), 1.25),
        "alt_1000.wav": geofs("1000.mp3"),
        "alt_500.wav": geofs("500.mp3"),
        "alt_400.wav": geofs("400.mp3"),
        "alt_300.wav": geofs("300.mp3"),
        "alt_200.wav": geofs("200.mp3"),
        "alt_100.wav": geofs("100.mp3"),
        "alt_50.wav": geofs("50.mp3"),
        "alt_40.wav": geofs("40.mp3"),
        "alt_30.wav": geofs("30.mp3"),
        "alt_20.wav": geofs("20.mp3"),
        "alt_10.wav": geofs("10.mp3"),
    })

    # 3. Classic Honeywell Mk.VIII EGPWS (FlightGear unified voice bank)
    build_pack("honeywell_mk8", {
        "pull_up.wav": mk8("pull-up.wav"),
        "terrain_terrain.wav": mk8("terrain.wav"),
        "caution_terrain.wav": mk8("terrain.wav"),
        "too_low_terrain.wav": mk8("too-low-terrain.wav"),
        "sink_rate.wav": mk8("sink-rate.wav"),
        "dont_sink.wav": mk8("dont-sink.wav"),
        "bank_angle.wav": mk8("bank-angle.wav"),
        "windshear.wav": extra("xp_windshear.wav"),
        "minimums.wav": mk8("minimums.wav"),
        "gpws_test.wav": mk8("minimums.wav"),
        "stall.wav": (extra("fg_stall.wav"), 1.55),
        "overspeed.wav": (extra("fg_overspeed.wav"), 1.25),
        "alt_1000.wav": mk8("altitude-1000.wav"),
        "alt_500.wav": mk8("altitude-500.wav"),
        "alt_400.wav": mk8("altitude-400.wav"),
        "alt_300.wav": mk8("altitude-300.wav"),
        "alt_200.wav": mk8("altitude-200.wav"),
        "alt_100.wav": mk8("altitude-100.wav"),
        "alt_50.wav": mk8("altitude-50.wav"),
        "alt_40.wav": mk8("altitude-40.wav"),
        "alt_30.wav": mk8("altitude-30.wav"),
        "alt_20.wav": mk8("altitude-20.wav"),
        "alt_10.wav": mk8("altitude-10.wav"),
    })

    # Also keep fire.wav from synth inside real packs if present (no fire voice in Mk8/A220)
    synth_fire = os.path.join(synth_dir, "fire.wav")
    if os.path.exists(synth_fire):
        # Leave fire.wav optional (don't put synth voice into real packs!)
        pass

    print("Done assembling all GPWS audio packs!")


if __name__ == "__main__":
    main()
