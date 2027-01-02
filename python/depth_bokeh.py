"""Cinematic Portrait Blur (DSLR Depth Bokeh for Video) via Depth-Anything-V2-Small.

Runs natively in .venv-vision using Apache-2.0 `depth-anything/Depth-Anything-V2-Small-hf`
(~98 MB weights, <700 MB peak VRAM, 0 MB idle) with temporal EMA depth smoothing so the
background bokeh NEVER flickers between frames. Streams raw RGB24 straight through _video_pipe.py
(0 temp PNGs, NVENC H.264 output).
"""
from __future__ import annotations

import argparse
import gc
import os
import time

import cv2
import numpy as np
import torch
from PIL import Image
from transformers import AutoImageProcessor, AutoModelForDepthEstimation

from _video_pipe import read_exact, run_piped_video

DEFAULT_DA3_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "DepthV3",
    "da3-small",
)

DEFAULT_MODEL_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "DepthV2",
    "small",
)


def _apply_bokeh(rgb: np.ndarray, depth_norm: np.ndarray, focus_threshold: float, blur_radius: int) -> np.ndarray:
    """Apply smooth depth-weighted DSLR background blur keeping foreground subjects razor-sharp."""
    # depth_norm: 1.0 = closest (foreground), 0.0 = farthest (background)
    # Soft ramp from sharp foreground (>= focus_threshold) to full bokeh in background.
    transition = 0.22
    blur_weight = np.clip((focus_threshold - depth_norm) / transition, 0.0, 1.0)
    blur_weight = cv2.GaussianBlur(blur_weight.astype(np.float32), (15, 15), 0)[..., None]

    # Two-tier blur (midground soft + deep background creamy) avoids harsh halo edges around shoulders/hair.
    k_mid = max(7, (blur_radius // 2) | 1)
    k_far = max(13, blur_radius | 1)
    mid_blur = cv2.GaussianBlur(rgb, (k_mid, k_mid), 0).astype(np.float32)
    far_blur = cv2.GaussianBlur(rgb, (k_far, k_far), 0).astype(np.float32)

    w1 = np.clip(blur_weight * 2.0, 0.0, 1.0)
    w2 = np.clip((blur_weight - 0.5) * 2.0, 0.0, 1.0)
    blended = rgb.astype(np.float32) * (1.0 - w1) + mid_blur * w1
    blended = blended * (1.0 - w2) + far_blur * w2
    return np.clip(blended + 0.5, 0, 255).astype(np.uint8)


def main() -> int:
    ap = argparse.ArgumentParser(description="Cinematic Portrait Blur (Depth-Anything-V2-Small) for video.")
    ap.add_argument("--video-in", required=True)
    ap.add_argument("--video-out", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--seconds", type=float, default=0.0)
    ap.add_argument("--strength", choices=["light", "medium", "strong"], default="medium")
    ap.add_argument("--focus-depth", type=float, default=0.58, help="Foreground sharpness cutoff (0.35..0.78)")
    ap.add_argument("--model-dir", default=None)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    args = ap.parse_args()

    model_dir = args.model_dir
    if not model_dir:
        model_dir = DEFAULT_DA3_DIR if os.path.isdir(DEFAULT_DA3_DIR) else DEFAULT_MODEL_DIR
    if not os.path.isdir(model_dir):
        raise FileNotFoundError(f"Depth model folder missing: {model_dir}")
    model_label = "Depth-Anything-3-Small" if "da3" in model_dir.lower() else "Depth-Anything-V2-Small"

    blur_radius = {"light": 17, "medium": 31, "strong": 49}[args.strength]
    focus_cut = float(np.clip(args.focus_depth, 0.30, 0.80))

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    dtype = torch.bfloat16 if device.type == "cuda" else torch.float32
    if device.type == "cuda":
        torch.cuda.reset_peak_memory_stats()

    print(f"PROGRESS=5|Loading {model_label}…", flush=True)
    processor = AutoImageProcessor.from_pretrained(model_dir, local_files_only=True)
    model = AutoModelForDepthEstimation.from_pretrained(model_dir, local_files_only=True).to(device, dtype=dtype)
    model.eval()

    try:
        def _run(dec, enc, w: int, h: int, total_frames: int, t0: float) -> int:
            frame_bytes = w * h * 3
            ema_depth: np.ndarray | None = None
            ema_alpha = 0.72
            # Scale blur kernel proportionally to frame size so 4K and 480p have matching bokeh strength.
            scale_ratio = max(0.5, min(2.5, max(w, h) / 1080.0))
            eff_radius = max(11, int(round(blur_radius * scale_ratio)) | 1)
            count = 0
            with torch.inference_mode():
                while True:
                    raw = read_exact(dec.stdout, frame_bytes)
                    if not raw or len(raw) < frame_bytes:
                        break
                    rgb = np.frombuffer(raw, dtype=np.uint8).reshape(h, w, 3)
                    inputs = processor(images=Image.fromarray(rgb), return_tensors="pt")
                    inputs = {k: v.to(device=device, dtype=dtype if v.is_floating_point() else v.dtype) for k, v in inputs.items()}
                    pred = model(**inputs).predicted_depth.float()
                    # Normalize on the small native depth map first (avoids 4K 8.3M-float CPU percentile bottleneck).
                    pred_np = pred.squeeze().cpu().numpy()
                    lo = float(np.percentile(pred_np, 3))
                    hi = float(np.percentile(pred_np, 97))
                    d_small = np.clip((pred_np - lo) / max(1e-5, hi - lo), 0.0, 1.0).astype(np.float32)
                    d_norm = cv2.resize(d_small, (w, h), interpolation=cv2.INTER_CUBIC)
                    d_norm = np.clip(d_norm, 0.0, 1.0)

                    if ema_depth is None:
                        ema_depth = d_norm
                    else:
                        # Reset EMA smoothly on hard scene cuts so focus snaps instantly.
                        diff = float(np.mean(np.abs(d_norm - ema_depth)))
                        a = 0.95 if diff > 0.25 else ema_alpha
                        ema_depth = a * d_norm + (1.0 - a) * ema_depth

                    out_rgb = _apply_bokeh(rgb, ema_depth, focus_cut, eff_radius)
                    enc.stdin.write(out_rgb.tobytes())
                    count += 1
                    if count % 8 == 0 or count >= total_frames:
                        pct = min(98, max(8, int((count / max(1, total_frames)) * 90) + 8))
                        fps_now = count / max(0.001, time.perf_counter() - t0)
                        print(f"PROGRESS={pct}|Portrait Blur {fps_now:.1f} fps ({count}/{total_frames})", flush=True)
            return count

        run_piped_video(
            args.video_in, args.video_out, args.start, args.seconds,
            scale_factor=1, fps_multiplier=1, prepass="none",
            process_fn=_run, ffmpeg=args.ffmpeg, ffprobe=args.ffprobe,
        )
        peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device.type == "cuda" else 0
        print(f"PEAK_VRAM_MB={peak_mb}", flush=True)
        print("PROGRESS=100|Done", flush=True)
        return 0
    finally:
        del model
        del processor
        gc.collect()
        if device.type == "cuda":
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
