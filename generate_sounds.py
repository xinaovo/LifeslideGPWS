#!/usr/bin/env python3
"""
Generate Honeywell Mark VIII EGPWS-inspired callout WAV files for LifeslideGPWS.
Requires: espeak-ng, ffmpeg (both standard Arch/CachyOS packages).
Outputs 22050 Hz, 16-bit mono PCM WAV files.
"""

import math
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import wave

SAMPLE_RATE = 22050
OUT_DIR = os.path.join(
    os.path.dirname(os.path.abspath(__file__)),
    "dist", "BepInEx", "plugins", "LifeslideGPWS", "sounds", "synth"
)


def read_wav_mono(path):
    with wave.open(path, "rb") as w:
        assert w.getnchannels() == 1, f"Expected mono: {path}"
        assert w.getsampwidth() == 2, f"Expected 16-bit: {path}"
        sr = w.getframerate()
        raw = w.readframes(w.getnframes())
        samples = [s / 32768.0 for (s,) in struct.iter_unpack("<h", raw)]
        return sr, samples


def write_wav_mono(path, samples, sr=SAMPLE_RATE):
    peak = max((abs(s) for s in samples), default=1.0)
    if peak > 0.92:
        gain = 0.92 / peak
        samples = [s * gain for s in samples]
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(sr)
        frames = bytearray()
        for s in samples:
            v = int(max(-1.0, min(1.0, s)) * 32767.0)
            frames.extend(struct.pack("<h", v))
        w.writeframes(bytes(frames))


def soft_clip(x, drive=1.5):
    return math.tanh(x * drive) / math.tanh(drive)


def synth_whoop_whoop():
    """Classic Honeywell GPWS dual rising frequency sweep: WHOOP WHOOP."""
    out = []
    for rep in range(2):
        dur = 0.175
        n = int(SAMPLE_RATE * dur)
        phase = 0.0
        for i in range(n):
            t = i / n
            # Sweep 610 Hz -> 1360 Hz with slight exponential curve
            freq = 610.0 * (2.23 ** t)
            phase += 2.0 * math.pi * freq / SAMPLE_RATE
            sig = (
                0.70 * math.sin(phase)
                + 0.22 * math.sin(2.0 * phase)
                + 0.08 * math.sin(3.0 * phase)
            )
            env = min(1.0, i / (SAMPLE_RATE * 0.012)) * min(1.0, (n - i) / (SAMPLE_RATE * 0.018))
            out.append(0.82 * soft_clip(sig * 1.4) * env)
        if rep == 0:
            out.extend([0.0] * int(SAMPLE_RATE * 0.055))
    out.extend([0.0] * int(SAMPLE_RATE * 0.065))
    return out


def synth_stick_shaker(dur=0.28):
    """Subtle cockpit stick-shaker rattle burst (15 Hz pulsed noise/thump)."""
    n = int(SAMPLE_RATE * dur)
    out = []
    rng_state = 0x12345678
    for i in range(n):
        rng_state = (1103515245 * rng_state + 12345) & 0x7FFFFFFF
        noise = (rng_state / 0x3FFFFFFF) - 1.0
        t = i / SAMPLE_RATE
        mod = 0.5 + 0.5 * math.sin(2.0 * math.pi * 15.0 * t)
        thump = math.sin(2.0 * math.pi * 195.0 * t)
        env = min(1.0, i / (SAMPLE_RATE * 0.015)) * min(1.0, (n - i) / (SAMPLE_RATE * 0.025))
        out.append(0.32 * env * (0.45 * thump + 0.55 * noise) * (0.35 + 0.65 * mod))
    out.extend([0.0] * int(SAMPLE_RATE * 0.04))
    return out


def synth_overspeed_clacker(count=4):
    """Boeing-style crisp mechanical overspeed clacker."""
    out = []
    for _ in range(count):
        click_n = int(SAMPLE_RATE * 0.026)
        for i in range(click_n):
            t = i / SAMPLE_RATE
            env = math.exp(-t * 140.0)
            sig = (
                0.55 * math.sin(2.0 * math.pi * 1480.0 * t)
                + 0.35 * math.sin(2.0 * math.pi * 2650.0 * t)
                + 0.25 * math.sin(2.0 * math.pi * 490.0 * t)
            )
            out.append(0.70 * sig * env)
        out.extend([0.0] * int(SAMPLE_RATE * 0.075))
    return out


def synth_fire_bell(count=3):
    """Short dual-ring aviation caution chime/bell."""
    out = []
    for _ in range(count):
        dur = 0.095
        n = int(SAMPLE_RATE * dur)
        for i in range(n):
            t = i / SAMPLE_RATE
            env = math.exp(-t * 28.0)
            sig = (
                0.55 * math.sin(2.0 * math.pi * 1050.0 * t)
                + 0.30 * math.sin(2.0 * math.pi * 2120.0 * t)
                + 0.15 * math.sin(2.0 * math.pi * 3180.0 * t)
            )
            out.append(0.65 * sig * env)
        out.extend([0.0] * int(SAMPLE_RATE * 0.055))
    return out


