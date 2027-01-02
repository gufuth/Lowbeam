"""Fast local ASR via NVIDIA Parakeet-TDT-0.6B-v3 ONNX (CUDAExecutionProvider) in .venv-audio.
Segments audio with Silero VAD (falling back to 25s chunks) and emits clean SubRip (.srt) cues.
Exits immediately with 0 MB idle VRAM.
"""
import argparse
import os
import sys
import _ort_cuda  # noqa: F401 - register torch/lib CUDA DLLs before onnxruntime
import numpy as np
import onnx_asr
from silero_vad import get_speech_timestamps, load_silero_vad

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import _speech_prep  # noqa: E402

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"


def _fmt_srt_time(sec: float) -> str:
    ms = max(0, int(round(sec * 1000.0)))
    h = ms // 3_600_000
    m = (ms % 3_600_000) // 60_000
    s = (ms % 60_000) // 1000
    rem = ms % 1000
    return f"{h:02d}:{m:02d}:{s:02d},{rem:03d}"


def _group_tokens_to_cues(
    tokens: list[str],
    timestamps: list[float],
    base_sec: float,
    seg_end_sec: float,
    keep_start_sec: float | None = None,
    keep_end_sec: float | None = None,
) -> list[tuple[float, float, str]]:
    def _in_keep(t: float) -> bool:
        if keep_start_sec is not None and t < keep_start_sec:
            return False
        if keep_end_sec is not None and t >= keep_end_sec:
            return False
        return True

    if not tokens:
        return []
    cues: list[tuple[float, float, str]] = []
    cur_text = ""
    cur_start: float | None = None
    cur_end: float = base_sec

    for idx, tok in enumerate(tokens):
        t = base_sec + float(timestamps[idx]) if idx < len(timestamps) else cur_end
        next_t = base_sec + float(timestamps[idx + 1]) if idx + 1 < len(timestamps) else min(seg_end_sec, t + 0.35)
        if not _in_keep(t):
            continue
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


def _write_srt_atomic(path: str, content: str) -> None:
    out_path = os.path.abspath(path)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    _, ext = os.path.splitext(out_path)
    ext = ext or ".srt"
    tmp_out = out_path + ".part" + ext
    try:
        with open(tmp_out, "w", encoding="utf-8") as f:
            f.write(content)
        os.replace(tmp_out, out_path)
    finally:
        if os.path.exists(tmp_out):
            try:
                os.remove(tmp_out)
            except OSError:
                pass


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--audio-stream", type=int, default=0)
    ap.add_argument("--language", default="auto")
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    sr = 16000
    print("PROGRESS 5|Loading audio…", flush=True)
    audio = _speech_prep.load_leveled_16k_mono(args.input, quiet=args.quiet, audio_stream=args.audio_stream)

    total_sec = len(audio) / float(sr)
    if total_sec < 0.1:
        _write_srt_atomic(args.output, "")
        print("PROGRESS 100", flush=True)
        return 0

    vad_model = load_silero_vad()
    speech_segs = get_speech_timestamps(
        audio, vad_model, sampling_rate=sr,
        threshold=0.18 if args.quiet else 0.26,
        min_speech_duration_ms=160 if args.quiet else 250,
        min_silence_duration_ms=280 if args.quiet else 380,
        max_speech_duration_s=24.0,
    )
    if not speech_segs:
        win = int(20.0 * sr)
        step = int(19.5 * sr)
        speech_segs = [{"start": s, "end": min(len(audio), s + win)} for s in range(0, len(audio), step)]

    annotated_segs: list[dict] = []
    overlap_samples = int(0.35 * sr)
    tight_gap_samples = int(0.15 * sr)
    for i, seg in enumerate(speech_segs):
        raw_s = int(seg["start"])
        raw_e = int(seg["end"])
        prev_e = int(speech_segs[i - 1]["end"]) if i > 0 else -10 * sr
        next_s = int(speech_segs[i + 1]["start"]) if i + 1 < len(speech_segs) else len(audio) + 10 * sr
        tight_prev = (raw_s - prev_e) < tight_gap_samples
        tight_next = (next_s - raw_e) < tight_gap_samples
        s_idx = max(0, raw_s - (overlap_samples if tight_prev else int(0.12 * sr)))
        e_idx = min(len(audio), raw_e + (overlap_samples if tight_next else int(0.15 * sr)))
        keep_s = (0.5 * (prev_e + raw_s) / float(sr)) if tight_prev else None
        keep_e = (0.5 * (raw_e + next_s) / float(sr)) if tight_next else None
        annotated_segs.append({"s_idx": s_idx, "e_idx": e_idx, "keep_s": keep_s, "keep_e": keep_e})

    ort = _ort_cuda.get_ort()
    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    model = onnx_asr.load_model("nemo-parakeet-tdt-0.6b-v3", providers=providers).with_timestamps()
    print(f"ENGINE=parakeet_tdt_v3 ({providers[0]})", flush=True)
    print("PROGRESS 10|Transcribing speech…", flush=True)

    all_cues: list[tuple[float, float, str]] = []
    for idx, seg in enumerate(annotated_segs):
        s_idx = int(seg["s_idx"])
        e_idx = int(seg["e_idx"])
        chunk = audio[s_idx:e_idx]
        if len(chunk) < int(0.15 * sr):
            continue
        res = model.recognize(chunk, sample_rate=sr)
        base_sec = s_idx / float(sr)
        seg_end_sec = e_idx / float(sr)
        if hasattr(res, "tokens") and hasattr(res, "timestamps") and res.tokens:
            all_cues.extend(_group_tokens_to_cues(list(res.tokens), list(res.timestamps), base_sec, seg_end_sec, seg["keep_s"], seg["keep_e"]))
        elif hasattr(res, "text") and res.text and res.text.strip():
            all_cues.append((base_sec, seg_end_sec, res.text.strip()))
        elif isinstance(res, str) and res.strip():
            all_cues.append((base_sec, seg_end_sec, res.strip()))

        if (idx + 1) % 5 == 0 or idx + 1 == len(annotated_segs):
            pct = min(94, 10 + int(((idx + 1) / len(annotated_segs)) * 84))
            print(f"PROGRESS {pct}", flush=True)

    print("PROGRESS 95|Saving subtitles…", flush=True)
    srt_text = "".join(
        f"{i}\n{_fmt_srt_time(st)} --> {_fmt_srt_time(en)}\n{txt}\n\n"
        for i, (st, en, txt) in enumerate(all_cues, 1)
    )
    _write_srt_atomic(args.output, srt_text)
    print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
