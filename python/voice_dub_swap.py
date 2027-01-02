"""Qwen3-TTS Voice-Cloned Video Dubbing & Uploaded-Voice Swap for Lowbeam.

Runs in .venv-qwen using Apache-2.0 `Qwen/Qwen3-TTS-12Hz-0.6B-Base` (~2.5-3.5 GB VRAM, 0 MB idle).
Supports two flagship workflows:
1. Auto-Dub Foreign Video in Original Speaker's Voice:
   - Automatically finds the cleanest 5-8s speech window from the isolated vocal track (`--auto-ref-from`).
   - Clones the original speaker's voice (consistent pinned seed + precomputed speaker prompt) to speak
     every translated subtitle line from `--srt` at its exact timestamp.
   - Mixes cleanly back over the original background effects/music track (`--bg-audio`) with gentle ducking.
2. Swap Voice to Uploaded Sample (`--voice-ref <any wav/mp3/m4a/mp4>`):
   - Extracts a clean 5-8s reference sample from the user's uploaded voice file (no manual transcript needed).
   - Re-voices every spoken line from `--srt` in that uploaded voice, preserving timing & background audio.
"""
from __future__ import annotations

import argparse
import gc
import os
import re
import shutil
import subprocess
import tempfile
from dataclasses import dataclass

import numpy as np
import soundfile as sf
import torch

from _video_pipe import FFMPEG_DEFAULT, FFPROBE_DEFAULT, resolve_bin

FFMPEG = resolve_bin(FFMPEG_DEFAULT, "ffmpeg")
FFPROBE = resolve_bin(FFPROBE_DEFAULT, "ffprobe")
DEFAULT_MODEL_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "Qwen3TTS",
    "0.6B-Base",
)

LANG_MAP = {
    "english": "English",
    "spanish": "Spanish",
    "french": "French",
    "german": "German",
    "italian": "Italian",
    "portuguese": "Portuguese",
    "japanese": "Japanese",
    "korean": "Korean",
    "chinese": "Chinese",
    "russian": "Russian",
    "auto": "Auto",
}


@dataclass
class SrtCue:
    start_sec: float
    end_sec: float
    text: str


_TS_RE = re.compile(r"(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)")
_TAG_RE = re.compile(r"^\s*\[[^\]]+\]\s*$")


def _parse_srt(path: str) -> list[SrtCue]:
    raw = open(path, "r", encoding="utf-8", errors="replace").read()
    blocks = re.split(r"\r?\n\r?\n+", raw.strip())
    cues: list[SrtCue] = []
    for blk in blocks:
        lines = [ln.strip() for ln in blk.splitlines() if ln.strip()]
        if len(lines) < 2:
            continue
        ts_idx = 0 if _TS_RE.search(lines[0]) else (1 if len(lines) > 1 and _TS_RE.search(lines[1]) else -1)
        if ts_idx < 0:
            continue
        m = _TS_RE.search(lines[ts_idx])
        if not m:
            continue
        h1, m1, s1, ms1, h2, m2, s2, ms2 = [int(x) for x in m.groups()]
        st = h1 * 3600 + m1 * 60 + s1 + ms1 / 1000.0
        en = h2 * 3600 + m2 * 60 + s2 + ms2 / 1000.0
        text_lines = [ln for ln in lines[ts_idx + 1 :] if not _TAG_RE.match(ln)]
        text = " ".join(text_lines).strip()
        # Strip inline SDH tags [Music], HTML tags <i>/<b>, and ASS tags {\an8} from spoken TTS lines.
        text = re.sub(r"\[[^\]]+\]", "", text)
        text = re.sub(r"<[^>]+>", "", text)
        text = re.sub(r"\{[^}]+\}", "", text)
        text = re.sub(r"\s+", " ", text).strip()
        if text and en > st + 0.15:
            cues.append(SrtCue(st, en, text))
    return cues