def trim_silence(samples, thresh=0.015, pad_ms=25):
    start = 0
    end = len(samples)
    while start < end and abs(samples[start]) < thresh:
        start += 1
    while end > start and abs(samples[end - 1]) < thresh:
        end -= 1
    pad = int(SAMPLE_RATE * pad_ms / 1000.0)
    start = max(0, start - pad)
    end = min(len(samples), end + pad)
    return samples[start:end]


def tts_radio_wav(text, tmpdir, rate=158, pitch=38, voice="en-us+m3", gain_db=0.0):
    raw_wav = os.path.join(tmpdir, "raw.wav")
    proc_wav = os.path.join(tmpdir, "proc.wav")
    subprocess.run(
        ["espeak-ng", "-v", voice, "-s", str(rate), "-p", str(pitch), "-w", raw_wav, text],
        check=True,
    )
    af = (
        "highpass=f=320,"
        "lowpass=f=3100,"
        "equalizer=f=1450:width_type=o:width=1.4:g=4.5,"
        "acompressor=threshold=-18dB:ratio=4:attack=6:release=80:makeup=5,"
        f"volume={gain_db}dB,"
        "alimiter=limit=0.92"
    )
    subprocess.run(
        [
            "ffmpeg", "-y", "-loglevel", "error",
            "-i", raw_wav,
            "-af", af,
            "-ar", str(SAMPLE_RATE),
            "-ac", "1",
            "-c:a", "pcm_s16le",
            proc_wav,
        ],
        check=True,
    )
    _, samples = read_wav_mono(proc_wav)
    return trim_silence(samples)


def normalize(samples, target_peak=0.88):
    peak = max((abs(s) for s in samples), default=0.0)
    if peak < 1e-6:
        return samples
    g = target_peak / peak
    return [s * g for s in samples]


def main():
    for tool in ("espeak-ng", "ffmpeg"):
        if shutil.which(tool) is None:
            print(f"ERROR: '{tool}' not found. Run ./install_deps_arch_linux.sh first.", file=sys.stderr)
            sys.exit(1)

    os.makedirs(OUT_DIR, exist_ok=True)
    print(f"Generating GPWS audio pack in {OUT_DIR}")

    with tempfile.TemporaryDirectory() as tmpdir:
        def save(filename, samples):
            path = os.path.join(OUT_DIR, filename)
            write_wav_mono(path, normalize(samples))
            print(f"  wrote {filename} ({len(samples) / SAMPLE_RATE:.2f}s)")

        # High-priority alerts
        whoop = synth_whoop_whoop()
        pull_up_vox = tts_radio_wav("PULL UP!", tmpdir, rate=148, pitch=42)
        save("pull_up.wav", whoop + pull_up_vox)

        save("terrain_terrain.wav", tts_radio_wav("TERRAIN. TERRAIN.", tmpdir, rate=152, pitch=40))
        save("caution_terrain.wav", tts_radio_wav("CAUTION, TERRAIN.", tmpdir, rate=152, pitch=38))
        save("too_low_terrain.wav", tts_radio_wav("TOO LOW, TERRAIN.", tmpdir, rate=152, pitch=39))

        save("sink_rate.wav", tts_radio_wav("SINK RATE.", tmpdir, rate=154, pitch=37))
        save("dont_sink.wav", tts_radio_wav("DON'T SINK.", tmpdir, rate=154, pitch=38))
        save("bank_angle.wav", tts_radio_wav("BANK ANGLE.", tmpdir, rate=156, pitch=38))

        shaker = synth_stick_shaker(0.28)
        stall_vox = tts_radio_wav("STALL. STALL.", tmpdir, rate=155, pitch=44)
        save("stall.wav", shaker + stall_vox)

        clacker = synth_overspeed_clacker(4)
        overspeed_vox = tts_radio_wav("OVERSPEED.", tmpdir, rate=158, pitch=40)
        save("overspeed.wav", clacker + overspeed_vox)

        save("windshear.wav", tts_radio_wav("WINDSHEAR. WINDSHEAR.", tmpdir, rate=148, pitch=43))

        bell = synth_fire_bell(3)
        fire_vox = tts_radio_wav("CAUTION, FIRE.", tmpdir, rate=154, pitch=40)
        save("fire.wav", bell + fire_vox)

        save("minimums.wav", tts_radio_wav("MINIMUMS.", tmpdir, rate=156, pitch=37))
        save("gpws_test.wav", tts_radio_wav("G P W S, SYSTEM OK.", tmpdir, rate=160, pitch=37))

        # Radio altimeter callouts
        alt_phrases = {
            1000: "ONE THOUSAND",
            500: "FIVE HUNDRED",
            400: "FOUR HUNDRED",
            300: "THREE HUNDRED",
            200: "TWO HUNDRED",
            100: "ONE HUNDRED",
            50: "FIFTY",
            40: "FORTY",
            30: "THIRTY",
            20: "TWENTY",
            10: "TEN",
        }
        for alt, phrase in alt_phrases.items():
            save(f"alt_{alt}.wav", tts_radio_wav(phrase, tmpdir, rate=162, pitch=36))

    print("GPWS audio pack complete.")


if __name__ == "__main__":
    main()
