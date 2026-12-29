"""High-accuracy local ASR via Systran/faster-whisper-large-v3 (CUDA FP16) in .venv-audio.
Designed for quiet voices, Spanish, and bilingual (EN <-> ES) code-switching videos:
  - Sensitive Silero VAD with quiet-speech mode
  - Per-utterance SNR-preserving linear gain (lifts soft speech without boosting silence)
  - Per-utterance language detection (never locks a 5-minute chunk to one language)
  - Exits cleanly with 0 MB idle VRAM.
"""
import argparse
import os
import re
import site
import subprocess
import sys
import tempfile
import time
import numpy as np
import soundfile as sf

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import _speech_prep  # noqa: E402


def _register_cuda_dlls() -> None:
    candidates: list[str] = []
    for sp in site.getsitepackages():
        candidates.extend(
            [
                os.path.join(sp, "torch", "lib"),
                os.path.join(sp, "nvidia", "cublas", "bin"),
                os.path.join(sp, "nvidia", "cudnn", "bin"),
            ]
        )
    for folder in candidates:
        if os.path.isdir(folder):
            if hasattr(os, "add_dll_directory"):
                try:
                    os.add_dll_directory(folder)
                except OSError:
                    pass
            if folder not in os.environ.get("PATH", ""):
                os.environ["PATH"] = folder + os.pathsep + os.environ.get("PATH", "")


_register_cuda_dlls()

from faster_whisper import WhisperModel  # noqa: E402
from silero_vad import get_speech_timestamps, load_silero_vad  # noqa: E402

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"

_HALLUCINATION_RE = re.compile(
    r"^(?:"
    r"thank you(?:\s+very\s+much)?[.!]?|"
    r"thanks for watching[.!]?|"
    r"please subscribe[.!]?|"
    r"(?:muchas\s+)?gracias[.!]?|"
    r"de nada[.!]?|"
    r"merci(?:\s+beaucoup)?[.!]?|"
    r"obrigad[oa][.!]?|"
    r"subt[ií]tulos\s+(?:realizados\s+)?por.*|"
    r"amara\.org.*|"
    r"you|"
    r"\.\.\."
    r")$",
    re.IGNORECASE,
)


def _fmt_srt_time(sec: float) -> str:
    ms = max(0, int(round(sec * 1000.0)))
    h = ms // 3_600_000
    m = (ms % 3_600_000) // 60_000
    s = (ms % 60_000) // 1000
    rem = ms % 1000
    return f"{h:02d}:{m:02d}:{s:02d},{rem:03d}"


def _write_srt_atomic(path: str, cues: list[tuple[float, float, str]], best_effort: bool = False) -> bool:
    if not path:
        return False
    ordered = sorted(cues, key=lambda c: (c[0], c[1]))
    lines: list[str] = []
    idx = 1
    for start, end, text in ordered:
        clean = " ".join(text.split()).strip()
        if not clean:
            continue
        end_clamped = max(start + 0.25, end)
        lines.append(f"{idx}\r\n{_fmt_srt_time(start)} --> {_fmt_srt_time(end_clamped)}\r\n{clean}")
        idx += 1
    parent = os.path.dirname(os.path.abspath(path))
    if parent:
        os.makedirs(parent, exist_ok=True)
    tmp_path = f"{path}.tmp.{os.getpid()}"
    moved = False
    try:
        with open(tmp_path, "w", encoding="utf-8", newline="") as f:
            f.write("\r\n\r\n".join(lines))
            if lines:
                f.write("\r\n")
        for attempt in range(5):
            try:
                os.replace(tmp_path, path)
                moved = True
                return True
            except OSError:
                if attempt < 4:
                    time.sleep(0.04)
                elif best_effort:
                    return False
                else:
                    raise
        return False
    finally:
        if not moved and os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass


def _load_16k_mono(input_path: str) -> np.ndarray:
    ext = os.path.splitext(input_path)[1].lower()
    if ext == ".wav":
        try:
            audio, sr = sf.read(input_path, dtype="float32")
            if audio.ndim > 1:
                audio = audio.mean(axis=1)
            if sr == 16000:
                return audio
        except Exception:
            pass

    ffmpeg = FFMPEG if os.path.exists(FFMPEG) else "ffmpeg"
    with tempfile.TemporaryDirectory(prefix="lowbeam_fw_") as tmp:
        wav16 = os.path.join(tmp, "audio16.wav")
        subprocess.run(
            [
                ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
                "-i", input_path, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_f32le",
                wav16,
            ],
            check=True,
        )
        audio, _ = sf.read(wav16, dtype="float32")
        if audio.ndim > 1:
            audio = audio.mean(axis=1)
        return audio


