"""Shared speech-safe audio preprocessing for Lowbeam ASR workers.

Uses pure stdlib + numpy + soundfile + FFmpeg so it works identically across both
.venv-audio and .venv-qwen without heavy framework imports.
"""
from __future__ import annotations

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


def speech_level_filter(quiet: bool = False) -> str:
    """Build an FFmpeg filter chain that lifts quiet speech without clipping peaks."""
    if quiet:
        return (
            "highpass=f=80,"
            "speechnorm=e=10:c=2:t=0.005:r=0.002:f=0.002:p=0.82:l=1,"
            "alimiter=limit=0.92:attack=2:release=40:level=disabled"
        )
    return (
        "highpass=f=80,"
        "speechnorm=e=4:c=2:t=0.012:r=0.0015:f=0.0015:p=0.82:l=1,"
        "alimiter=limit=0.92:attack=2:release=40:level=disabled"
    )


def load_leveled_16k_mono(
    input_path: str,
    quiet: bool = False,
    ffmpeg_override: str = "",
    audio_stream: int | None = None,
) -> np.ndarray:
    """Decode, speech-level, and resample any media/WAV file to 16 kHz mono float32."""
    ffmpeg = resolve_ffmpeg(ffmpeg_override)
    af = speech_level_filter(quiet=quiet)
    with tempfile.TemporaryDirectory(prefix="lowbeam_prep_") as tmp:
        wav16 = os.path.join(tmp, "leveled16.wav")
        base_cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", input_path]
        tail = ["-vn", "-af", af, "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le", wav16]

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
        return np.clip(audio, -0.96, 0.96).astype(np.float32, copy=False)


def level_chunk_for_asr(chunk: np.ndarray, quiet: bool = False, sr: int = 16000) -> np.ndarray:
    """Apply per-chunk active-RMS gain with smooth tanh soft limiting for ASR."""
    if chunk.size == 0:
        return chunk.astype(np.float32, copy=False)

    frame_len = max(1, int(0.05 * sr))
    n_frames = max(1, len(chunk) // frame_len)
    trimmed = chunk[: n_frames * frame_len].reshape(n_frames, frame_len)
    frame_rms = np.sqrt(np.mean(np.square(trimmed), axis=1))
    top_half = np.sort(frame_rms)[n_frames // 2 :]
    active_rms = float(np.mean(top_half)) if top_half.size else float(np.sqrt(np.mean(np.square(chunk))))

    if not (0.0018 < active_rms < 0.095):
        return np.clip(chunk, -0.96, 0.96).astype(np.float32, copy=False)

    max_gain = 6.0 if quiet else 3.0
    gain = min(max_gain, 0.115 / active_rms)
    scaled = chunk.astype(np.float32, copy=False) * gain
    abs_x = np.abs(scaled)
    over = abs_x > 0.86
    if np.any(over):
        limited = np.where(
            over,
            np.sign(scaled) * (0.86 + 0.10 * np.tanh((abs_x - 0.86) / 0.10)),
            scaled,
        )
        return np.clip(limited, -0.96, 0.96).astype(np.float32, copy=False)
    return np.clip(scaled, -0.96, 0.96).astype(np.float32, copy=False)
