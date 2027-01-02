"""Offline live-action upscaling via Spandrel (RealPLKSR / SPAN-ldl / ESRGAN / SwinIR) with tiled CUDA BF16.
Supports:
- Single image: --input <img_in> --output <img_out>
- Direct FFmpeg raw-RGB24 piped video (0 temp PNGs, dynamic batching): --video-in <mp4> --video-out <mp4> [--start S] [--seconds D] [--prepass none|atadenoise|hqdn3d]
- Legacy frame dir: --input-dir <dir> --output-dir <dir>
"""
from __future__ import annotations

import argparse
import glob
import os
import time

import cv2
import numpy as np
import torch
from spandrel import ModelLoader

from _video_pipe import choose_batch_size, read_exact, run_piped_video


def upscale_tile(model, x: torch.Tensor, tile: int = 512, overlap: int = 32) -> torch.Tensor:
    b, _, h, w = x.shape
    scale = getattr(model, "scale", 2)
    use_cuda = x.device.type == "cuda"
    amp_dtype = torch.bfloat16 if use_cuda else torch.float32
    if h <= tile and w <= tile:
        with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_cuda):
            return model(x).to(amp_dtype)

    stride = tile - overlap
    out = torch.zeros((b, 3, h * scale, w * scale), device=x.device, dtype=torch.float32)
    wt = torch.zeros((1, 1, h * scale, w * scale), device=x.device, dtype=torch.float32)
    hs = sorted(set(list(range(0, max(1, h - tile), stride)) + [max(0, h - tile)]))
    ws = sorted(set(list(range(0, max(1, w - tile), stride)) + [max(0, w - tile)]))
    ov_s = max(1, overlap * scale)
    ramp_in = torch.linspace(0.05, 1.0, ov_s, device=x.device, dtype=torch.float32)
    ramp_out = torch.linspace(1.0, 0.05, ov_s, device=x.device, dtype=torch.float32)
    for y in hs:
        for x0 in ws:
            ye, xe = min(h, y + tile), min(w, x0 + tile)
            with torch.amp.autocast("cuda", dtype=amp_dtype, enabled=use_cuda):
                p = model(x[:, :, y:ye, x0:xe]).float()
            th, tw = (ye - y) * scale, (xe - x0) * scale
            wy = torch.ones(th, device=x.device, dtype=torch.float32)
            wx = torch.ones(tw, device=x.device, dtype=torch.float32)
            if y > 0 and th >= ov_s:
                wy[:ov_s] = ramp_in
            if ye < h and th >= ov_s:
                wy[-ov_s:] = ramp_out
            if x0 > 0 and tw >= ov_s:
                wx[:ov_s] = ramp_in
            if xe < w and tw >= ov_s:
                wx[-ov_s:] = ramp_out
            w2d = (wy[:, None] * wx[None, :]).view(1, 1, th, tw)
            out[:, :, y * scale : ye * scale, x0 * scale : xe * scale] += p * w2d
            wt[:, :, y * scale : ye * scale, x0 * scale : xe * scale] += w2d
    return (out / wt.clamp_min(1e-4)).to(amp_dtype)


