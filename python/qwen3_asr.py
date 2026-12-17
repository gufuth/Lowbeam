"""Qwen3-ASR-1.7B + ForcedAligner-0.6B local subtitle generator for Lowbeam.

Runs in the isolated .venv-qwen environment (transformers==4.57.6) and emits
SRT cues with PROGRESS= and LIVE_UPDATED lines for Lowbeam's LocalTranscriptionService.
"""
from __future__ import annotations

import argparse
import gc
import os
import re
import time
from typing import Iterable

import numpy as np
import soundfile as sf
import torch
from qwen_asr import Qwen3ASRModel

LANG_NAME_MAP: dict[str, str | None] = {
    "auto": None,
    "bilingual_en_es": None,
    "en": "English",
    "es": "Spanish",
    "fr": "French",
    "pt": "Portuguese",
    "ja": "Japanese",
    "ko": "Korean",
    "de": "German",
    "it": "Italian",
    "zh": "Chinese",
    "ru": "Russian",
    "ar": "Arabic",
    "hi": "Hindi",
}


def _fmt_srt_time(seconds: float) -> str:
    ms_total = max(0, int(round(seconds * 1000.0)))
    hh = ms_total // 3_600_000
    mm = (ms_total % 3_600_000) // 60_000
    ss = (ms_total % 60_000) // 1_000
    ms = ms_total % 1_000
    return f"{hh:02d}:{mm:02d}:{ss:02d},{ms:03d}"


def _write_srt(cues: list[tuple[float, float, str]], out_path: str) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    tmp = f"{out_path}.tmp.{os.getpid()}"
    lines: list[str] = []
    for i, (start_s, end_s, text) in enumerate(cues, start=1):
        clean = re.sub(r"\s+", " ", text).strip()
        if not clean:
            continue
        if end_s <= start_s:
            end_s = start_s + 0.6
        lines.append(f"{i}\n{_fmt_srt_time(start_s)} --> {_fmt_srt_time(end_s)}\n{clean}\n")
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))
    os.replace(tmp, out_path)


def _split_audio_windows(audio: np.ndarray, sr: int, max_sec: float = 24.0, min_sec: float = 8.0) -> list[tuple[float, float, np.ndarray]]:
    total_samples = len(audio)
    if total_samples == 0:
        return []
    total_sec = total_samples / sr
    if total_sec <= max_sec:
        return [(0.0, total_sec, audio)]

    windows: list[tuple[float, float, np.ndarray]] = []
    hop = max(1, int(0.1 * sr))
    rms_frames = np.array([
        float(np.sqrt(np.mean(np.square(audio[i : i + hop]))))
        for i in range(0, total_samples, hop)
    ])

    cur_sample = 0
    while cur_sample < total_samples:
        target_end = min(total_samples, cur_sample + int(max_sec * sr))
        if target_end >= total_samples:
            windows.append((cur_sample / sr, total_samples / sr, audio[cur_sample:total_samples]))
            break

        search_start_frame = int((cur_sample + int(min_sec * sr)) / hop)
        search_end_frame = min(len(rms_frames) - 1, int(target_end / hop))
        if search_end_frame > search_start_frame:
            quiet_rel = int(np.argmin(rms_frames[search_start_frame : search_end_frame + 1]))
            cut_sample = min(total_samples, (search_start_frame + quiet_rel) * hop)
        else:
            cut_sample = target_end

        if cut_sample <= cur_sample:
            cut_sample = target_end

        windows.append((cur_sample / sr, cut_sample / sr, audio[cur_sample:cut_sample]))
        cur_sample = cut_sample

    return windows


