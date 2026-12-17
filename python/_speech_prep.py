"""Shared single-stage, noise-floor-aware speech preprocessing for Lowbeam ASR workers.

Uses pure stdlib + numpy + soundfile + FFmpeg so it works identically across both
.venv-audio and .venv-qwen without heavy framework imports.
"""
from __future__ import annotations

import argparse
import os
import subprocess
import tempfile

import numpy as np
import soundfile as sf

DEFAULT_FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"


def resolve_ffmpeg(ffmpeg_override: str = "") -> str:
    """Return the preferred FFmpeg executable path."""
    if ffmpeg_override and os.path.exists(ffmpeg_override):
        return ffmpeg_override
    if os.path.exists(DEFAULT_FFMPEG):
        return DEFAULT_FFMPEG
    return "ffmpeg"


def load_16k_mono_raw(
    input_path: str,
    ffmpeg_override: str = "",
    audio_stream: int | None = None,
) -> np.ndarray:
    """Decode and downmix any media/WAV file to 16 kHz mono float32 with 80 Hz high-pass only."""
    ffmpeg = resolve_ffmpeg(ffmpeg_override)
    with tempfile.TemporaryDirectory(prefix="lowbeam_prep_") as tmp:
        wav16 = os.path.join(tmp, "raw16.wav")
        base_cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", input_path]
        tail = ["-vn", "-af", "highpass=f=80", "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le", wav16]

        if audio_stream is not None:
            cmd = base_cmd + ["-map", f"0:a:{max(0, int(audio_stream))}"] + tail
            res = subprocess.run(cmd, capture_output=True, text=True)
            if res.returncode != 0 or not os.path.exists(wav16):
                subprocess.run(base_cmd + tail, check=True)
        else:
            subprocess.run(base_cmd + tail, check=True)

        audio, _ = sf.read(wav16, dtype="float32")
        if audio.ndim > 1:
            audio = audio.mean(axis=1)
        return audio.astype(np.float32, copy=False)


def prepare_speech_audio(audio: np.ndarray, quiet: bool = False, sr: int = 16000) -> np.ndarray:
    """Single-stage noise-floor-aware local speech leveling with asymmetric attack/release and soft limiter."""
    if audio.size == 0:
        return audio.astype(np.float32, copy=False)

    x = audio.astype(np.float32, copy=False)
    frame_len = max(1, int(0.05 * sr))
    n_frames = max(1, int(np.ceil(len(x) / float(frame_len))))
    pad_len = (n_frames * frame_len) - len(x)
    padded = np.pad(x, (0, pad_len)) if pad_len > 0 else x
    frames = padded.reshape(n_frames, frame_len)
    frame_rms = np.sqrt(np.mean(np.square(frames), axis=1))

    active = frame_rms[frame_rms > 1e-6]
    noise_floor = max(1e-5, float(np.percentile(active, 15))) if active.size else 1e-5

    # Rolling 1.0 s (20-frame) 75th-percentile RMS so brief pauses don't pump hiss and 5 ms clicks don't suppress speech.
    half_win = 10
    local_rms = np.empty(n_frames, dtype=np.float32)
    for i in range(n_frames):
        lo = max(0, i - half_win)
        hi = min(n_frames, i + half_win + 1)
        local_rms[i] = float(np.percentile(frame_rms[lo:hi], 75))

    gate = noise_floor * (1.8 if quiet else 2.2)
    target_rms = 0.11
    max_gain = 10.0 if quiet else 4.0

    desired_gain = np.ones(n_frames, dtype=np.float32)
    speech_mask = local_rms > gate
    if np.any(speech_mask):
        desired_gain[speech_mask] = np.clip(target_rms / np.maximum(local_rms[speech_mask], 1e-6), 1.0, max_gain)

    # Asymmetric smoothing: fast attack down when gain decreases, gentle ramp up.
    smoothed = np.empty(n_frames, dtype=np.float32)
    cur = float(desired_gain[0])
    smoothed[0] = cur
    alpha_down = 0.65
    alpha_up = 0.25
    for i in range(1, n_frames):
        tgt = float(desired_gain[i])
        alpha = alpha_down if tgt < cur else alpha_up
        cur = cur + alpha * (tgt - cur)
        smoothed[i] = cur

    frame_centers = np.minimum(len(x) - 1, (np.arange(n_frames) * frame_len) + (frame_len // 2)).astype(np.float64)
    sample_idx = np.arange(len(x), dtype=np.float64)
    sample_gain = np.interp(sample_idx, frame_centers, smoothed).astype(np.float32)

    scaled = x * sample_gain
    abs_x = np.abs(scaled)
    over = abs_x > 0.85
    if np.any(over):
        scaled = np.where(
            over,
            np.sign(scaled) * (0.85 + 0.10 * np.tanh((abs_x - 0.85) / 0.10)),
            scaled,
        )
    return np.clip(scaled, -0.95, 0.95).astype(np.float32, copy=False)


def load_leveled_16k_mono(
    input_path: str,
    quiet: bool = False,
    ffmpeg_override: str = "",
    audio_stream: int | None = None,
) -> np.ndarray:
    """Decode and run single-stage noise-floor-aware speech leveling to 16 kHz mono float32."""
    raw = load_16k_mono_raw(input_path, ffmpeg_override=ffmpeg_override, audio_stream=audio_stream)
    return prepare_speech_audio(raw, quiet=quiet, sr=16000)


def level_chunk_for_asr(chunk: np.ndarray, quiet: bool = False, sr: int = 16000) -> np.ndarray:
    """Safe clamp; only applies gentle fallback gain if an entire chunk was passed un-leveled."""
    if chunk.size == 0:
        return chunk.astype(np.float32, copy=False)
    peak = float(np.max(np.abs(chunk)))
    rms = float(np.sqrt(np.mean(np.square(chunk))))
    if peak < 0.12 and rms > 0.002:
        gain = min(4.0 if quiet else 2.5, 0.11 / rms)
        return np.clip(chunk.astype(np.float32, copy=False) * gain, -0.95, 0.95).astype(np.float32, copy=False)
    return np.clip(chunk, -0.95, 0.95).astype(np.float32, copy=False)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--quiet", action="store_true")
    ap.add_argument("--ffmpeg", default="")
    args = ap.parse_args()

    audio = load_leveled_16k_mono(args.input, quiet=args.quiet, ffmpeg_override=args.ffmpeg)
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    sf.write(args.output, audio, 16000, subtype="PCM_16")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