def process_one(loaded, device: torch.device, in_path: str, out_path: str, tile: int, emit_progress: bool = False) -> None:
    bgr = cv2.imread(in_path, cv2.IMREAD_COLOR)
    if bgr is None:
        raise RuntimeError(f"Could not read image: {in_path}")
    img = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
    t = torch.from_numpy(img).permute(2, 0, 1).unsqueeze(0).to(device).float().div_(255.0)
    with torch.inference_mode():
        out = upscale_tile(loaded, t, tile=tile).float()
    out_np = (torch.clamp(out, 0, 1)[0].permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
    out_abs = os.path.abspath(out_path)
    os.makedirs(os.path.dirname(out_abs), exist_ok=True)
    _, ext = os.path.splitext(out_abs)
    ext = ext or ".png"
    tmp_out = out_abs + ".part" + ext
    if emit_progress:
        print("PROGRESS=95|Saving upscaled image…", flush=True)
    try:
        if not cv2.imwrite(tmp_out, cv2.cvtColor(out_np, cv2.COLOR_RGB2BGR)):
            raise RuntimeError(f"Failed to write output image: {tmp_out}")
        os.replace(tmp_out, out_abs)
    finally:
        if os.path.exists(tmp_out):
            try:
                os.remove(tmp_out)
            except OSError:
                pass


def process_video_pipe(loaded, device: torch.device, args: argparse.Namespace) -> None:
    scale = int(getattr(loaded, "scale", 2))

    def _run(dec, enc, w: int, h: int, total_frames: int, t0: float) -> int:
        frame_bytes = w * h * 3
        batch_size = choose_batch_size(w, h)
        count = 0
        buf: list[np.ndarray] = []

        def flush_batch() -> None:
            nonlocal count
            if not buf:
                return
            arr = np.stack(buf, axis=0)
            t = torch.from_numpy(arr).to(device, non_blocking=True).permute(0, 3, 1, 2).float().div_(255.0)
            with torch.inference_mode():
                out = upscale_tile(loaded, t, tile=args.tile).float()
            out_u8 = (torch.clamp(out, 0.0, 1.0).permute(0, 2, 3, 1) * 255.0).round().to(torch.uint8).cpu().numpy()
            for i in range(out_u8.shape[0]):
                enc.stdin.write(out_u8[i].tobytes())
            count += len(buf)
            buf.clear()
            if count % max(4, batch_size * 2) == 0 or count >= total_frames:
                pct = min(98, max(2, int((count / max(1, total_frames)) * 96) + 2))
                fps_now = count / max(0.001, time.perf_counter() - t0)
                print(f"PROGRESS={pct}|{fps_now:.1f} fps ({count}/{total_frames})", flush=True)

        while True:
            raw = read_exact(dec.stdout, frame_bytes)
            if not raw or len(raw) < frame_bytes:
                break
            buf.append(np.frombuffer(raw, dtype=np.uint8).reshape(h, w, 3).copy())
            if len(buf) >= batch_size:
                flush_batch()
        flush_batch()
        return count

    frames, elapsed = run_piped_video(
        args.video_in, args.video_out, args.start, args.seconds,
        scale_factor=scale, fps_multiplier=1, prepass=args.prepass,
        process_fn=_run, ffmpeg=args.ffmpeg, ffprobe=args.ffprobe,
    )
    print(f"PIPE_FPS={frames / elapsed:.2f}", flush=True)
    print("PROGRESS=100|Done", flush=True)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input")
    ap.add_argument("--output")
    ap.add_argument("--input-dir")
    ap.add_argument("--output-dir")
    ap.add_argument("--video-in")
    ap.add_argument("--video-out")
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--seconds", type=float, default=0.0)
    ap.add_argument("--prepass", choices=["none", "atadenoise", "hqdn3d"], default="none")
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    ap.add_argument("--model", required=True)
    ap.add_argument("--tile", type=int, default=512)
    args = ap.parse_args()

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    loaded = ModelLoader(device=device).load_from_file(args.model)
    loaded.eval()
    print(f"ENGINE=spandrel_{device.type} ({os.path.basename(args.model)})", flush=True)

    try:
        if args.video_in and args.video_out:
            process_video_pipe(loaded, device, args)
        elif args.input_dir and args.output_dir:
            os.makedirs(args.output_dir, exist_ok=True)
            files = sorted(glob.glob(os.path.join(args.input_dir, "*.png")))
            for idx, f in enumerate(files):
                out_f = os.path.join(args.output_dir, os.path.basename(f))
                process_one(loaded, device, f, out_f, args.tile)
                if (idx + 1) % 5 == 0 or idx + 1 == len(files):
                    pct = min(80, 35 + int(((idx + 1) / max(1, len(files))) * 45))
                    print(f"PROGRESS {pct}", flush=True)
        elif args.input and args.output:
            print("PROGRESS=15|Upscaling image…", flush=True)
            process_one(loaded, device, args.input, args.output, args.tile, emit_progress=True)
            print("PROGRESS=100|Done", flush=True)
        else:
            raise ValueError("Provide --video-in/--video-out, --input/--output, or --input-dir/--output-dir")
    finally:
        del loaded
        if torch.cuda.is_available():
            print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
            torch.cuda.empty_cache()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
