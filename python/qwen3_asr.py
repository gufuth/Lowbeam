"""Qwen3-ASR-1.7B + ForcedAligner-0.6B local subtitle generator for Lowbeam.

Runs in the isolated .venv-qwen environment (transformers==4.57.6) and emits
SRT cues with PROGRESS= and LIVE_UPDATED lines for Lowbeam's LocalTranscriptionService.
"""
from __future__ import annotations

import argparse
import gc
import os
import re
import sys
import time
from typing import Iterable

import numpy as np
import soundfile as sf
import torch
from qwen_asr import Qwen3ASRModel

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import _speech_prep  # noqa: E402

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


def _split_audio_windows(
    audio: np.ndarray,
    sr: int,
    max_sec: float = 24.0,
    min_sec: float = 8.0,
    overlap_sec: float = 0.75,
) -> list[tuple[float, float, float, float, np.ndarray]]:
    total_samples = len(audio)
    if total_samples == 0:
        return []
    total_sec = total_samples / sr
    if total_sec <= max_sec:
        return [(0.0, total_sec, 0.0, total_sec, audio)]

    windows: list[tuple[float, float, float, float, np.ndarray]] = []
    hop = max(1, int(0.1 * sr))
    overlap_samples = int(overlap_sec * sr)
    rms_frames = np.array([
        float(np.sqrt(np.mean(np.square(audio[i : i + hop]))))
        for i in range(0, total_samples, hop)
    ])

    cur_sample = 0
    while cur_sample < total_samples:
        target_end = min(total_samples, cur_sample + int(max_sec * sr))
        keep_start_s = cur_sample / sr
        slice_start = max(0, cur_sample - overlap_samples) if cur_sample > 0 else cur_sample

        if target_end >= total_samples:
            slice_end_s = total_samples / sr
            windows.append((slice_start / sr, slice_end_s, keep_start_s, slice_end_s, audio[slice_start:total_samples]))
            break

        search_start_frame = int((cur_sample + int(min_sec * sr)) / hop)
        search_end_frame = min(len(rms_frames) - 1, int(target_end / hop))
        if search_end_frame > search_start_frame:
            quiet_rel = int(np.argmin(rms_frames[search_start_frame : search_end_frame + 1]))
            cut_frame = search_start_frame + quiet_rel
            cut_sample = min(total_samples, cut_frame * hop)
        else:
            cut_sample = target_end

        if cut_sample <= cur_sample:
            cut_sample = target_end

        keep_end_s = cut_sample / sr
        slice_end = min(total_samples, cut_sample + overlap_samples)
        windows.append((slice_start / sr, slice_end / sr, keep_start_s, keep_end_s, audio[slice_start:slice_end]))
        cur_sample = cut_sample

    return windows


def _cues_from_timestamps(
    text: str,
    time_stamps: Iterable[object] | None,
    offset_s: float,
    win_end_s: float,
    keep_start_s: float | None = None,
    keep_end_s: float | None = None,
) -> list[tuple[float, float, str]]:
    def _in_keep(st: float, en: float) -> bool:
        mid = 0.5 * (st + en)
        if keep_start_s is not None and mid < keep_start_s:
            return False
        if keep_end_s is not None and mid >= keep_end_s:
            return False
        return True

    items = list(time_stamps) if time_stamps else []
    if not items:
        clean = text.strip()
        ks = keep_start_s if keep_start_s is not None else offset_s
        ke = keep_end_s if keep_end_s is not None else win_end_s
        return [(ks, ke, clean)] if clean else []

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
        if not _in_keep(t_start, t_end):
            continue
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

    return cues


def _dedupe_boundary_cues(cues: list[tuple[float, float, str]]) -> list[tuple[float, float, str]]:
    if len(cues) <= 1:
        return cues
    deduped: list[tuple[float, float, str]] = []
    for st, en, txt in cues:
        norm = re.sub(r"[^a-z0-9áéíóúüñ]+", "", txt.lower())
        if deduped and norm:
            pst, pen, ptxt = deduped[-1]
            pnorm = re.sub(r"[^a-z0-9áéíóúüñ]+", "", ptxt.lower())
            if abs(st - pst) < 1.0 and (norm == pnorm or (len(norm) >= 8 and len(pnorm) >= 8 and (norm in pnorm or pnorm in norm))):
                if len(txt) > len(ptxt):
                    deduped[-1] = (pst, max(pen, en), txt)
                continue
        deduped.append((st, en, txt))
    return deduped


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--live-output", default="")
    ap.add_argument("--language", default="auto")
    ap.add_argument("--start-sec", type=float, default=0.0)
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    sr = 16000
    audio = _speech_prep.load_leveled_16k_mono(args.input, quiet=args.quiet)

    windows = _split_audio_windows(audio, sr, max_sec=24.0, min_sec=8.0, overlap_sec=0.75)
    if not windows:
        _write_srt([], args.output)
        print("PROGRESS=100", flush=True)
        return 0

    # Process from viewer start position first if provided.
    order = list(range(len(windows)))
    if args.start_sec > 0:
        start_idx = next((i for i, (_, _, _, ke, _) in enumerate(windows) if ke >= args.start_sec), 0)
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
            max_new_tokens=768,
        )

        cues_by_win: dict[int, list[tuple[float, float, str]]] = {}
        last_live = 0.0
        for step, win_idx in enumerate(order):
            start_s, end_s, keep_s, keep_e, chunk = windows[win_idx]
            rms = float(np.sqrt(np.mean(np.square(chunk)))) if chunk.size else 0.0
            if rms < 1e-4:
                cues_by_win[win_idx] = []
            else:
                leveled_chunk = _speech_prep.level_chunk_for_asr(chunk, args.quiet, sr=sr)
                res_list = model.transcribe(
                    audio=(leveled_chunk, sr),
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
                        keep_start_s=keep_s,
                        keep_end_s=keep_e,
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

        final_cues = _dedupe_boundary_cues([c for k in sorted(cues_by_win) for c in cues_by_win[k]])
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
