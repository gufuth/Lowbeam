"""Opt-in cloud speech-to-text via Google Gemini Transcribe 1 (gemini-transcribe-1).
Reads GEMINI_API_KEY strictly from environment variables (never CLI args).
Compresses input audio to compact 64 kbps mono MP3, uploads via Gemini Files API,
runs verbatim word-timestamped transcription, applies the community -40 ms FA-Bench
offset, builds clean SRT cues, and deletes the remote file immediately in finally.
"""
import argparse
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from typing import Any

import requests

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import _speech_prep  # noqa: E402

API_BASE = "https://generativelanguage.googleapis.com"
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
LANG_MAP = {
    "en": ["en-US"],
    "es": ["es-419", "es-ES"],
    "bilingual_en_es": ["en-US", "es-419"],
    "fr": ["fr-FR"],
    "pt": ["pt-BR"],
    "ja": ["ja-JP"],
    "ko": ["ko-KR"],
    "de": ["de-DE"],
    "it": ["it-IT"],
    "zh": ["zh-CN"],
    "ru": ["ru-RU"],
    "ar": ["ar-XA"],
    "hi": ["hi-IN"],
}


def _fmt_srt_time(sec: float) -> str:
    ms = max(0, int(round(sec * 1000.0)))
    h = ms // 3_600_000
    m = (ms % 3_600_000) // 60_000
    s = (ms % 60_000) // 1000
    rem = ms % 1000
    return f"{h:02d}:{m:02d}:{s:02d},{rem:03d}"


def _parse_time_val(val: Any) -> float | None:
    if val is None:
        return None
    if isinstance(val, (int, float)):
        return float(val)
    if isinstance(val, str):
        s = val.strip()
        if s.endswith("ms"):
            try:
                return float(s[:-2]) / 1000.0
            except ValueError:
                return None
        if s.endswith("s"):
            try:
                return float(s[:-1])
            except ValueError:
                return None
        try:
            return float(s)
        except ValueError:
            return None
    if isinstance(val, dict):
        secs = float(val.get("seconds", 0) or 0)
        nanos = float(val.get("nanos", 0) or 0)
        return secs + nanos / 1e9
    return None


def extract_words_from_response(data: dict[str, Any]) -> tuple[list[dict[str, Any]], str]:
    words: list[dict[str, Any]] = []
    plain_parts: list[str] = []

    def _walk(node: Any, cur_speaker: str = "") -> None:
        if isinstance(node, list):
            for item in node:
                _walk(item, cur_speaker)
            return
        if not isinstance(node, dict):
            return

        spk_val = (
            node["speaker_tag"] if "speaker_tag" in node and node["speaker_tag"] is not None
            else (node["speaker"] if "speaker" in node and node["speaker"] is not None else cur_speaker)
        )
        spk = str(spk_val) if spk_val != "" else ""

        has_timing = any(k in node for k in ("start_time", "start_offset", "end_time", "end_offset", "timestamp"))
        if has_timing and ("word" in node or "text" in node):
            text = str(node.get("word") if "word" in node else node.get("text", "")).strip()
            st_raw = node["start_time"] if "start_time" in node and node["start_time"] is not None else node.get("start_offset")
            et_raw = (
                node["end_time"] if "end_time" in node and node["end_time"] is not None
                else (node["end_offset"] if "end_offset" in node and node["end_offset"] is not None else node.get("timestamp"))
            )
            st = _parse_time_val(st_raw)
            et = _parse_time_val(et_raw)
            if text and st is not None:
                words.append({"word": text, "start": st, "end": et if et is not None else st + 0.25, "speaker": spk})
            return

        for key in ("words", "word_info", "word_timestamps"):
            if isinstance(node.get(key), list):
                for w in node[key]:
                    _walk(w, spk)

        has_word_children = any(k in node for k in ("words", "word_info", "word_timestamps", "annotations"))
        if isinstance(node.get("text"), str) and node["text"].strip() and not has_timing and not has_word_children:
            plain_parts.append(node["text"].strip())
        if isinstance(node.get("output_text"), str) and node["output_text"].strip():
            plain_parts.append(node["output_text"].strip())

        for key in ("outputs", "steps", "annotations", "segments", "alternatives", "candidates", "content", "parts", "transcription", "result"):
            if key in node:
                _walk(node[key], spk)

    _walk(data)
    return words, " ".join(plain_parts).strip()