def _extract_clean_ref_wav(src_path: str, out_wav: str, max_sec: float = 7.0, ffmpeg: str | None = None) -> None:
    """Extract the highest-speech-energy 5-7s window as 24 kHz mono WAV (prevents pitch drift in Qwen3-TTS)."""
    ff = ffmpeg or FFMPEG
    tmp_full = out_wav + ".full.wav"
    for scan_start, scan_len in ((0.0, 90.0), (90.0, 180.0)):
        cmd = [ff, "-hide_banner", "-loglevel", "error", "-y"]
        if scan_start > 0:
            cmd += ["-ss", f"{scan_start:.1f}"]
        cmd += ["-i", src_path, "-t", f"{scan_len:.1f}", "-vn", "-ac", "1", "-ar", "24000", "-c:a", "pcm_s16le", tmp_full]
        r = subprocess.run(cmd, capture_output=True)
        if r.returncode != 0 or not os.path.isfile(tmp_full) or os.path.getsize(tmp_full) < 2048:
            if scan_start == 0:
                raise RuntimeError("Could not extract any audio from the speaker reference file.")
            break
        try:
            data, sr = sf.read(tmp_full, dtype="float32")
            if data.ndim > 1:
                data = data.mean(axis=1)
            total = len(data)
            win = min(total, int(sr * max_sec))
            if total <= win:
                best = data
            else:
                step = max(1, sr // 2)
                best_start = 0
                best_score = -1.0
                for s in range(0, total - win + 1, step):
                    seg = data[s : s + win]
                    rms = float(np.sqrt(np.mean(seg * seg) + 1e-12))
                    active = float(np.mean(np.abs(seg) > 0.015))
                    score = rms * (0.4 + active)
                    if score > best_score:
                        best_score = score
                        best_start = s
                best = data[best_start : best_start + win]
            peak = float(np.max(np.abs(best))) if len(best) else 0.0
            rms_best = float(np.sqrt(np.mean(best * best) + 1e-12)) if len(best) else 0.0
            if peak > 0.005 and rms_best > 0.001:
                best = best * (0.88 / peak)
                sf.write(out_wav, best, sr, subtype="PCM_16")
                return
        finally:
            if os.path.isfile(tmp_full):
                try:
                    os.remove(tmp_full)
                except OSError:
                    pass
    raise RuntimeError("No audible voice was found in the reference audio sample.")


_RUBBERBAND_CHECKED = False
_RUBBERBAND_AVAILABLE = False


def _has_rubberband(ff: str) -> bool:
    global _RUBBERBAND_CHECKED, _RUBBERBAND_AVAILABLE
    if not _RUBBERBAND_CHECKED:
        _RUBBERBAND_CHECKED = True
        try:
            r = subprocess.run([ff, "-hide_banner", "-filters"], capture_output=True, text=True, timeout=10)
            _RUBBERBAND_AVAILABLE = "rubberband" in (r.stdout or "")
        except Exception:
            _RUBBERBAND_AVAILABLE = False
    return _RUBBERBAND_AVAILABLE


def _fit_audio_to_duration(wav: np.ndarray, sr: int, target_sec: float, tmp_dir: str, idx: int, ffmpeg: str | None = None) -> np.ndarray:
    """Time-stretch synthesized speech cleanly (preferring FFmpeg librubberband with formant preservation, falling back to atempo)."""
    ff = ffmpeg or FFMPEG
    cur_sec = len(wav) / float(sr)
    if cur_sec <= target_sec * 1.03 or target_sec < 0.25:
        return wav
    ratio = min(1.85, max(0.85, cur_sec / max(0.25, target_sec)))
    if abs(ratio - 1.0) < 0.04:
        return wav
    in_p = os.path.join(tmp_dir, f"c_{idx}_in.wav")
    out_p = os.path.join(tmp_dir, f"c_{idx}_out.wav")
    sf.write(in_p, wav, sr, subtype="PCM_16")
    if _has_rubberband(ff):
        af = f"rubberband=tempo={ratio:.4f}:pitch=1.0:formant=preserved"
    else:
        stages: list[str] = []
        rem = ratio
        while rem > 2.0:
            stages.append("atempo=2.0")
            rem /= 2.0
        stages.append(f"atempo={rem:.4f}")
        af = ",".join(stages)
    try:
        subprocess.run(
            [
                ff, "-hide_banner", "-loglevel", "error", "-y",
                "-i", in_p, "-filter:a", af, "-ar", str(sr), "-ac", "1", out_p,
            ],
            check=True,
        )
        fitted, _ = sf.read(out_p, dtype="float32")
        if fitted.ndim > 1:
            fitted = fitted.mean(axis=1)
        return fitted
    except Exception:
        return wav
    finally:
        for p in (in_p, out_p):
            if os.path.isfile(p):
                try:
                    os.remove(p)
                except OSError:
                    pass


def _probe_duration(path: str, ffprobe: str | None = None) -> float:
    ffp = ffprobe or FFPROBE
    out = subprocess.check_output(
        [ffp, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path],
        text=True,
    ).strip()
    return max(0.5, float(out))


def _has_real_video(path: str, ffprobe: str | None = None) -> bool:
    ffp = ffprobe or FFPROBE
    out = subprocess.check_output(
        [ffp, "-v", "error", "-select_streams", "v", "-show_entries", "stream=codec_type,disposition=attached_pic", "-of", "csv=p=0", path],
        text=True,
    )
    for ln in out.splitlines():
        p = [x.strip().lower() for x in ln.split(",")]
        if p and p[0] == "video" and (len(p) < 2 or p[1] != "1"):
            return True
    return False


def main() -> int:
    ap = argparse.ArgumentParser(description="Qwen3-TTS Voice-Cloned Video Dubbing & Custom Voice Swap.")
    ap.add_argument("--input", default="")
    ap.add_argument("--srt", default="")
    ap.add_argument("--output", default="")
    ap.add_argument("--language", default="English")
    ap.add_argument("--voice-ref", default="", help="Optional uploaded voice sample (WAV/MP3/MP4) to swap to.")
    ap.add_argument("--auto-ref-from", default="", help="Optional isolated vocal stem to clone original speaker.")
    ap.add_argument("--bg-audio", default="", help="Optional background music/effects WAV to preserve underneath.")
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--model-dir", default=DEFAULT_MODEL_DIR)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()

    ff = resolve_bin(args.ffmpeg or FFMPEG_DEFAULT, "ffmpeg")
    ffp = resolve_bin(args.ffprobe or FFPROBE_DEFAULT, "ffprobe")

    if args.self_test:
        from qwen_tts import Qwen3TTSModel
        assert Qwen3TTSModel is not None and os.path.isdir(args.model_dir)
        print(f"QWEN3_TTS_SELF_TEST_OK cuda={torch.cuda.is_available()}", flush=True)
        return 0

    inp = os.path.abspath(args.input)
    srt_path = os.path.abspath(args.srt)
    out_path = os.path.abspath(args.output)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input media not found: {inp}")
    if not os.path.isfile(srt_path):
        raise FileNotFoundError(f"Subtitle SRT not found: {srt_path}")
    if not os.path.isdir(args.model_dir):
        raise FileNotFoundError(f"Qwen3-TTS model folder missing: {args.model_dir}")

    start = max(0.0, float(args.start))
    total_dur = float(args.duration) if args.duration and args.duration > 0 else max(1.0, _probe_duration(inp, ffp) - start)
    cues = _parse_srt(srt_path)
    # Keep cues intersecting [start, start + total_dur]
    end_bound = start + total_dur
    active_cues = [
        SrtCue(max(0.0, c.start_sec - start), min(total_dur, c.end_sec - start), c.text)
        for c in cues
        if c.end_sec > start + 0.05 and c.start_sec < end_bound - 0.05
    ]
    if not active_cues:
        raise RuntimeError("No spoken subtitle lines were found in this section to dub or voice-swap.")

    lang_norm = LANG_MAP.get((args.language or "English").strip().lower(), "English")
    device = "cuda" if torch.cuda.is_available() else "cpu"
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    from qwen_tts import Qwen3TTSModel

    with tempfile.TemporaryDirectory(prefix="lowbeam_vdub_") as tmp:
        ref_source = args.voice_ref if (args.voice_ref and os.path.isfile(args.voice_ref)) else (
            args.auto_ref_from if (args.auto_ref_from and os.path.isfile(args.auto_ref_from)) else inp
        )
        ref_wav = os.path.join(tmp, "speaker_ref_24k.wav")
        print("PROGRESS 8|Analyzing speaker voice sample…", flush=True)
        _extract_clean_ref_wav(ref_source, ref_wav, max_sec=7.0, ffmpeg=ff)

        print("PROGRESS 15|Loading Qwen3-TTS voice cloner…", flush=True)
        tts = Qwen3TTSModel.from_pretrained(
            args.model_dir,
            device_map=device,
            dtype=dtype,
        )
        try:
            prompt_items = tts.create_voice_clone_prompt(
                ref_audio=ref_wav,
                ref_text=None,
                x_vector_only_mode=True,
            )
            out_sr = 24000
            timeline: np.ndarray | None = None
            speech_env: np.ndarray | None = None

            total_cues = len(active_cues)
            for idx, cue in enumerate(active_cues):
                # Pin one deterministic seed so voice timbre stays locked across the entire video.
                torch.manual_seed(42)
                if device == "cuda":
                    torch.cuda.manual_seed_all(42)

                wavs, sr = tts.generate_voice_clone(
                    text=cue.text,
                    language=lang_norm,
                    voice_clone_prompt=prompt_items,
                )
                out_sr = int(sr)
                if timeline is None:
                    n_samples = int(round((total_dur + 1.0) * out_sr))
                    timeline = np.zeros(n_samples, dtype=np.float32)
                    speech_env = np.zeros(n_samples, dtype=np.float32)

                seg = np.asarray(wavs[0], dtype=np.float32).reshape(-1)
                # Trim leading/trailing dead silence from generated line
                nz = np.nonzero(np.abs(seg) > 0.008)[0]
                if len(nz) > 0:
                    pad = int(out_sr * 0.03)
                    seg = seg[max(0, nz[0] - pad) : min(len(seg), nz[-1] + pad)]

                next_start = active_cues[idx + 1].start_sec if idx + 1 < total_cues else total_dur
                hard_cap = max(0.25, next_start - cue.start_sec - 0.04)
                slot_sec = min(hard_cap, max(cue.end_sec - cue.start_sec, hard_cap * 0.95))
                seg = _fit_audio_to_duration(seg, out_sr, slot_sec, tmp, idx, ffmpeg=ff)

                pos = int(round(cue.start_sec * out_sr))
                max_end = min(len(timeline), int(round(next_start * out_sr)) - int(out_sr * 0.02) if idx + 1 < total_cues else int(round(total_dur * out_sr)))
                take = max(0, min(len(seg), max_end - pos))
                if take > 0:
                    placed = seg[:take].copy()
                    # Smooth 20ms fade-out prevents clicks or harsh chops at cue boundaries.
                    fade = min(int(out_sr * 0.02), take // 4)
                    if fade > 4:
                        placed[-fade:] *= np.linspace(1.0, 0.0, fade, dtype=np.float32)
                    timeline[pos : pos + take] += placed
                    speech_env[pos : pos + take] = 1.0

                pct = 20 + int(((idx + 1) / max(1, total_cues)) * 65)
                print(f"PROGRESS {pct}|Voicing line {idx + 1}/{total_cues}…", flush=True)

            peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
            print(f"PEAK_VRAM_MB={peak_mb}", flush=True)
        finally:
            del tts
            gc.collect()
            if device == "cuda":
                torch.cuda.empty_cache()

        assert timeline is not None and speech_env is not None
        print("PROGRESS 88|Mixing cloned voice with original background sound…", flush=True)
        # Normalize dubbed speech gently to -1 dB headroom
        sp_peak = float(np.max(np.abs(timeline)))
        if sp_peak > 1e-4:
            timeline = timeline * (0.85 / sp_peak)

        # Mix smoothly over separated background effects/music (with smooth -8 dB ducking during speech)
        final_stereo = np.stack([timeline, timeline], axis=1)
        if args.bg_audio and os.path.isfile(args.bg_audio):
            bg_24k = os.path.join(tmp, "bg_24k.wav")
            cmd_bg = [ff, "-hide_banner", "-loglevel", "error", "-y"]
            if start > 0.01:
                cmd_bg += ["-ss", f"{start:.3f}"]
            cmd_bg += ["-i", args.bg_audio, "-t", f"{total_dur:.3f}", "-ar", str(out_sr), "-ac", "2", "-c:a", "pcm_s16le", bg_24k]
            subprocess.run(cmd_bg, check=True)
            bg_data, _ = sf.read(bg_24k, dtype="float32")
            if bg_data.ndim == 1:
                bg_data = np.stack([bg_data, bg_data], axis=1)
            m_len = min(len(final_stereo), len(bg_data))
            k = max(1, int(out_sr * 0.12))
            env_smooth = np.convolve(speech_env[:m_len], np.ones(k, dtype=np.float32) / k, mode="same")
            duck = (1.0 - 0.58 * np.clip(env_smooth, 0.0, 1.0))[:, None]
            final_stereo[:m_len] = np.clip(final_stereo[:m_len] + bg_data[:m_len] * duck, -0.99, 0.99)

        mixed_wav = os.path.join(tmp, "dubbed_mix.wav")
        sf.write(mixed_wav, final_stereo[: int(round(total_dur * out_sr))], out_sr, subtype="PCM_16")

        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        has_vid = _has_real_video(inp, ffp) and not out_path.lower().endswith((".wav", ".mp3", ".m4a", ".flac", ".ogg"))
        if not has_vid:
            ext = os.path.splitext(out_path)[1].lower()
            tmp_out = out_path + f".part{ext or '.wav'}"
            try:
                if ext == ".wav" or not ext:
                    shutil.copy2(mixed_wav, tmp_out)
                else:
                    subprocess.run([ff, "-hide_banner", "-loglevel", "error", "-y", "-i", mixed_wav, tmp_out], check=True)
                shutil.move(tmp_out, out_path)
            finally:
                if os.path.isfile(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
        else:
            tmp_out = out_path + ".part.mp4"
            ss_args = ["-ss", f"{start:.3f}"] if start > 0.01 else []
            dur_args = ["-t", f"{total_dur:.3f}"] if args.duration and args.duration > 0 else []
            try:
                muxed = False
                if start <= 0.01:
                    cmd = [
                        ff, "-hide_banner", "-loglevel", "error", "-y",
                        *dur_args, "-i", inp,
                        "-i", mixed_wav,
                        "-map", "0:v:0", "-map", "1:a:0",
                        "-c:v", "copy", "-avoid_negative_ts", "make_zero",
                        "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
                        tmp_out,
                    ]
                    rc = subprocess.run(cmd, check=False).returncode
                    muxed = rc == 0 and os.path.isfile(tmp_out) and os.path.getsize(tmp_out) > 1024
                if not muxed:
                    for vcodec in (
                        ["-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p"],
                        ["-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"],
                    ):
                        if os.path.isfile(tmp_out):
                            os.remove(tmp_out)
                        cmd_fb = [
                            ff, "-hide_banner", "-loglevel", "error", "-y",
                            *ss_args, *dur_args, "-i", inp,
                            "-i", mixed_wav,
                            "-map", "0:v:0", "-map", "1:a:0",
                            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                            *vcodec,
                            "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
                            tmp_out,
                        ]
                        rc = subprocess.run(cmd_fb, check=False).returncode
                        if rc == 0 and os.path.isfile(tmp_out) and os.path.getsize(tmp_out) > 1024:
                            muxed = True
                            break
                if not muxed:
                    raise RuntimeError("FFmpeg failed to mux dubbed audio with video.")
                shutil.move(tmp_out, out_path)
            finally:
                if os.path.isfile(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass

        print("PROGRESS 100|Done", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