def _load_model() -> WhisperModel:
    last_err = ""
    for local_only in (True, False):
        for compute in ("float16", "int8_float16"):
            try:
                return WhisperModel("large-v3", device="cuda", compute_type=compute, local_files_only=local_only)
            except Exception as exc:
                last_err = f"{type(exc).__name__}: {exc}"
                continue
    print(f"WARNING_CPU_FALLBACK|{last_err[:120]}", flush=True)
    return WhisperModel("large-v3", device="cpu", compute_type="int8")


def _transcribe_chunk(
    model: WhisperModel,
    chunk: np.ndarray,
    lang: str | None,
    quiet: bool,
    initial_prompt: str | None = None,
) -> tuple[list, object]:
    segments_gen, info = model.transcribe(
        chunk,
        language=lang,
        task="transcribe",
        beam_size=5,
        best_of=5,
        temperature=[0.0, 0.2],
        initial_prompt=initial_prompt,
        condition_on_previous_text=False,
        vad_filter=False,
        no_speech_threshold=0.58 if quiet else 0.52,
        log_prob_threshold=-1.5 if quiet else -1.2,
        compression_ratio_threshold=2.45,
        repetition_penalty=1.08,
        no_repeat_ngram_size=4,
        hallucination_silence_threshold=1.5,
        word_timestamps=True,
    )
    return list(segments_gen), info


def _mean_logprob(segments: list) -> float:
    if not segments:
        return -99.0
    vals = [float(getattr(s, "avg_logprob", -2.0)) for s in segments]
    return sum(vals) / max(1, len(vals))


def _segments_to_cues(
    segments: list,
    base_sec: float,
    seg_end_sec: float,
    keep_start_sec: float | None = None,
    keep_end_sec: float | None = None,
) -> list[tuple[float, float, str]]:
    def _in_keep(st: float, en: float) -> bool:
        mid = 0.5 * (st + en)
        if keep_start_sec is not None and mid < keep_start_sec:
            return False
        if keep_end_sec is not None and mid >= keep_end_sec:
            return False
        return True

    cues: list[tuple[float, float, str]] = []
    for seg in segments:
        text = (seg.text or "").strip()
        if not text:
            continue
        no_speech = float(getattr(seg, "no_speech_prob", 0.0))
        if no_speech > 0.40 and _HALLUCINATION_RE.match(text):
            continue

        words = getattr(seg, "words", None) or []
        has_keep = keep_start_sec is not None or keep_end_sec is not None
        if not words or (len(text) <= 74 and not has_keep):
            s_t = max(base_sec, base_sec + float(seg.start))
            e_t = min(seg_end_sec + 0.25, max(s_t + 0.25, base_sec + float(seg.end)))
            if _in_keep(s_t, e_t):
                cues.append((s_t, e_t, text))
            continue

        cur_tokens: list[str] = []
        cur_start: float | None = None
        cur_end = base_sec + float(seg.start)
        for idx, w in enumerate(words):
            tok = w.word or ""
            w_start = base_sec + float(w.start)
            w_end = base_sec + float(w.end)
            if not _in_keep(w_start, w_end):
                continue
            if cur_start is None:
                cur_start = w_start
            cur_tokens.append(tok)
            cur_end = max(cur_start + 0.2, w_end)

            joined = "".join(cur_tokens).strip()
            ends_sentence = joined.endswith((".", "!", "?", "…"))
            next_gap = (base_sec + float(words[idx + 1].start) - w_end) if idx + 1 < len(words) else 0.0
            too_long = len(joined) >= 72
            if joined and ((ends_sentence and len(joined) >= 16) or next_gap >= 0.75 or too_long):
                cues.append((cur_start, cur_end, joined))
                cur_tokens = []
                cur_start = None

        rem = "".join(cur_tokens).strip()
        if rem and cur_start is not None:
            cues.append((cur_start, max(cur_start + 0.25, cur_end), rem))
    return cues