def _cues_from_timestamps(
    text: str,
    time_stamps: Iterable[object] | None,
    offset_s: float,
    win_end_s: float,
) -> list[tuple[float, float, str]]:
    items = list(time_stamps) if time_stamps else []
    if not items:
        clean = text.strip()
        return [(offset_s, win_end_s, clean)] if clean else []

    cues: list[tuple[float, float, str]] = []
    buf_tokens: list[str] = []
    cue_start: float | None = None
    cue_end: float = offset_s

    for tok in items:
        t_text = str(getattr(tok, "text", "") or "").strip()
        if not t_text:
            continue
        t_start = offset_s + float(getattr(tok, "start_time", 0.0) or 0.0)
        t_end = offset_s + float(getattr(tok, "end_time", t_start - offset_s + 0.3) or (t_start - offset_s + 0.3))
        if cue_start is None:
            cue_start = t_start
        buf_tokens.append(t_text)
        cue_end = max(cue_end, t_end)

        duration = cue_end - cue_start
        ends_sentence = t_text[-1:] in ".?!。？！"
        ends_clause = t_text[-1:] in ",;:" and (len(buf_tokens) >= 6 or duration >= 2.8)
        if ends_sentence or ends_clause or len(buf_tokens) >= 12 or duration >= 4.5:
            joined = " ".join(buf_tokens).strip()
            if joined:
                cues.append((cue_start, min(win_end_s + 0.5, max(cue_end, cue_start + 0.45)), joined))
            buf_tokens.clear()
            cue_start = None

    if buf_tokens and cue_start is not None:
        joined = " ".join(buf_tokens).strip()
        if joined:
            cues.append((cue_start, min(win_end_s + 0.5, max(cue_end, cue_start + 0.45)), joined))

    if not cues and text.strip():
        cues.append((offset_s, win_end_s, text.strip()))
    return cues


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--live-output", default="")
    ap.add_argument("--language", default="auto")
    ap.add_argument("--start-sec", type=float, default=0.0)
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    audio, sr = sf.read(args.input, dtype="float32", always_2d=False)
    if audio.ndim > 1:
        audio = np.mean(audio, axis=1).astype(np.float32)
    if sr != 16000:
        # Fallback linear resample if non-16k wav is passed directly.
        n_out = max(1, int(round(len(audio) * (16000.0 / sr))))
        audio = np.interp(np.linspace(0, len(audio) - 1, n_out), np.arange(len(audio)), audio).astype(np.float32)
        sr = 16000

    if args.quiet and audio.size:
        rms = float(np.sqrt(np.mean(np.square(audio))))
        peak = float(np.max(np.abs(audio)))
        if rms > 1e-4 and peak < 0.18:
            gain = min(5.5, 0.24 / rms)
            audio = np.clip(audio * gain, -1.0, 1.0)

    windows = _split_audio_windows(audio, sr, max_sec=24.0, min_sec=8.0)
    if not windows:
        _write_srt([], args.output)
        print("PROGRESS=100", flush=True)
        return 0

    # Process from viewer start position first if provided.
    order = list(range(len(windows)))
    if args.start_sec > 0:
        start_idx = next((i for i, (_, e, _) in enumerate(windows) if e >= args.start_sec), 0)
        order = order[start_idx:] + order[:start_idx]

    lang_name = LANG_NAME_MAP.get(args.language, None)
    use_cuda = torch.cuda.is_available()
    dtype = torch.bfloat16 if use_cuda else torch.float32
    device_map = "cuda:0" if use_cuda else "cpu"

    print("PROGRESS=5", flush=True)
    model = None
    try:
        model = Qwen3ASRModel.from_pretrained(
            "Qwen/Qwen3-ASR-1.7B",
            dtype=dtype,
            device_map=device_map,
            forced_aligner="Qwen/Qwen3-ForcedAligner-0.6B",
            forced_aligner_kwargs={"dtype": dtype, "device_map": device_map},
            max_inference_batch_size=1,
            max_new_tokens=512,
        )

        cues_by_win: dict[int, list[tuple[float, float, str]]] = {}
        last_live = 0.0
        for step, win_idx in enumerate(order):
            start_s, end_s, chunk = windows[win_idx]
            rms = float(np.sqrt(np.mean(np.square(chunk)))) if chunk.size else 0.0
            if rms < 1e-4:
                cues_by_win[win_idx] = []
            else:
                res_list = model.transcribe(
                    audio=(chunk, sr),
                    language=lang_name,
                    return_time_stamps=True,
                )
                if res_list:
                    r0 = res_list[0]
                    cues_by_win[win_idx] = _cues_from_timestamps(
                        getattr(r0, "text", "") or "",
                        getattr(r0, "time_stamps", None),
                        start_s,
                        end_s,
                    )
                else:
                    cues_by_win[win_idx] = []

            pct = min(98, 10 + int(((step + 1) / len(order)) * 88))
            print(f"PROGRESS={pct}", flush=True)

            now = time.monotonic()
            if args.live_output and (step == 0 or (now - last_live) >= 3.5):
                merged = [c for k in sorted(cues_by_win) for c in cues_by_win[k]]
                if merged:
                    _write_srt(merged, args.live_output)
                    print("LIVE_UPDATED", flush=True)
                    last_live = now

        final_cues = [c for k in sorted(cues_by_win) for c in cues_by_win[k]]
        _write_srt(final_cues, args.output)
        if args.live_output and final_cues:
            _write_srt(final_cues, args.live_output)
            print("LIVE_UPDATED", flush=True)
        print("PROGRESS=100", flush=True)
        return 0
    finally:
        if model is not None:
            del model
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
