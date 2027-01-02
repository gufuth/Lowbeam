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
    est_count = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)
    # Bound RAM on long clips (>180 frames) if a caller invokes this helper directly.
    max_bytes = 384 * 1024 * 1024
    est_bytes = max(1, est_count) * max(1, w) * max(1, h) * 3
    scale = 1.0
    if est_count > 180 or est_bytes > max_bytes:
        scale = min(1.0, (max_bytes / max(1, est_bytes)) ** 0.5)
    target_w = max(2, int(round(w * scale)) & ~1) if scale < 0.98 and w > 0 else w
    target_h = max(2, int(round(h * scale)) & ~1) if scale < 0.98 and h > 0 else h
    used_bytes = 0
    try:
        while True:
            ok, bgr = cap.read()
            if not ok:
                break
            if target_w > 0 and target_h > 0 and (bgr.shape[1] != target_w or bgr.shape[0] != target_h):
                bgr = cv2.resize(bgr, (target_w, target_h), interpolation=cv2.INTER_AREA)
            rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
            used_bytes += rgb.nbytes
            if len(frames) >= 180 and used_bytes > max_bytes:
                break
            frames.append(rgb)
    finally:
        cap.release()
    if not frames:
        raise RuntimeError("Video contained 0 readable frames.")
    h, w = frames[0].shape[:2]
    return frames, w, h


def _pick_carry_seed(masks: list[np.ndarray], fallback: np.ndarray) -> np.ndarray:
    for mk in reversed(masks):
        if int(np.count_nonzero(mk > 0)) >= 16:
            return mk
    return fallback


def _track_chunk(
    model,
    processor,
    chunk_rgb: list[np.ndarray],
    seed_mask: np.ndarray,
    device: str,
    dtype: torch.dtype,
    use_mask_prompt: bool,
) -> list[np.ndarray]:
    h, w = chunk_rgb[0].shape[:2]
    masks: list[np.ndarray] = [np.zeros((h, w), dtype=np.uint8) for _ in range(len(chunk_rgb))]
    session = processor.init_video_session(
        video=chunk_rgb,
        inference_device=device,
        inference_state_device="cpu",
        processing_device="cpu",
        video_storage_device="cpu",
        dtype=dtype,
    )
    added = False
    if use_mask_prompt and np.count_nonzero(seed_mask > 0) >= 16:
        try:
            processor.add_inputs_to_inference_session(
                inference_session=session,
                frame_idx=0,
                obj_ids=1,
                input_masks=[(seed_mask > 0).astype(np.uint8)],
            )
            added = True
        except Exception:
            added = False
    if not added:
        box, pts, labels = _extract_prompt_from_mask(seed_mask)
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
        masks[fidx] = (arr > 0).astype(np.uint8) * 255
    del session
    return masks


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
    cap = cv2.VideoCapture(video_path)
    if not cap.isOpened():
        raise RuntimeError(f"Could not open video: {video_path}")
    w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
    h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
    total = max(1, int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0))
    if w <= 0 or h <= 0:
        cap.release()
        raise RuntimeError("Video contained 0 readable frames.")

    raw_mask = cv2.imread(mask_path, cv2.IMREAD_UNCHANGED)
    if raw_mask is None:
        cap.release()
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

    # Validate painted mask up front before loading SAM 2.1 weights.
    _extract_prompt_from_mask(bin_mask0)

    device = "cuda" if torch.cuda.is_available() else "cpu"
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    print("SAM2_PROGRESS 5 Loading SAM 2.1 Tiny…", flush=True)
    processor = Sam2VideoProcessor.from_pretrained(model_dir, local_files_only=True)
    model = Sam2VideoModel.from_pretrained(model_dir, local_files_only=True).to(device, dtype=dtype)
    model.eval()

    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (dilate_px * 2 + 1, dilate_px * 2 + 1)) if dilate_px > 0 else None
    px = w * h
    chunk_len = 24 if px > 1920 * 1080 else (45 if px > 1280 * 720 else 90)

    try:
        written = 0
        seed_mask = bin_mask0
        first_chunk = True
        with torch.inference_mode():
            while True:
                chunk_rgb: list[np.ndarray] = []
                while len(chunk_rgb) < chunk_len:
                    ok, bgr = cap.read()
                    if not ok:
                        break
                    chunk_rgb.append(cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB))
                if not chunk_rgb:
                    break
                raw_masks = _track_chunk(
                    model, processor, chunk_rgb, seed_mask, device, dtype,
                    use_mask_prompt=not first_chunk,
                )
                first_chunk = False
                for raw_mk in raw_masks:
                    mask_u8 = raw_mk.copy()
                    # On frame 0 union with the painted stroke so we never miss edges the user explicitly painted.
                    if written == 0:
                        mask_u8 = np.maximum(mask_u8, bin_mask0)
                    if kernel is not None and np.any(mask_u8):
                        mask_u8 = cv2.dilate(mask_u8, kernel, iterations=1)
                    cv2.imwrite(os.path.join(mask_dir, f"{written:05d}.png"), mask_u8)
                    written += 1
                    if written == 1 or written == total or written % 10 == 0:
                        pct = 10 + int(min(1.0, written / max(1, total)) * 88)
                        print(f"SAM2_PROGRESS {pct} Tracked {written}/{total} frames", flush=True)
                seed_mask = _pick_carry_seed(raw_masks, seed_mask)
                del chunk_rgb, raw_masks

        if written == 0:
            raise RuntimeError("Video contained 0 readable frames.")
        peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
        print(f"SAM2_DONE frames={written} peak_vram_mb={peak_mb}", flush=True)
        return written
    finally:
        cap.release()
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