def _dedupe_boundary_cues(cues: list[tuple[float, float, str]]) -> list[tuple[float, float, str]]:
    if len(cues) <= 1:
        return cues
    ordered = sorted(cues, key=lambda c: (c[0], c[1]))
    deduped: list[tuple[float, float, str]] = []
    for st, en, txt in ordered:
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
    ap.add_argument("--language", default="auto", choices=["auto", "bilingual_en_es", "en", "es", "fr", "pt", "ja", "ko", "de", "it", "zh", "ru", "ar", "hi"])
    ap.add_argument("--quiet", action="store_true")
    ap.add_argument("--start-sec", type=float, default=0.0)
    args = ap.parse_args()

    sr = 16000
    audio = _speech_prep.load_leveled_16k_mono(args.input, quiet=args.quiet)
    total_sec = len(audio) / float(sr)
    if total_sec < 0.1:
        _write_srt_atomic(args.output, [])
        return 0

    vad_model = load_silero_vad()
    max_speech_s = 7.0 if args.language == "bilingual_en_es" else (20.0 if args.quiet else 18.0)
    speech_segs = get_speech_timestamps(
        audio,
        vad_model,
        sampling_rate=sr,
        threshold=0.18 if args.quiet else 0.26,
        neg_threshold=0.12 if args.quiet else 0.16,
        min_speech_duration_ms=160 if args.quiet else 200,
        min_silence_duration_ms=280 if args.quiet else 340,
        speech_pad_ms=350,
        max_speech_duration_s=max_speech_s,
    )

    if not speech_segs:
        rms = float(np.sqrt(np.mean(np.square(audio))))
        if rms > 1e-4:
            win = int(15.0 * sr)
            step = int(14.5 * sr)
            speech_segs = [
                {"start": s, "end": min(len(audio), s + win)}
                for s in range(0, len(audio), step)
            ]

    if not speech_segs:
        _write_srt_atomic(args.output, [])
        return 0

    # Annotate owned midpoint boundaries so forced-split continuous speech gets 0.35s overlap without duplicates.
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
        annotated_segs.append({
            "start": raw_s,
            "end": raw_e,
            "s_idx": s_idx,
            "e_idx": e_idx,
            "keep_s": keep_s,
            "keep_e": keep_e,
        })

    # Transcribe from the user's current playback position forward first, then wrap around.
    start_sample = max(0, int((max(0.0, args.start_sec) - 2.0) * sr))
    ahead = [s for s in annotated_segs if int(s["end"]) > start_sample]
    behind = [s for s in annotated_segs if int(s["end"]) <= start_sample]
    ordered_segs = ahead + behind

    model = _load_model()
    print("ENGINE=faster-whisper-large-v3", flush=True)

    fixed_lang: str | None = None if args.language in ("auto", "bilingual_en_es") else args.language
    all_cues: list[tuple[float, float, str]] = []
    last_live_write = time.monotonic()
    total_segs = len(ordered_segs)

    for idx, seg in enumerate(ordered_segs):
        s_idx = int(seg["s_idx"])
        e_idx = int(seg["e_idx"])
        chunk = audio[s_idx:e_idx]
        if len(chunk) < int(0.15 * sr):
            continue

        bilingual_prompt = None
        segs, info = _transcribe_chunk(model, chunk, fixed_lang, args.quiet, bilingual_prompt)
        if args.language == "bilingual_en_es":
            det_lang = getattr(info, "language", "")
            det_prob = float(getattr(info, "language_probability", 1.0))
            if det_lang not in ("en", "es") or det_prob < 0.85:
                es_segs, _ = _transcribe_chunk(model, chunk, "es", args.quiet, bilingual_prompt)
                en_segs, _ = _transcribe_chunk(model, chunk, "en", args.quiet, bilingual_prompt)
                segs = es_segs if _mean_logprob(es_segs) >= _mean_logprob(en_segs) else en_segs

        base_sec = s_idx / float(sr)
        seg_end_sec = e_idx / float(sr)
        new_cues = _segments_to_cues(segs, base_sec, seg_end_sec, seg["keep_s"], seg["keep_e"])
        if new_cues:
            all_cues.extend(new_cues)

        pct = int(round(((idx + 1) / float(total_segs)) * 100.0))
        print(f"PROGRESS={pct}", flush=True)

        now = time.monotonic()
        if args.live_output and all_cues and (idx == 0 or (now - last_live_write) >= 4.0):
            if _write_srt_atomic(args.live_output, all_cues, best_effort=True):
                print("LIVE_UPDATED", flush=True)
                last_live_write = now

    all_cues = _dedupe_boundary_cues(all_cues)
    _write_srt_atomic(args.output, all_cues)
    if args.live_output:
        _write_srt_atomic(args.live_output, all_cues, best_effort=True)
        print("LIVE_UPDATED", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
