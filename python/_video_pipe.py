"""Shared raw RGB24 FFmpeg video pipe helpers for Lowbeam vision workers.
Eliminates per-frame PNG disk dumps while preserving VFR->CFR sync, even dimensions,
audio remuxing, NVENC min-size guards, atomic .part.mp4 output, and clean cancellation.
"""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import threading
import time
from typing import Callable

FFMPEG_DEFAULT = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE_DEFAULT = r"C:\ffmpeg\bin\ffprobe.exe"


def resolve_bin(preferred: str, fallback: str) -> str:
    if preferred and os.path.isfile(preferred):
        return preferred
    found = shutil.which(fallback)
    return found or preferred


_NVENC_PROBE_CACHE: dict[str, bool] = {}


def probe_nvenc_available(ffmpeg: str | None = None) -> bool:
    """1-frame upfront probe so heavy neural workers never discard GPU inference on NVENC fallback."""
    ff = ffmpeg or resolve_bin(FFMPEG_DEFAULT, "ffmpeg")
    if ff in _NVENC_PROBE_CACHE:
        return _NVENC_PROBE_CACHE[ff]
    try:
        r = subprocess.run(
            [
                ff, "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "nullsrc=s=256x256:d=0.04",
                "-frames:v", "1", "-c:v", "h264_nvenc", "-f", "null", "-",
            ],
            capture_output=True,
            timeout=10,
        )
        ok = r.returncode == 0
    except Exception:
        ok = False
    _NVENC_PROBE_CACHE[ff] = ok
    return ok


def probe_video(path: str, ffprobe: str | None = None) -> tuple[int, int, float, str, float, int, bool]:
    ffprobe_bin = ffprobe or resolve_bin(FFPROBE_DEFAULT, "ffprobe")
    cmd = [
        ffprobe_bin, "-v", "error",
        "-show_entries", "stream=codec_type,width,height,r_frame_rate,avg_frame_rate,nb_frames:stream_side_data=rotation:stream_tags=rotate:format=duration",
        "-of", "json", path,
    ]
    r = subprocess.run(cmd, capture_output=True, text=True, check=True)
    data = json.loads(r.stdout)
    streams = data.get("streams", [])
    v_stream = next((s for s in streams if s.get("codec_type") == "video"), None)
    if v_stream is None:
        raise RuntimeError("No video stream found.")
    has_audio = any(s.get("codec_type") == "audio" for s in streams)
    w, h = int(v_stream["width"]), int(v_stream["height"])
    rot = 0
    for sd in v_stream.get("side_data_list") or []:
        if "rotation" in sd:
            try:
                rot = int(round(float(sd["rotation"])))
                break
            except Exception:
                pass
    if rot == 0:
        tag_rot = (v_stream.get("tags") or {}).get("rotate")
        if tag_rot is not None:
            try:
                rot = int(round(float(tag_rot)))
            except Exception:
                pass
    if abs(rot) % 180 == 90:
        w, h = h, w
    fps_raw = v_stream.get("avg_frame_rate") or v_stream.get("r_frame_rate") or "25/1"
    if fps_raw in ("0/0", "0/1", ""):
        fps_raw = v_stream.get("r_frame_rate") or "25/1"
    if "/" in fps_raw:
        num, den = fps_raw.split("/", 1)
        fps = float(num) / max(1.0, float(den))
    else:
        fps = float(fps_raw)
    if fps < 1.0 or fps > 120.0:
        fps = max(1.0, min(120.0, fps))
        fps_raw = f"{fps:.4f}"
    dur = float(data.get("format", {}).get("duration") or 0.0)
    nb = v_stream.get("nb_frames")
    total = int(nb) if nb and str(nb).isdigit() and int(nb) > 0 else max(1, int(round(dur * fps)))
    return w, h, fps, fps_raw, dur, total, has_audio


