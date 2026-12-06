#!/usr/bin/env python3
"""Generate lightweight, seamless retro PCM WAV audio clips for placeholder-art.

Run from the repository root:
    python3 modules/placeholder-art/source/audio/generate_audio.py
"""
from __future__ import annotations

import math
import os
import random
import struct
import wave

SAMPLE_RATE = 22050
OUT_DIR = os.path.normpath(os.path.join(os.path.dirname(__file__), "..", "..", "sounds"))


def write_wav(filename: str, samples: list[float]) -> None:
    os.makedirs(OUT_DIR, exist_ok=True)
    path = os.path.join(OUT_DIR, filename)
    peak = max((abs(s) for s in samples), default=1.0)
    scale = 0.85 / peak if peak > 0.85 else 1.0
    pcm = bytearray()
    for s in samples:
        v = max(-1.0, min(1.0, s * scale))
        pcm.extend(struct.pack("<h", int(v * 32767)))
    with wave.open(path, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(SAMPLE_RATE)
        wf.writeframes(bytes(pcm))


def env_ad(t: float, dur: float, attack: float = 0.008) -> float:
    if t < attack:
        return t / max(attack, 1e-6)
    rem = max(0.0, 1.0 - (t - attack) / max(dur - attack, 1e-6))
    return rem * rem


def make_swing(seed: int, f_start: float, f_end: float, dur: float = 0.19) -> list[float]:
    rng = random.Random(seed)
    n = int(SAMPLE_RATE * dur)
    out = []
    lp = 0.0
    phase = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        frac = t / dur
        f = f_start * (1 - frac) + f_end * frac
        phase += 2 * math.pi * f / SAMPLE_RATE
        noise = rng.uniform(-1, 1)
        alpha = 0.08 + 0.18 * (1 - frac)
        lp = lp + alpha * (noise - lp)
        sig = (0.55 * lp + 0.35 * math.sin(phase)) * env_ad(t, dur, 0.015)
        out.append(sig * 0.75)
    return out


def make_hit(seed: int, base_hz: float, dur: float = 0.18) -> list[float]:
    rng = random.Random(seed)
    n = int(SAMPLE_RATE * dur)
    out = []
    phase = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        f = base_hz * math.exp(-t * 14.0) + 48.0
        phase += 2 * math.pi * f / SAMPLE_RATE
        click = rng.uniform(-1, 1) * math.exp(-t * 48.0)
        body = math.sin(phase) * math.exp(-t * 18.0)
        out.append((0.65 * body + 0.55 * click) * env_ad(t, dur, 0.003))
    return out


def make_miss() -> list[float]:
    return make_swing(303, 520.0, 180.0, 0.14)


def make_crit() -> list[float]:
    rng = random.Random(404)
    dur = 0.32
    n = int(SAMPLE_RATE * dur)
    out = []
    for i in range(n):
        t = i / SAMPLE_RATE
        hit = math.sin(2 * math.pi * (140 * math.exp(-t * 12) + 55) * t) * math.exp(-t * 12)
        ring = (math.sin(2 * math.pi * 880 * t) * 0.4 + math.sin(2 * math.pi * 1320 * t) * 0.3) * math.exp(-t * 9)
        burst = rng.uniform(-1, 1) * math.exp(-t * 55) * 0.4
        out.append((hit * 0.6 + ring * 0.5 + burst) * env_ad(t, dur, 0.002))
    return out


def make_cast() -> list[float]:
    dur = 0.38
    n = int(SAMPLE_RATE * dur)
    notes = [523.25, 659.25, 783.99, 1046.5]
    out = []
    for i in range(n):
        t = i / SAMPLE_RATE
        s = 0.0
        for idx, hz in enumerate(notes):
            t0 = idx * 0.055
            if t >= t0:
                dt = t - t0
                s += math.sin(2 * math.pi * hz * dt) * math.exp(-dt * 9.5) * 0.35
        out.append(s)
    return out


def make_defeat() -> list[float]:
    dur = 0.42
    n = int(SAMPLE_RATE * dur)
    out = []
    phase = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        f = 220.0 * math.exp(-t * 3.8) + 45.0
        phase += 2 * math.pi * f / SAMPLE_RATE
        sig = (math.sin(phase) + 0.3 * math.sin(2 * phase)) * env_ad(t, dur, 0.01)
        out.append(sig * 0.65)
    return out


def make_step(seed: int, base_hz: float) -> list[float]:
    rng = random.Random(seed)
    dur = 0.08
    n = int(SAMPLE_RATE * dur)
    out = []
    lp = 0.0
    for i in range(n):
        t = i / SAMPLE_RATE
        lp = lp + 0.18 * (rng.uniform(-1, 1) - lp)
        thud = math.sin(2 * math.pi * base_hz * t) * math.exp(-t * 36.0)
        out.append((0.5 * thud + 0.35 * lp) * env_ad(t, dur, 0.004) * 0.55)
    return out


def make_ui_click() -> list[float]:
    dur = 0.045
    n = int(SAMPLE_RATE * dur)
    return [math.sin(2 * math.pi * 1150 * (i / SAMPLE_RATE)) * math.exp(-(i / SAMPLE_RATE) * 95) * 0.45 for i in range(n)]


def make_ui_latch(ascending: bool) -> list[float]:
    dur = 0.12
    n = int(SAMPLE_RATE * dur)
    f0, f1 = (440.0, 660.0) if ascending else (620.0, 390.0)
    out = []
    for i in range(n):
        t = i / SAMPLE_RATE
        hz = f0 if t < 0.055 else f1
        dt = t if t < 0.055 else t - 0.055
        out.append(math.sin(2 * math.pi * hz * dt) * math.exp(-dt * 26) * 0.4)
    return out


def make_ui_coin() -> list[float]:
    dur = 0.22
    n = int(SAMPLE_RATE * dur)
    out = []
    for i in range(n):
        t = i / SAMPLE_RATE
        s = math.sin(2 * math.pi * 1568 * t) * math.exp(-t * 22) * 0.35
        if t >= 0.065:
            dt = t - 0.065
            s += math.sin(2 * math.pi * 2093 * dt) * math.exp(-dt * 18) * 0.4
        out.append(s)
    return out


def make_ui_refuse() -> list[float]:
    dur = 0.18
    n = int(SAMPLE_RATE * dur)
    out = []
    for i in range(n):
        t = i / SAMPLE_RATE
        pulse = 1.0 if (t < 0.07 or (0.095 <= t < 0.165)) else 0.0
        s = (math.sin(2 * math.pi * 165 * t) + 0.4 * math.sin(2 * math.pi * 247 * t)) * pulse * 0.35
        out.append(s)
    return out


def make_loop_crossfade(raw: list[float], fade_samples: int = 1200) -> list[float]:
    n = len(raw) - fade_samples
    out = list(raw[:n])
    for i in range(fade_samples):
        w = i / fade_samples
        out[i] = out[i] * w + raw[n + i] * (1.0 - w)
    return out


def make_amb_village() -> list[float]:
    rng = random.Random(701)
    dur = 1.5
    fade = 1400
    n = int(SAMPLE_RATE * dur) + fade
    lp1 = 0.0
    lp2 = 0.0
    raw = []
    for i in range(n):
        t = i / SAMPLE_RATE
        mod = 0.55 + 0.45 * math.sin(2 * math.pi * (t / dur))
        lp1 += 0.035 * (rng.uniform(-1, 1) - lp1)
        lp2 += 0.025 * (lp1 - lp2)
        breeze = lp2 * (0.45 + 0.35 * mod)
        raw.append(breeze * 0.45)
    return make_loop_crossfade(raw, fade)


def make_amb_barrow() -> list[float]:
    rng = random.Random(702)
    dur = 2.0
    fade = 1600
    n = int(SAMPLE_RATE * dur) + fade
    lp = 0.0
    raw = []
    for i in range(n):
        t = i / SAMPLE_RATE
        lp += 0.015 * (rng.uniform(-1, 1) - lp)
        # Integer-cycle harmonics over 2.0s for seamless loop
        drone = 0.18 * math.sin(2 * math.pi * 55.0 * t) + 0.10 * math.sin(2 * math.pi * 82.5 * t)
        drip = 0.0
        if 0.85 <= t < 0.96:
            dt = t - 0.85
            drip = math.sin(2 * math.pi * (920 + dt * 2600) * dt) * math.exp(-dt * 42) * 0.25
        raw.append((drone + lp * 0.35 + drip) * 0.55)
    return make_loop_crossfade(raw, fade)


def make_fire_crackle() -> list[float]:
    rng = random.Random(703)
    dur = 1.5
    fade = 1200
    n = int(SAMPLE_RATE * dur) + fade
    lp = 0.0
    raw = []
    pop_timer = 0
    pop_amp = 0.0
    for i in range(n):
        lp += 0.06 * (rng.uniform(-1, 1) - lp)
        if pop_timer <= 0:
            if rng.random() < 0.0022:
                pop_amp = rng.uniform(0.35, 0.85)
                pop_timer = rng.randint(18, 55)
        else:
            pop_timer -= 1
            pop_amp *= 0.84
        pop = rng.uniform(-1, 1) * pop_amp if pop_timer > 0 else 0.0
        raw.append((lp * 0.45 + pop * 0.55) * 0.65)
    return make_loop_crossfade(raw, fade)


def make_brook_flow() -> list[float]:
    rng = random.Random(704)
    dur = 1.5
    fade = 1200
    n = int(SAMPLE_RATE * dur) + fade
    lp1 = 0.0
    lp2 = 0.0
    raw = []
    for i in range(n):
        t = i / SAMPLE_RATE
        lfo = 0.7 + 0.3 * math.sin(2 * math.pi * (2.0 * t / dur))
        lp1 += 0.12 * (rng.uniform(-1, 1) - lp1)
        lp2 += 0.08 * (lp1 - lp2)
        raw.append((lp1 - lp2 * 0.4) * lfo * 0.50)
    return make_loop_crossfade(raw, fade)


def main() -> None:
    write_wav("swing_1.wav", make_swing(101, 460.0, 155.0))
    write_wav("swing_2.wav", make_swing(102, 520.0, 175.0))
    write_wav("hit_1.wav", make_hit(201, 165.0))
    write_wav("hit_2.wav", make_hit(202, 195.0))
    write_wav("miss.wav", make_miss())
    write_wav("crit.wav", make_crit())
    write_wav("cast.wav", make_cast())
    write_wav("defeat.wav", make_defeat())
    write_wav("step_1.wav", make_step(501, 120.0))
    write_wav("step_2.wav", make_step(502, 138.0))
    write_wav("ui_click.wav", make_ui_click())
    write_wav("ui_open.wav", make_ui_latch(True))
    write_wav("ui_close.wav", make_ui_latch(False))
    write_wav("ui_coin.wav", make_ui_coin())
    write_wav("ui_refuse.wav", make_ui_refuse())
    write_wav("amb_village.wav", make_amb_village())
    write_wav("amb_barrow.wav", make_amb_barrow())
    write_wav("fire_crackle.wav", make_fire_crackle())
    write_wav("brook_flow.wav", make_brook_flow())
    print(f"Generated 19 WAV clips in {OUT_DIR}")


if __name__ == "__main__":
    main()
