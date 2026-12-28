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


def _probe_frame_count(input_path: str) -> int:
    ffprobe = _resolve_bin(FFPROBE, "ffprobe")
    try:
        out = subprocess.check_output(
            [
                ffprobe, "-v", "error", "-select_streams", "v:0",
                "-count_packets", "-show_entries", "stream=nb_read_packets",
                "-of", "csv=p=0", input_path,
            ],
            text=True,
            timeout=15,
        ).strip()
        val = int(out.splitlines()[0].strip())
        if val > 0:
            return val
    except Exception:
        pass
    try:
        out = subprocess.check_output(
            [
                ffprobe, "-v", "error", "-select_streams", "v:0",
                "-show_entries", "stream=r_frame_rate,duration",
                "-of", "csv=p=0", input_path,
            ],
            text=True,
            timeout=10,
        ).strip()
        parts = [p.strip() for p in out.split(",")]
        if len(parts) == 2:
            num, den = (parts[0].split("/") + ["1"])[:2]
            fps = float(num) / max(1.0, float(den))
            dur = float(parts[1])
            if fps > 0 and dur > 0:
                return max(1, int(round(fps * dur)))
    except Exception:
        pass
    return 0


def _format_eta(seconds_left: float) -> str:
    sec = max(0, int(round(seconds_left)))
    if sec < 60:
        return f"~{sec}s left"
    mins, rem = divmod(sec, 60)
    if mins < 60:
        return f"~{mins}m {rem:02d}s left" if mins < 10 else f"~{mins}m left"
    hrs, mins = divmod(mins, 60)
    return f"~{hrs}h {mins:02d}m left"


