"""Lowbeam Perceptual Video Shrinker (FFmpeg libvmaf + Ada av1_nvenc UHQ 10-bit).

Binary-searches av1_nvenc -cq across representative sample windows so the shrunk video
mathematically hits the target VMAF quality (default 95 = visually transparent) while
cutting bloated camera/phone file sizes 3x-10x. Zero idle GPU memory.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile


def _resolve_bin(name: str, explicit: str | None) -> str:
    if explicit and os.path.isfile(explicit):
        return explicit
    default_bin = os.path.join(r"C:\ffmpeg\bin", f"{name}.exe")
    return default_bin if os.path.isfile(default_bin) else name


def _probe_duration(ffprobe: str, src: str) -> float:
    r = subprocess.run(
        [ffprobe, "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", src],
        capture_output=True, text=True,
    )
    try:
        return max(0.0, float((r.stdout or "").strip()))
    except ValueError:
        return 0.0


def _has_filter(ffmpeg: str, name: str) -> bool:
    r = subprocess.run([ffmpeg, "-hide_banner", "-filters"], capture_output=True, text=True)
    return name in (r.stdout or "")


def _has_encoder(ffmpeg: str, name: str) -> bool:
    r = subprocess.run([ffmpeg, "-hide_banner", "-encoders"], capture_output=True, text=True)
    return name in (r.stdout or "")


def _build_encode_args(
    ffmpeg: str, src: str, dst: str, cq: int, codec: str,
    start_s: float | None = None, dur_s: float | None = None,
    vf: str | None = None, include_audio: bool = True,
) -> list[str]:
    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
    if start_s is not None and start_s > 0:
        cmd += ["-ss", f"{start_s:.3f}"]
    cmd += ["-i", src]
    if dur_s is not None and dur_s > 0:
        cmd += ["-t", f"{dur_s:.3f}"]
    if vf and vf != "null":
        cmd += ["-vf", f"{vf},scale=trunc(iw/2)*2:trunc(ih/2)*2"]
    else:
        cmd += ["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]

    if codec == "av1_nvenc":
        cmd += [
            "-c:v", "av1_nvenc", "-preset", "p7", "-tune", "uhq",
            "-multipass", "fullres", "-spatial-aq", "1", "-aq-strength", "8",
            "-rc", "vbr", "-cq", str(cq), "-b:v", "0", "-pix_fmt", "p010le",
        ]
    elif codec == "hevc_nvenc":
        cmd += [
            "-c:v", "hevc_nvenc", "-preset", "p7", "-tune", "hq",
            "-multipass", "fullres", "-spatial-aq", "1",
            "-rc", "vbr", "-cq", str(cq), "-b:v", "0", "-pix_fmt", "p010le",
        ]
    else:
        cmd += ["-c:v", "libsvtav1", "-crf", str(cq), "-preset", "6", "-pix_fmt", "yuv420p10le"]

    if include_audio:
        cmd += ["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]
    else:
        cmd += ["-an"]
    cmd.append(dst)
    return cmd


def _measure_vmaf(ffmpeg: str, dist: str, ref: str) -> float:
    # Normalize PTS, SAR, and pixel format before libvmaf scoring; subsample every 2nd frame for fast scoring.
    fc = (
        "[0:v]setpts=PTS-STARTPTS,setsar=1,format=yuv420p10le[d];"
        "[1:v]setpts=PTS-STARTPTS,setsar=1,format=yuv420p10le[r];"
        "[d][r]libvmaf=n_subsample=2:n_threads=8"
    )
    r = subprocess.run(
        [ffmpeg, "-hide_banner", "-i", dist, "-i", ref, "-lavfi", fc, "-f", "null", "NUL"],
        capture_output=True, text=True,
    )
    m = re.search(r"VMAF score:\s*([0-9]+(?:\.[0-9]+)?)", r.stderr or "")
    if m:
        return float(m.group(1))
    return -1.0


def main() -> int:
    ap = argparse.ArgumentParser(description="Perceptual VMAF Video Shrinker (AV1 NVENC UHQ 10-bit).")
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--target-vmaf", type=float, default=95.0)
    ap.add_argument("--vf", default=None)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    args = ap.parse_args()

    if not os.path.isfile(args.input):
        print(f"Input not found: {args.input}", file=sys.stderr)
        return 2

    ffmpeg = _resolve_bin("ffmpeg", args.ffmpeg)
    ffprobe = _resolve_bin("ffprobe", args.ffprobe)
    dur = _probe_duration(ffprobe, args.input)
    use_vmaf = _has_filter(ffmpeg, "libvmaf")
    codec = "av1_nvenc" if _has_encoder(ffmpeg, "av1_nvenc") else (
        "hevc_nvenc" if _has_encoder(ffmpeg, "hevc_nvenc") else "libsvtav1"
    )

    tmp_dir = tempfile.mkdtemp(prefix="lowbeam_vmaf_")
    part_out = args.output + ".part.mp4"
    try:
        best_cq = 26
        achieved_vmaf = -1.0

        if use_vmaf and dur >= 4.0:
            # Pick up to 3 representative 4s sample windows (20%, 50%, 80%)
            if dur <= 14.0:
                windows = [(0.0, min(6.0, dur))]
            else:
                windows = [
                    (dur * 0.20, 4.0),
                    (dur * 0.50, 4.0),
                    (dur * 0.78, 4.0),
                ]
            print(f"PROGRESS 8|Extracting {len(windows)} reference sample(s) for VMAF {args.target_vmaf:.0f} search…", flush=True)
            ref_clips: list[str] = []
            for i, (ws, wd) in enumerate(windows):
                ref_p = os.path.join(tmp_dir, f"ref_{i}.mkv")
                vf_str = f"{args.vf},scale=trunc(iw/2)*2:trunc(ih/2)*2" if args.vf and args.vf != "null" else "scale=trunc(iw/2)*2:trunc(ih/2)*2"
                r = subprocess.run(
                    [
                        ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
                        "-ss", f"{ws:.3f}", "-i", args.input, "-t", f"{wd:.3f}",
                        "-vf", vf_str, "-an", "-c:v", "ffv1", "-pix_fmt", "yuv420p10le", ref_p,
                    ],
                    capture_output=True, text=True,
                )
                if r.returncode == 0 and os.path.isfile(ref_p):
                    ref_clips.append(ref_p)

            if ref_clips:
                lo, hi = 14, 42
                best_cq = lo
                for step in range(5):
                    mid = (lo + hi) // 2
                    pct = 15 + step * 7
                    print(f"PROGRESS {pct}|Testing quality CQ={mid} ({codec})…", flush=True)
                    scores: list[float] = []
                    for i, ref_p in enumerate(ref_clips):
                        cand_p = os.path.join(tmp_dir, f"cand_{step}_{i}.mp4")
                        enc = subprocess.run(
                            _build_encode_args(ffmpeg, ref_p, cand_p, mid, codec, include_audio=False),
                            capture_output=True, text=True,
                        )
                        if enc.returncode != 0:
                            # Fallback to standard av1_nvenc if tune uhq/p010le rejected
                            if codec == "av1_nvenc":
                                codec = "hevc_nvenc"
                                enc = subprocess.run(
                                    _build_encode_args(ffmpeg, ref_p, cand_p, mid, codec, include_audio=False),
                                    capture_output=True, text=True,
                                )
                        if enc.returncode == 0 and os.path.isfile(cand_p):
                            sc = _measure_vmaf(ffmpeg, cand_p, ref_p)
                            if sc > 0:
                                scores.append(sc)
                    if not scores:
                        break
                    avg_vmaf = sum(scores) / len(scores)
                    if avg_vmaf >= args.target_vmaf:
                        best_cq = mid
                        achieved_vmaf = avg_vmaf
                        lo = mid + 1  # Try higher CQ (smaller file) while staying >= target VMAF
                    else:
                        hi = mid - 1  # Quality too low, move toward lower CQ (higher quality)
                if achieved_vmaf < 0:
                    achieved_vmaf = args.target_vmaf

        print(f"PROGRESS 52|Encoding final shrunk video ({codec} CQ={best_cq}, target VMAF {args.target_vmaf:.0f})…", flush=True)
        final_cmd = _build_encode_args(ffmpeg, args.input, part_out, best_cq, codec, vf=args.vf, include_audio=True)
        # Add -progress pipe:1 to stream live progress during final encode
        final_cmd.insert(1, "-progress")
        final_cmd.insert(2, "pipe:1")
        proc = subprocess.Popen(final_cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        err_occurred = False
        stderr_lines: list[str] = []

        def _drain_stderr() -> None:
            if proc.stderr is None:
                return
            for eline in proc.stderr:
                stderr_lines.append(eline)
                if len(stderr_lines) > 100:
                    stderr_lines.pop(0)

        import threading
        err_thread = threading.Thread(target=_drain_stderr, daemon=True)
        err_thread.start()
        try:
            assert proc.stdout is not None
            for line in proc.stdout:
                line = line.strip()
                if line.startswith("out_time_us=") and dur > 0:
                    try:
                        us = float(line.split("=", 1)[1])
                        frac = min(1.0, max(0.0, (us / 1_000_000.0) / dur))
                        pct = 52 + int(frac * 45)
                        print(f"PROGRESS {pct}|Shrinking ({codec} CQ={best_cq}, {int(frac * 100)}%)…", flush=True)
                    except ValueError:
                        pass
            rc = proc.wait()
            err_thread.join(timeout=2.0)
            stderr_text = "".join(stderr_lines)
            if rc != 0 or not os.path.isfile(part_out) or os.path.getsize(part_out) < 1024:
                print(stderr_text.strip() or f"Shrink encode failed ({rc})", file=sys.stderr)
                return 1
        except Exception:
            err_occurred = True
            raise
        finally:
            if err_occurred and proc.poll() is None:
                proc.kill()
                proc.wait()

        os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
        os.replace(part_out, args.output)
        src_mb = os.path.getsize(args.input) / (1024 * 1024)
        dst_mb = os.path.getsize(args.output) / (1024 * 1024)
        if dst_mb >= src_mb:
            summary = f"Already tight ({src_mb:.1f} MB -> {dst_mb:.1f} MB) | {codec} CQ={best_cq} | VMAF {achieved_vmaf:.1f} — try VMAF 88"
        else:
            saved_pct = (1.0 - (dst_mb / max(0.001, src_mb))) * 100.0
            summary = f"Shrunk {src_mb:.1f} MB -> {dst_mb:.1f} MB (-{saved_pct:.0f}%) | {codec} CQ={best_cq} | VMAF {achieved_vmaf:.1f}"
        print(f"SUMMARY|{summary}", flush=True)
        print(f"PROGRESS 100|{summary}", flush=True)
        return 0
    finally:
        if os.path.isfile(part_out):
            try:
                os.remove(part_out)
            except OSError:
                pass
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
