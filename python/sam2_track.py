"""SAM 2.1 Hiera Tiny moving-object video mask propagator for Lowbeam ProPainter.

Takes an input video clip and a painted binary mask for frame 0, extracts the painted object's
bounding box and interior positive points, and uses Meta's Apache-2.0 SAM 2.1 Hiera Tiny
(via transformers Sam2VideoModel in bfloat16, video frames stored on CPU) to track the object
frame-by-frame and write sorted grayscale binary PNG masks (%05d.png) into --mask-dir.

VRAM footprint: <2 GB peak on RTX 4070 SUPER; 0 MB idle after process exit.
"""
from __future__ import annotations

import argparse
import gc
import os
import sys

import cv2
import numpy as np
import torch
from transformers import Sam2VideoModel, Sam2VideoProcessor

DEFAULT_MODEL_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "SAM2",
    "sam2.1-hiera-tiny",
)


def _extract_prompt_from_mask(bin_mask: np.ndarray) -> tuple[list[float], list[list[float]], list[int]]:
    ys, xs = np.nonzero(bin_mask > 0)
    if len(xs) == 0:
        raise RuntimeError("Painted mask is empty.")
    x1, y1 = float(xs.min()), float(ys.min())
    x2, y2 = float(xs.max()), float(ys.max())
    # Sample up to 3 interior foreground points evenly across the painted stroke so SAM 2 locks onto the object.
    pts: list[list[float]] = []
    labels: list[int] = []
    n = len(xs)
    for frac in (0.25, 0.5, 0.75):
        idx = min(n - 1, max(0, int(n * frac)))
        pts.append([float(xs[idx]), float(ys[idx])])
        labels.append(1)
    return [x1, y1, x2, y2], pts, labels


def _load_video_frames_rgb(video_path: str) -> tuple[list[np.ndarray], int, int]:
    cap = cv2.VideoCapture(video_path)
    if not cap.isOpened():
        raise RuntimeError(f"Could not open video: {video_path}")
    frames: list[np.ndarray] = []
    w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
    h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
    try:
        while True:
            ok, bgr = cap.read()
            if not ok:
                break
            frames.append(cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB))
    finally:
        cap.release()
    if not frames:
        raise RuntimeError("Video contained 0 readable frames.")
    h, w = frames[0].shape[:2]
    return frames, w, h


def track_video_masks(
    video_path: str,
    mask_path: str,
    mask_dir: str,
    model_dir: str = DEFAULT_MODEL_DIR,
    dilate_px: int = 4,
) -> int:
    if not os.path.isfile(video_path):
        raise FileNotFoundError(f"Video not found: {video_path}")
    if not os.path.isfile(mask_path):
        raise FileNotFoundError(f"Mask not found: {mask_path}")
    if not os.path.isdir(model_dir):
        raise FileNotFoundError(f"SAM 2.1 model folder not found: {model_dir}")

    os.makedirs(mask_dir, exist_ok=True)
    frames, w, h = _load_video_frames_rgb(video_path)
    total = len(frames)

    raw_mask = cv2.imread(mask_path, cv2.IMREAD_UNCHANGED)
    if raw_mask is None:
        raise RuntimeError(f"Could not read mask image: {mask_path}")
    if raw_mask.ndim == 3 and raw_mask.shape[2] == 4:
        gray = cv2.cvtColor(raw_mask[:, :, :3], cv2.COLOR_BGR2GRAY)
        m = np.maximum(gray, raw_mask[:, :, 3])
    elif raw_mask.ndim == 3:
        m = cv2.cvtColor(raw_mask, cv2.COLOR_BGR2GRAY)
    else:
        m = raw_mask
    if m.shape[:2] != (h, w):
        m = cv2.resize(m, (w, h), interpolation=cv2.INTER_NEAREST)
    _, bin_mask0 = cv2.threshold(m, 32, 255, cv2.THRESH_BINARY)

    box, pts, labels = _extract_prompt_from_mask(bin_mask0)

    device = "cuda" if torch.cuda.is_available() else "cpu"
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    print("SAM2_PROGRESS 5 Loading SAM 2.1 Tiny…", flush=True)
    processor = Sam2VideoProcessor.from_pretrained(model_dir, local_files_only=True)
    model = Sam2VideoModel.from_pretrained(model_dir, local_files_only=True).to(device, dtype=dtype)
    model.eval()

    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (dilate_px * 2 + 1, dilate_px * 2 + 1)) if dilate_px > 0 else None

    try:
        with torch.inference_mode():
            session = processor.init_video_session(
                video=frames,
                inference_device=device,
                inference_state_device="cpu",
                processing_device="cpu",
                video_storage_device="cpu",
                dtype=dtype,
            )
            processor.add_inputs_to_inference_session(
                inference_session=session,
                frame_idx=0,
                obj_ids=1,
                input_boxes=[[box]],
                input_points=[[pts]],
                input_labels=[[labels]],
            )
            # Run initial segmentation on frame 0 so the memory bank has a valid seed before propagating.
            _ = model(inference_session=session, frame_idx=0)

            written = 0
            for out in model.propagate_in_video_iterator(session, start_frame_idx=0):
                fidx = int(out.frame_idx)
                post = processor.post_process_masks(
                    [out.pred_masks],
                    original_sizes=[(h, w)],
                    binarize=True,
                )[0]
                arr = post.detach().cpu().numpy()
                while arr.ndim > 2:
                    arr = arr[0]
                mask_u8 = (arr > 0).astype(np.uint8) * 255
                # On frame 0 union with the painted stroke so we never miss edges the user explicitly painted.
                if fidx == 0:
                    mask_u8 = np.maximum(mask_u8, bin_mask0)
                if kernel is not None and np.any(mask_u8):
                    mask_u8 = cv2.dilate(mask_u8, kernel, iterations=1)
                cv2.imwrite(os.path.join(mask_dir, f"{fidx:05d}.png"), mask_u8)
                written += 1
                if written == 1 or written == total or written % 10 == 0:
                    pct = 10 + int((written / max(1, total)) * 88)
                    print(f"SAM2_PROGRESS {pct} Tracked {written}/{total} frames", flush=True)

            peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
            print(f"SAM2_DONE frames={written} peak_vram_mb={peak_mb}", flush=True)
            return written
    finally:
        del model
        del processor
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()


def main() -> int:
    ap = argparse.ArgumentParser(description="Track moving object across video frames using SAM 2.1 Tiny.")
    ap.add_argument("--video", required=True)
    ap.add_argument("--mask", required=True)
    ap.add_argument("--mask-dir", required=True)
    ap.add_argument("--model-dir", default=DEFAULT_MODEL_DIR)
    ap.add_argument("--dilate", type=int, default=4)
    args = ap.parse_args()

    track_video_masks(
        video_path=os.path.abspath(args.video),
        mask_path=os.path.abspath(args.mask),
        mask_dir=os.path.abspath(args.mask_dir),
        model_dir=os.path.abspath(args.model_dir),
        dilate_px=max(0, args.dilate),
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