def build_srt_from_words(words: list[dict[str, Any]], offset_sec: float = -0.04) -> str:
    if not words:
        return ""
    distinct_speakers: set[str] = set()
    for w in words:
        spk = str(w.get("speaker", "") or "")
        if spk and re.match(r"^(?:spk[:_ ]?)?\d+$", spk, re.IGNORECASE):
            num = re.sub(r"\D+", "", spk)
            if num:
                distinct_speakers.add(str(int(num)))
    include_speaker = len(distinct_speakers) >= 2

    cues: list[tuple[float, float, str]] = []
    buf: list[str] = []
    cue_start = 0.0
    cue_end = 0.0
    cur_spk = ""

    def _flush() -> None:
        nonlocal buf, cue_start, cue_end
        if not buf:
            return
        text = " ".join(buf).strip()
        if include_speaker and cur_spk and re.match(r"^(?:spk[:_ ]?)?\d+$", cur_spk, re.IGNORECASE):
            num = re.sub(r"\D+", "", cur_spk)
            if num:
                text = f"Speaker {int(num) + 1}: {text}"
        s = max(0.0, cue_start + offset_sec)
        e = max(s + 0.25, cue_end + offset_sec)
        cues.append((s, e, text))
        buf = []

    for w in words:
        token = str(w["word"]).strip()
        if not token:
            continue
        st = float(w["start"])
        et = max(st + 0.08, float(w.get("end", st + 0.25)))
        spk = str(w.get("speaker", "") or "")
        if not buf:
            cue_start = st
            cue_end = et
            cur_spk = spk
            buf.append(token)
            continue

        gap = st - cue_end
        projected_len = sum(len(x) + 1 for x in buf) + len(token)
        if spk != cur_spk or gap > 0.70 or len(buf) >= 14 or projected_len > 78 or (et - cue_start) > 6.0:
            _flush()
            cue_start = st
            cur_spk = spk
        cue_end = et
        buf.append(token)
        if token.endswith((".", "?", "!")) and len(buf) >= 3:
            _flush()

    _flush()

    for i in range(len(cues) - 1):
        st, et, text = cues[i]
        next_st = cues[i + 1][0]
        if et > next_st - 0.01:
            cues[i] = (st, max(st + 0.05, min(et, next_st - 0.01)), text)

    blocks: list[str] = []
    for idx, (st, et, text) in enumerate(cues, start=1):
        blocks.append(f"{idx}\r\n{_fmt_srt_time(st)} --> {_fmt_srt_time(et)}\r\n{text}")
    return "\r\n\r\n".join(blocks) + ("\r\n" if blocks else "")


def _compress_to_mp3(input_path: str, mp3_path: str, ffmpeg_override: str = "", quiet: bool = False) -> float:
    import soundfile as sf
    ffmpeg = _speech_prep.resolve_ffmpeg(ffmpeg_override)
    audio = _speech_prep.load_leveled_16k_mono(input_path, quiet=quiet, ffmpeg_override=ffmpeg)
    tmp_wav = mp3_path + ".prep.wav"
    try:
        sf.write(tmp_wav, audio, 16000, subtype="PCM_16")
        cmd = [
            ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", tmp_wav, "-vn",
            "-ac", "1", "-ar", "16000", "-b:a", "128k", mp3_path,
        ]
        subprocess.run(cmd, check=True)
    finally:
        if os.path.exists(tmp_wav):
            try:
                os.remove(tmp_wav)
            except OSError:
                pass
    if os.path.isabs(ffmpeg):
        probe_name = "ffprobe.exe" if os.name == "nt" else "ffprobe"
        candidate = os.path.join(os.path.dirname(ffmpeg), probe_name)
        ffprobe = candidate if os.path.exists(candidate) else "ffprobe"
    else:
        ffprobe = "ffprobe"
    try:
        res = subprocess.run(
            [ffprobe, "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", mp3_path],
            capture_output=True,
            text=True,
            check=True,
        )
        return float(res.stdout.strip() or 0.0)
    except Exception:
        return 0.0


def _raise_api_error(resp: requests.Response, stage: str) -> None:
    if resp.status_code in (401, 403):
        raise RuntimeError("Gemini API key rejected (401/403) — check your AI Studio key in Settings.")
    if resp.status_code == 429:
        raise RuntimeError("Gemini rate/quota limit reached (429) — wait a moment or switch to a local engine.")
    detail = resp.text.strip()[:240]
    raise RuntimeError(f"Gemini Transcribe 1 {stage} failed (HTTP {resp.status_code}): {detail}")


