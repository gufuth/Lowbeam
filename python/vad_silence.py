"""Fused Silero VAD + RMS energy floor dead-air detector (CPU ONNX, 0 MB GPU VRAM).

Marks a span as dead air ONLY when BOTH:
  - Silero VAD speech probability < threshold (default 0.35), AND
  - Frame RMS level <= rms_floor_db (default -45.0 dB)
for at least --min-duration seconds (default 0.6s).
Quiet whispers are preserved by Silero VAD; music/sound-FX/tones are preserved by the RMS floor.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import shutil
import subprocess
import sys

import numpy as np

FFMPEG_DEFAULT = r"C:\ffmpeg\bin\ffmpeg.exe"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--rms-floor-db", type=float, default=-45.0)
    ap.add_argument("--vad-threshold", type=float, default=0.35)
    ap.add_argument("--min-duration", type=float, default=0.6)
    args = ap.parse_args()

    inp = os.path.abspath(args.input)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input missing: {inp}")

    ff = args.ffmpeg or (FFMPEG_DEFAULT if os.path.isfile(FFMPEG_DEFAULT) else (shutil.which("ffmpeg") or "ffmpeg"))
    sr = 16000
    cmd = [
        ff, "-hide_banner", "-loglevel", "error",
        "-i", inp, "-vn", "-ac", "1", "-ar", str(sr), "-f", "f32le", "pipe:1",
    ]
    res = subprocess.run(cmd, capture_output=True, check=True)
    audio = np.frombuffer(res.stdout, dtype=np.float32).copy()
    n_samples = int(audio.shape[0])
    duration_ms = int(round((n_samples / float(sr)) * 1000.0))
    if n_samples < 512:
        print(json.dumps({"duration_ms": duration_ms, "silences": []}), flush=True)
        return 0

    from faster_whisper.vad import get_vad_model

    vad = get_vad_model()
    window = 512  # 32 ms at 16 kHz (native Silero VAD v5/v6 chunk size)
    n_frames = n_samples // window
    if n_frames == 0:
        print(json.dumps({"duration_ms": duration_ms, "silences": []}), flush=True)
        return 0
    audio_trim = audio[: n_frames * window]
    probs = vad(audio_trim, num_samples=window)
    probs_arr = np.asarray(probs, dtype=np.float32).reshape(-1)
    n_frames = min(len(probs_arr), n_frames)

    frames = audio_trim[: n_frames * window].reshape(n_frames, window)
    rms = np.sqrt(np.mean(frames * frames, axis=1) + 1e-12)
    rms_db = 20.0 * np.log10(rms)

    # Active if EITHER Silero VAD hears speech OR energy is above the RMS floor.
    is_silent = (probs_arr[:n_frames] < args.vad_threshold) & (rms_db <= args.rms_floor_db)

    frame_ms = (window / float(sr)) * 1000.0
    min_ms = max(100.0, args.min_duration * 1000.0)
    silences: list[list[int]] = []
    start_idx: int | None = None

    for idx in range(n_frames):
        if is_silent[idx]:
            if start_idx is None:
                start_idx = idx
        else:
            if start_idx is not None:
                s_ms = int(round(start_idx * frame_ms))
                e_ms = int(round(idx * frame_ms))
                if (e_ms - s_ms) >= min_ms:
                    silences.append([s_ms, e_ms])
                start_idx = None

    if start_idx is not None:
        s_ms = int(round(start_idx * frame_ms))
        e_ms = duration_ms
        if (e_ms - s_ms) >= min_ms:
            silences.append([s_ms, e_ms])

    print(json.dumps({"duration_ms": duration_ms, "silences": silences}), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
