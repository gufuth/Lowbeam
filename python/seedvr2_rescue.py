"""ByteDance SeedVR2 3B (GGUF Q4_K_M) local video rescue runner for Lowbeam.

Runs in .venv-vision with 12 GB VRAM optimizations (BlockSwap + tiled VAE + CPU offload),
preserves audio from the selected range, cleans up temp files, and exits with 0 MB idle VRAM.
"""
from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import tempfile

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE = r"C:\ffmpeg\bin\ffprobe.exe"


def _resolve_bin(default_path: str, fallback: str) -> str:
    return default_path if os.path.exists(default_path) else fallback


def _probe_short_side(input_path: str) -> int:
    ffprobe = _resolve_bin(FFPROBE, "ffprobe")
    try:
        out = subprocess.check_output(
            [
                ffprobe, "-v", "error", "-select_streams", "v:0",
                "-show_entries", "stream=width,height", "-of", "csv=p=0", input_path,
            ],
            text=True,
        ).strip()
        parts = [int(x) for x in out.split(",") if x.strip().isdigit()]
        if len(parts) == 2:
            return min(parts[0], parts[1])
    except Exception:
        pass
    return 480


def _run_with_progress(cmd, cwd, env):
    """Run SeedVR2 and turn its 'Encoding/Upscaling/Decoding batch n/m' lines into PROGRESS 15..88."""
    import re
    pat = re.compile(r"(Encoding|Upscaling|Decoding) batch (\d+)/(\d+)")
    bands = {"Encoding": (15, 35), "Upscaling": (35, 70), "Decoding": (70, 88)}
    env = dict(env)
    env["PYTHONIOENCODING"] = "utf-8"
    proc = subprocess.Popen(cmd, cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=None,
                            text=True, encoding="utf-8", errors="replace")
    last = -1
    try:
        for line in proc.stdout:
            m = pat.search(line)
            if m:
                lo, hi = bands[m.group(1)]
                total = max(1, int(m.group(3)))
                pct = int(lo + (hi - lo) * min(1.0, int(m.group(2)) / total))
                if pct != last:
                    last = pct
                    print(f"PROGRESS {pct}", flush=True)
        return proc.wait()
    finally:
        if proc.poll() is None:
            proc.kill()


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--seconds", type=float, default=10.0)
    ap.add_argument("--resolution", type=int, default=0)
    args = ap.parse_args()

    local_app = os.environ.get("LOCALAPPDATA", "")
    seed_root = os.path.join(local_app, "Lowbeam", "Components", "Models", "SeedVR2")
    repo_dir = os.path.join(seed_root, "repo")
    models_dir = os.path.join(seed_root, "models", "SEEDVR2")
    cli_py = os.path.join(repo_dir, "inference_cli.py")
    if not os.path.isfile(cli_py):
        print(f"SeedVR2 repo missing: {cli_py}", file=sys.stderr)
        return 1

    short_side = _probe_short_side(args.input)
    target_res = args.resolution if args.resolution > 0 else (720 if short_side < 480 else 1080)

    ffmpeg = _resolve_bin(FFMPEG, "ffmpeg")
    ffmpeg_dir = os.path.dirname(ffmpeg)
    env = os.environ.copy()
    if os.path.isdir(ffmpeg_dir) and ffmpeg_dir not in env.get("PATH", ""):
        env["PATH"] = ffmpeg_dir + os.pathsep + env.get("PATH", "")

    print("PROGRESS 5", flush=True)
    with tempfile.TemporaryDirectory(prefix="lowbeam_seedvr2_") as tmp:
        clip_in = os.path.join(tmp, "clip_in.mp4")
        raw_out = os.path.join(tmp, "seedvr2_out.mp4")

        cut_cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
        if args.start > 0:
            cut_cmd += ["-ss", f"{args.start:.3f}"]
        cut_cmd += ["-i", args.input]
        if args.seconds > 0:
            cut_cmd += ["-t", f"{args.seconds:.3f}"]
        cut_cmd += [
            "-map", "0:v:0", "-map", "0:a:0?", "-fps_mode", "cfr",
            "-c:v", "libx264", "-crf", "16", "-preset", "fast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", clip_in,
        ]
        subprocess.run(cut_cmd, check=True)
        print("PROGRESS 15", flush=True)

        cmd = [
            sys.executable, cli_py, clip_in,
            "--output", raw_out,
            "--output_format", "mp4",
            "--video_backend", "ffmpeg",
            "--model_dir", models_dir,
            "--dit_model", "seedvr2_ema_3b-Q4_K_M.gguf",
            "--resolution", str(target_res),
            "--batch_size", "5",
            "--uniform_batch_size",
            "--chunk_size", "50",
            "--temporal_overlap", "2",
            "--cache_dit",
            "--cache_vae",
            "--dit_offload_device", "cpu",
            "--vae_offload_device", "cpu",
            "--blocks_to_swap", "16",
            "--vae_encode_tiled",
            "--vae_decode_tiled",
        ]
        res = _run_with_progress(cmd, repo_dir, env)
        if res != 0 or not os.path.isfile(raw_out):
            return res or 1

        print("PROGRESS 90", flush=True)
        os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
        part_out = args.output + ".part.mp4"
        try:
            mux_cmd = [
                ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
                "-i", raw_out, "-i", clip_in,
                "-map", "0:v:0", "-map", "1:a:0?",
                "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
                "-shortest", "-movflags", "+faststart", part_out,
            ]
            subprocess.run(mux_cmd, check=True)
            shutil.move(part_out, args.output)
        finally:
            if os.path.exists(part_out):
                try:
                    os.remove(part_out)
                except OSError:
                    pass

    print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