def read_exact(stream, size: int) -> bytes:
    """Reads exactly `size` bytes from a raw pipe, handling partial reads cleanly until EOF."""
    buf = bytearray()
    while len(buf) < size:
        chunk = stream.read(size - len(buf))
        if not chunk:
            break
        buf.extend(chunk)
    return bytes(buf)


def choose_batch_size(w: int, h: int) -> int:
    px = w * h
    if px <= 854 * 480:
        return 8
    if px <= 1280 * 720:
        return 4
    if px <= 1920 * 1080:
        return 2
    return 1


def _drain(pipe, bucket: list[bytes]) -> None:
    if pipe is None:
        return
    try:
        while True:
            chunk = pipe.read(4096)
            if not chunk:
                break
            bucket.append(chunk)
    except Exception:
        pass


def open_decode_pipe(
    inp: str,
    start: float,
    seconds: float,
    fps_expr: str,
    prepass: str = "none",
    ffmpeg: str | None = None,
) -> tuple[subprocess.Popen, list[bytes], threading.Thread]:
    ff = ffmpeg or resolve_bin(FFMPEG_DEFAULT, "ffmpeg")
    vf_parts = [f"fps={fps_expr}"]
    if prepass == "atadenoise":
        vf_parts.append("atadenoise")
    elif prepass == "hqdn3d":
        vf_parts.append("hqdn3d=luma_spatial=1.5:chroma_spatial=2.5:luma_tmp=5.0:chroma_tmp=4.5")
    cmd = [ff, "-hide_banner", "-loglevel", "error"]
    if start > 0:
        cmd += ["-ss", f"{start:.3f}"]
    if seconds > 0:
        cmd += ["-t", f"{seconds:.3f}"]
    cmd += [
        "-i", inp, "-map", "0:v:0",
        "-fps_mode", "cfr", "-vf", ",".join(vf_parts),
        "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
    ]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
    err_bucket: list[bytes] = []
    t = threading.Thread(target=_drain, args=(proc.stderr, err_bucket), daemon=True)
    t.start()
    return proc, err_bucket, t