def _run_with_progress(cmd, cwd, env, expected_chunks: int = 1):
    """Run SeedVR2 and convert Chunk + Encoding/Upscaling/Decoding batch lines into smooth global PROGRESS=<pct>|<detail>."""
    import re
    import time
    chunk_pat = re.compile(r"Chunk\s+(\d+)/(\d+)", re.IGNORECASE)
    batch_pat = re.compile(r"(Encoding|Upscaling|Decoding) batch (\d+)/(\d+)")
    # Relative weight of each phase inside a single chunk (0.0 .. 1.0)
    phase_bands = {"Encoding": (0.00, 0.25), "Upscaling": (0.25, 0.78), "Decoding": (0.78, 1.00)}

    env = dict(env)
    env["PYTHONIOENCODING"] = "utf-8"
    proc = subprocess.Popen(
        cmd, cwd=cwd, env=env,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
        text=True, encoding="utf-8", errors="replace",
    )
    total_chunks = max(1, expected_chunks)
    current_chunk = 1
    saw_explicit_chunk = False
    prev_phase = ""
    last_pct = 14
    last_emit = 0.0
    t_start = time.perf_counter()
    tail: list[str] = []

    def emit(global_frac: float, detail: str, force: bool = False):
        nonlocal last_pct, last_emit
        global_frac = max(0.0, min(1.0, global_frac))
        pct = min(89, max(15, int(15 + global_frac * 74)))
        now = time.perf_counter()
        if not force and pct <= last_pct and (now - last_emit) < 3.0:
            return
        if pct > last_pct:
            last_pct = pct
        last_emit = now
        eta_str = ""
        elapsed = now - t_start
        if global_frac >= 0.04 and elapsed >= 8.0:
            est_total = elapsed / global_frac
            eta_str = f" · {_format_eta(est_total - elapsed)}"
        print(f"PROGRESS={last_pct}|{detail}{eta_str}", flush=True)

    try:
        assert proc.stdout is not None
        for line in proc.stdout:
            s = line.strip()
            if s:
                tail.append(s)
                if len(tail) > 25:
                    tail.pop(0)
            cm = chunk_pat.search(line)
            if cm:
                saw_explicit_chunk = True
                current_chunk = max(1, int(cm.group(1)))
                total_chunks = max(current_chunk, int(cm.group(2)))
                prev_phase = ""
                emit((current_chunk - 1) / total_chunks, f"SeedVR2 chunk {current_chunk}/{total_chunks}", force=True)
                continue
            bm = batch_pat.search(line)
            if bm:
                phase = bm.group(1)
                cur = int(bm.group(2))
                total = max(1, int(bm.group(3)))
                # Fallback if stdout omitted 'Chunk n/m': detect wrap-around from Decoding back to Encoding
                if not saw_explicit_chunk and phase == "Encoding" and cur == 1 and prev_phase == "Decoding":
                    current_chunk = min(total_chunks, current_chunk + 1)
                prev_phase = phase
                lo, hi = phase_bands[phase]
                chunk_local = lo + (hi - lo) * min(1.0, cur / total)
                global_frac = ((current_chunk - 1) + chunk_local) / total_chunks
                chunk_tag = f"chunk {current_chunk}/{total_chunks} · " if total_chunks > 1 else ""
                emit(global_frac, f"SeedVR2 {chunk_tag}{phase} {cur}/{total}")
        rc = proc.wait()
        if rc != 0 and tail:
            print("\n".join(tail[-10:]), file=sys.stderr, flush=True)
        return rc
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
    # Prevent extreme >4.5x single-jump hallucination on micro-res footage (e.g. 160x120 -> 540p, 360p -> 720p, >=480p -> 1080p)
    if args.resolution > 0:
        target_res = args.resolution
    elif short_side <= 240:
        target_res = 540
    elif short_side < 480:
        target_res = 720
    else:
        target_res = 1080

    # Prefer FP8 (clean skin & eyes, zero 4-bit mottling/dot-grid) over Q4_K_M whenever installed.
    fp8_path = os.path.join(models_dir, "seedvr2_ema_3b_fp8_e4m3fn.safetensors")
    dit_model = "seedvr2_ema_3b_fp8_e4m3fn.safetensors" if os.path.isfile(fp8_path) else "seedvr2_ema_3b-Q4_K_M.gguf"
    # batch_size=5 keeps 3D VAE decode strictly inside 12 GB VRAM (zero PCIe shared-RAM stall);
    # 768px tile + 128px overlap prevents checkerboard/tile seams while guarding 1080p frames.
    batch_size = "5"
    chunk_size = "45"
    use_vae_tiling = True

    # Pre-flight GPU free VRAM check via nvidia-smi (0 MB parent CUDA context!)
    try:
        smi = subprocess.check_output(
            ["nvidia-smi", "--query-gpu=memory.free,memory.total", "--format=csv,noheader,nounits"],
            text=True,
            timeout=5,
        ).strip().splitlines()[0]
        parts = [int(x.strip()) for x in smi.split(",")]
        if len(parts) == 2:
            free_mb, total_mb = parts
            print(f"PREFLIGHT_VRAM_FREE_MB={free_mb}/{total_mb}", flush=True)
            if free_mb < 4500:
                print(f"Low free GPU memory ({free_mb} MB free). Close other GPU apps before running SeedVR2.", file=sys.stderr)
                return 2
    except Exception:
        pass

    ffmpeg = _resolve_bin(FFMPEG, "ffmpeg")
    ffmpeg_dir = os.path.dirname(ffmpeg)
    env = os.environ.copy()
    if os.path.isdir(ffmpeg_dir) and ffmpeg_dir not in env.get("PATH", ""):
        env["PATH"] = ffmpeg_dir + os.pathsep + env.get("PATH", "")

    import time
    t0 = time.perf_counter()
    print("PROGRESS=5|Preparing clip for SeedVR2…", flush=True)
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
        clip_frames = _probe_frame_count(clip_in)
        chunk_int = int(chunk_size)
        expected_chunks = max(1, (clip_frames + chunk_int - 1) // chunk_int) if clip_frames > 0 else 1
        model_label = "SeedVR2 3B FP8" if "fp8" in dit_model.lower() else "SeedVR2 3B"
        print(f"PROGRESS=15|Starting {model_label} ({expected_chunks} chunk{'s' if expected_chunks != 1 else ''})…", flush=True)

        cmd = [
            sys.executable, cli_py, clip_in,
            "--output", raw_out,
            "--output_format", "mp4",
            "--video_backend", "ffmpeg",
            "--model_dir", models_dir,
            "--dit_model", dit_model,
            "--resolution", str(target_res),
            "--batch_size", batch_size,
            "--uniform_batch_size",
            "--chunk_size", chunk_size,
            "--temporal_overlap", "3",
            "--color_correction", "wavelet",
            "--cache_dit",
            "--cache_vae",
            "--dit_offload_device", "cpu",
            "--vae_offload_device", "cpu",
            "--blocks_to_swap", "20",
            "--swap_io_components",
        ]
        if use_vae_tiling:
            cmd += [
                "--vae_encode_tiled",
                "--vae_encode_tile_size", "768",
                "--vae_encode_tile_overlap", "128",
                "--vae_decode_tiled",
                "--vae_decode_tile_size", "768",
                "--vae_decode_tile_overlap", "128",
            ]
        res = _run_with_progress(cmd, repo_dir, env, expected_chunks=expected_chunks)
        if res != 0 or not os.path.isfile(raw_out):
            return res or 1

        print(f"ELAPSED_SEC={time.perf_counter() - t0:.2f}", flush=True)
        print("PROGRESS=90|Muxing original audio…", flush=True)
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