def _upload_file(mp3_path: str, api_key: str) -> tuple[str, str]:
    size = os.path.getsize(mp3_path)
    init_resp = requests.post(
        f"{API_BASE}/upload/v1beta/files?key={api_key}",
        headers={
            "X-Goog-Upload-Protocol": "resumable",
            "X-Goog-Upload-Command": "start",
            "X-Goog-Upload-Header-Content-Length": str(size),
            "X-Goog-Upload-Header-Content-Type": "audio/mpeg",
            "Content-Type": "application/json",
        },
        json={"file": {"display_name": os.path.basename(mp3_path)}},
        timeout=30,
    )
    if not init_resp.ok:
        _raise_api_error(init_resp, "upload init")
    upload_url = init_resp.headers.get("X-Goog-Upload-URL")
    if not upload_url:
        raise RuntimeError("Gemini Files API did not return an upload URL.")

    with open(mp3_path, "rb") as f:
        up_resp = requests.post(
            upload_url,
            headers={
                "Content-Length": str(size),
                "X-Goog-Upload-Offset": "0",
                "X-Goog-Upload-Command": "upload, finalize",
            },
            data=f,
            timeout=300,
        )
    if not up_resp.ok:
        _raise_api_error(up_resp, "upload")
    file_obj = up_resp.json().get("file", {})
    name = file_obj.get("name", "")
    uri = file_obj.get("uri", "")
    state = file_obj.get("state", "ACTIVE")
    deadline = time.monotonic() + 120.0
    while state == "PROCESSING" and time.monotonic() < deadline:
        time.sleep(1.5)
        poll = requests.get(f"{API_BASE}/v1beta/{name}?key={api_key}", timeout=20)
        if poll.ok:
            f2 = poll.json()
            state = f2.get("state", state)
            uri = f2.get("uri", uri)
    if state != "ACTIVE" or not uri:
        raise RuntimeError(f"Gemini uploaded audio stayed in state {state}.")
    return name, uri


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--language", default="auto")
    ap.add_argument("--terms", default="")
    ap.add_argument("--ffmpeg", default="")
    ap.add_argument("--allow-empty", action="store_true")
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    try:
        signal.signal(signal.SIGTERM, lambda _sig, _frame: sys.exit(143))
    except (AttributeError, ValueError):
        pass

    api_key = os.environ.get("GEMINI_API_KEY", "").strip()
    if not api_key:
        print("GEMINI_API_KEY is missing.", file=sys.stderr)
        return 2

    tmp = tempfile.mkdtemp(prefix="lb_gemini_asr_")
    remote_name = ""
    try:
        mp3_path = os.path.join(tmp, "audio.mp3")
        dur_sec = _compress_to_mp3(args.input, mp3_path, args.ffmpeg, quiet=args.quiet)
        print("PROGRESS=15", flush=True)
        remote_name, file_uri = _upload_file(mp3_path, api_key)
        print("PROGRESS=45", flush=True)

        mode_cfg: dict[str, Any] = {
            "type": "verbatim",
            "timestamp_granularities": ["word"],
        }
        if 0 < dur_sec < 870.0:
            mode_cfg["diarization_mode"] = "speaker"

        tx_cfg: dict[str, Any] = {"mode": mode_cfg}
        if args.language in LANG_MAP:
            tx_cfg["language_codes"] = LANG_MAP[args.language]
        terms = [t.strip() for t in args.terms.split(",") if t.strip()][:1000]
        if terms:
            tx_cfg["custom_vocabulary"] = terms

        payload: dict[str, Any] = {
            "model": "gemini-transcribe-1",
            "input": [{"type": "audio", "uri": file_uri, "mime_type": "audio/mpeg"}],
            "generation_config": {"transcription_config": tx_cfg},
        }
        if dur_sec > 600.0:
            payload["background"] = True

        resp = requests.post(
            f"{API_BASE}/v1beta/interactions?key={api_key}",
            json=payload,
            timeout=300,
        )
        if not resp.ok:
            _raise_api_error(resp, "transcribe")
        data = resp.json()
        if data.get("status") == "failed":
            raise RuntimeError(f"Gemini Transcribe 1 job failed: {data.get('error', 'unknown error')}")

        if payload.get("background") and data.get("id") and data.get("status") != "completed":
            inter_id = data["id"]
            deadline = time.monotonic() + 1800.0
            while time.monotonic() < deadline:
                time.sleep(2.0)
                poll = requests.get(f"{API_BASE}/v1beta/interactions/{inter_id}?key={api_key}", timeout=30)
                if not poll.ok:
                    _raise_api_error(poll, "poll")
                data = poll.json()
                status = data.get("status", "")
                if status == "completed":
                    break
                if status == "failed":
                    raise RuntimeError(f"Gemini Transcribe 1 job failed: {data.get('error', 'unknown error')}")
            else:
                raise RuntimeError("Gemini Transcribe 1 job timed out waiting for completion.")

        print("PROGRESS=85", flush=True)
        words, plain_text = extract_words_from_response(data)
        srt = build_srt_from_words(words)
        if not srt and plain_text:
            end_sec = max(2.0, dur_sec if dur_sec > 0 else 10.0)
            srt = f"1\r\n{_fmt_srt_time(0.0)} --> {_fmt_srt_time(end_sec)}\r\n{plain_text}\r\n"
        if not srt:
            if args.allow_empty:
                os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
                with open(args.output, "w", encoding="utf-8", newline="") as f:
                    f.write("")
                print("EMPTY=1", flush=True)
                print("PROGRESS=100", flush=True)
                return 0
            raise RuntimeError("Gemini Transcribe 1 returned an empty transcript.")

        os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
        with open(args.output, "w", encoding="utf-8", newline="") as f:
            f.write(srt)
        print("PROGRESS=100", flush=True)
        return 0
    except Exception as ex:
        print(str(ex), file=sys.stderr)
        return 1
    finally:
        if remote_name:
            try:
                requests.delete(f"{API_BASE}/v1beta/{remote_name}?key={api_key}", timeout=10)
            except Exception:
                pass
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