def open_encode_pipe(
    out_part: str,
    orig_inp: str,
    start: float,
    seconds: float,
    out_w: int,
    out_h: int,
    out_fps: float,
    has_audio: bool,
    use_nvenc: bool = True,
    ffmpeg: str | None = None,
) -> tuple[subprocess.Popen, list[bytes], threading.Thread]:
    ff = ffmpeg or resolve_bin(FFMPEG_DEFAULT, "ffmpeg")
    can_nvenc = use_nvenc and out_w >= 160 and out_h >= 144
    cmd = [
        ff, "-hide_banner", "-loglevel", "error", "-y",
        "-f", "rawvideo", "-pix_fmt", "rgb24",
        "-s", f"{out_w}x{out_h}",
        "-r", f"{out_fps:.4f}",
        "-i", "pipe:0",
    ]
    if has_audio:
        if start > 0:
            cmd += ["-ss", f"{start:.3f}"]
        if seconds > 0:
            cmd += ["-t", f"{seconds:.3f}"]
        cmd += ["-i", orig_inp, "-map", "0:v:0", "-map", "1:a:0?"]
    else:
        cmd += ["-map", "0:v:0"]

    cmd += ["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]
    if can_nvenc:
        cmd += ["-c:v", "h264_nvenc", "-preset", "p5", "-cq", "17", "-pix_fmt", "yuv420p"]
    else:
        cmd += ["-c:v", "libx264", "-crf", "16", "-preset", "fast", "-pix_fmt", "yuv420p"]

    if has_audio:
        cmd += ["-c:a", "aac", "-b:a", "192k", "-shortest"]
    cmd += ["-movflags", "+faststart", out_part]

    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
    err_bucket: list[bytes] = []
    t = threading.Thread(target=_drain, args=(proc.stderr, err_bucket), daemon=True)
    t.start()
    return proc, err_bucket, t


def run_piped_video(
    inp: str,
    out_path: str,
    start: float,
    seconds: float,
    scale_factor: int,
    fps_multiplier: int,
    prepass: str,
    process_fn: Callable[[subprocess.Popen, subprocess.Popen, int, int, int, float], int],
    ffmpeg: str | None = None,
    ffprobe: str | None = None,
) -> tuple[int, float]:
    """Runs decode -> process_fn -> encode with atomic .part.mp4 rename and automatic libx264 retry."""
    w, h, fps, fps_raw, dur, probed_total, has_audio = probe_video(inp, ffprobe)
    eff_dur = min(dur - start, seconds) if (seconds > 0 and dur > start) else (seconds if seconds > 0 else dur)
    total_frames = max(1, int(round(eff_dur * fps))) if eff_dur > 0 else probed_total
    out_w = w * scale_factor
    out_h = h * scale_factor
    out_fps = fps * fps_multiplier

    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    part_out = out_path + ".part.mp4"

    for attempt_nvenc in (True, False):
        if os.path.exists(part_out):
            try:
                os.remove(part_out)
            except OSError:
                pass
        dec, dec_err, dec_t = open_decode_pipe(inp, start, seconds, fps_raw, prepass=prepass, ffmpeg=ffmpeg)
        enc, enc_err, enc_t = open_encode_pipe(
            part_out, inp, start, seconds, out_w, out_h, out_fps, has_audio,
            use_nvenc=attempt_nvenc, ffmpeg=ffmpeg,
        )
        t0 = time.perf_counter()
        frames_done = 0
        failed_exc: BaseException | None = None
        try:
            frames_done = process_fn(dec, enc, w, h, total_frames, t0)
        except BaseException as exc:
            failed_exc = exc
        finally:
            if dec.stdout:
                try:
                    dec.stdout.close()
                except Exception:
                    pass
            if enc.stdin:
                try:
                    enc.stdin.close()
                except Exception:
                    pass
            if failed_exc is not None:
                for p in (dec, enc):
                    if p.poll() is None:
                        try:
                            p.kill()
                        except Exception:
                            pass
            dec_rc = dec.wait()
            enc_rc = enc.wait()
            dec_t.join(timeout=5)
            enc_t.join(timeout=5)

        is_nvenc_pipe_abort = (
            attempt_nvenc
            and out_w >= 160
            and out_h >= 144
            and enc_rc != 0
            and isinstance(failed_exc, (BrokenPipeError, OSError))
        )
        if is_nvenc_pipe_abort:
            if os.path.exists(part_out):
                try:
                    os.remove(part_out)
                except OSError:
                    pass
            print("NVENC_FALLBACK=libx264", flush=True)
            continue

        if failed_exc is not None:
            if os.path.exists(part_out):
                try:
                    os.remove(part_out)
                except OSError:
                    pass
            raise failed_exc

        if dec_rc != 0:
            if os.path.exists(part_out):
                try:
                    os.remove(part_out)
                except OSError:
                    pass
            raise RuntimeError(f"ffmpeg decode rc={dec_rc}: {b''.join(dec_err).decode(errors='replace')}")

        if frames_done == 0:
            if os.path.exists(part_out):
                try:
                    os.remove(part_out)
                except OSError:
                    pass
            raise RuntimeError("No video frames decoded from this section.")

        if enc_rc == 0 and os.path.isfile(part_out) and os.path.getsize(part_out) > 1024:
            shutil.move(part_out, out_path)
            return frames_done, max(0.001, time.perf_counter() - t0)

        err_msg = b"".join(enc_err).decode(errors="replace")
        if os.path.exists(part_out):
            try:
                os.remove(part_out)
            except OSError:
                pass
        if attempt_nvenc and out_w >= 160 and out_h >= 144:
            print("NVENC_FALLBACK=libx264", flush=True)
            continue
        raise RuntimeError(f"ffmpeg encode rc={enc_rc}: {err_msg}")

    raise RuntimeError("Video encoding failed.")
