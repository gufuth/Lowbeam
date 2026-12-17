"""Fast local ASR via NVIDIA Parakeet-TDT-0.6B-v3 ONNX (CUDAExecutionProvider) in .venv-audio.
Segments audio with Silero VAD (falling back to 25s chunks) and emits clean SubRip (.srt) cues.
Exits immediately with 0 MB idle VRAM.
"""
import argparse
import os
import subprocess
import tempfile
import _ort_cuda  # noqa: F401 - register torch/lib CUDA DLLs before onnxruntime
import numpy as np
import onnx_asr
import soundfile as sf
from silero_vad import get_speech_timestamps, load_silero_vad

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"


def _fmt_srt_time(sec: float) -> str:
    ms = max(0, int(round(sec * 1000.0)))
    h = ms // 3_600_000
    m = (ms % 3_600_000) // 60_000
    s = (ms % 60_000) // 1000
    rem = ms % 1000
    return f"{h:02d}:{m:02d}:{s:02d},{rem:03d}"


def _extract_16k_mono(input_path: str, wav_path: str, audio_stream: int = 0) -> None:
    ffmpeg = FFMPEG if os.path.exists(FFMPEG) else "ffmpeg"
    cmd = [
        ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
        "-i", input_path,
        "-map", f"0:a:{audio_stream}",
        "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le",
        wav_path,
    ]
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0:
        # Fallback if explicit stream index absent
        cmd_fb = [
            ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
            "-i", input_path, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le", wav_path,
        ]
        subprocess.run(cmd_fb, check=True)


def _group_tokens_to_cues(tokens: list[str], timestamps: list[float], base_sec: float, seg_end_sec: float) -> list[tuple[float, float, str]]:
    if not tokens:
        return []
    cues: list[tuple[float, float, str]] = []
    cur_text = ""
    cur_start: float | None = None
    cur_end: float = base_sec

    for idx, tok in enumerate(tokens):
        t = base_sec + float(timestamps[idx]) if idx < len(timestamps) else cur_end
        next_t = base_sec + float(timestamps[idx + 1]) if idx + 1 < len(timestamps) else min(seg_end_sec, t + 0.35)
        if cur_start is None:
            cur_start = t
        cur_text += tok
        cur_end = max(cur_start + 0.25, next_t)

        trimmed = cur_text.strip()
        ends_sentence = trimmed.endswith((".", "!", "?", "…"))
        too_long = len(trimmed) >= 74 and (tok.startswith(" ") or ends_sentence)
        long_pause = (idx + 1 < len(timestamps)) and ((base_sec + float(timestamps[idx + 1])) - cur_end > 0.85)
        if trimmed and ((ends_sentence and len(trimmed) >= 18) or too_long or long_pause):
            cues.append((cur_start, cur_end, trimmed))
            cur_text = ""
            cur_start = None

    rem = cur_text.strip()
    if rem and cur_start is not None:
        cues.append((cur_start, max(cur_start + 0.4, min(seg_end_sec, cur_end)), rem))
    return cues


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--audio-stream", type=int, default=0)
    ap.add_argument("--language", default="auto")
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    with tempfile.TemporaryDirectory(prefix="lowbeam_parakeet_") as tmp:
        wav16 = os.path.join(tmp, "audio16.wav")
        _extract_16k_mono(args.input, wav16, args.audio_stream)
        audio, sr = sf.read(wav16, dtype="float32")
        if audio.ndim > 1:
            audio = audio.mean(axis=1)

        total_sec = len(audio) / float(sr)
        if total_sec < 0.1:
            os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
            with open(args.output, "w", encoding="utf-8") as f:
                f.write("")
            return 0

        vad_model = load_silero_vad()
        vad_audio = audio
        if args.quiet:
            rms = float(np.sqrt(np.mean(audio * audio))) if audio.size else 0.0
            peak = float(np.max(np.abs(audio))) if audio.size else 0.0
            if rms > 1e-4 and peak < 0.18:
                gain = min(6.0, 0.25 / rms)
                vad_audio = np.clip(audio * gain, -1.0, 1.0)
        speech_segs = get_speech_timestamps(
            vad_audio, vad_model, sampling_rate=sr,
            threshold=0.14 if args.quiet else 0.24,
            min_speech_duration_ms=160 if args.quiet else 250,
            min_silence_duration_ms=300 if args.quiet else 400,
            max_speech_duration_s=24.0,
        )
        if not speech_segs:
            speech_segs = [{"start": 0, "end": len(audio)}]

        ort = _ort_cuda.get_ort()
        providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
        model = onnx_asr.load_model("nemo-parakeet-tdt-0.6b-v3", providers=providers).with_timestamps()
        print(f"ENGINE=parakeet_tdt_v3 ({providers[0]})", flush=True)

        all_cues: list[tuple[float, float, str]] = []
        for idx, seg in enumerate(speech_segs):
            s_idx = max(0, int(seg["start"]) - int(0.12 * sr))
            e_idx = min(len(audio), int(seg["end"]) + int(0.15 * sr))
            chunk = audio[s_idx:e_idx]
            if len(chunk) < int(0.15 * sr):
                continue
            res = model.recognize(chunk, sample_rate=sr)
            base_sec = s_idx / float(sr)
            seg_end_sec = e_idx / float(sr)
            if hasattr(res, "tokens") and hasattr(res, "timestamps") and res.tokens:
                all_cues.extend(_group_tokens_to_cues(list(res.tokens), list(res.timestamps), base_sec, seg_end_sec))
            elif hasattr(res, "text") and res.text and res.text.strip():
                all_cues.append((base_sec, seg_end_sec, res.text.strip()))
            elif isinstance(res, str) and res.strip():
                all_cues.append((base_sec, seg_end_sec, res.strip()))

            if (idx + 1) % 5 == 0 or idx + 1 == len(speech_segs):
                pct = min(95, 10 + int(((idx + 1) / len(speech_segs)) * 85))
                print(f"PROGRESS {pct}", flush=True)

        os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
        with open(args.output, "w", encoding="utf-8") as f:
            for i, (st, en, txt) in enumerate(all_cues, 1):
                f.write(f"{i}\n{_fmt_srt_time(st)} --> {_fmt_srt_time(en)}\n{txt}\n\n")
        print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
