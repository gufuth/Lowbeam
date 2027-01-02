"""SAM 2.1 Hiera Tiny Moving-Object FX & Smart 9:16 Auto-Reframe for Lowbeam.

Reuses the already-installed Apache-2.0 SAM 2.1 Hiera Tiny model (~400 MB VRAM, 0 MB idle)
with bounded chunked tracking so RAM stays lean even on 60s clips.

Modes:
- `--mode blur`     : Smoothly Gaussian-blurs a moving face, person, or license plate across the clip.
- `--mode pixelate` : Applies a clean mosaic pixelation box/mask that tracks a moving face/object.
- `--mode reframe`  : Tracks the painted subject across a 16:9 / widescreen video and smoothly crops
                      to vertical 9:16 with velocity-damped EMA pan smoothing (zero camera jitter).
"""
from __future__ import annotations

import argparse
import gc
import os
import shutil
import subprocess
import sys
import tempfile

import cv2
import numpy as np
import torch
from transformers import Sam2VideoModel, Sam2VideoProcessor

from _video_pipe import FFMPEG_DEFAULT, FFPROBE_DEFAULT, probe_nvenc_available, probe_video, resolve_bin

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
    pts: list[list[float]] = []
    labels: list[int] = []
    n = len(xs)
    for frac in (0.25, 0.5, 0.75):
        idx = min(n - 1, max(0, int(n * frac)))
        pts.append([float(xs[idx]), float(ys[idx])])
        labels.append(1)
    return [x1, y1, x2, y2], pts, labels


def _track_chunk_masks(
    model,
    processor,
    frames_rgb: list[np.ndarray],
    seed_mask: np.ndarray,
    device: str,
    dtype: torch.dtype,
    use_mask_prompt: bool = False,
) -> list[np.ndarray]:
    h, w = frames_rgb[0].shape[:2]
    masks: list[np.ndarray] = [np.zeros((h, w), dtype=np.uint8) for _ in range(len(frames_rgb))]
    with torch.inference_mode():
        session = processor.init_video_session(
            video=frames_rgb,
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
        for out in model.propagate_in_video_iterator(session, start_frame_idx=0):
            fidx = int(out.frame_idx)
            post = processor.post_process_masks([out.pred_masks], original_sizes=[(h, w)], binarize=True)[0]
            arr = post.detach().cpu().numpy()
            while arr.ndim > 2:
                arr = arr[0]
            masks[fidx] = (arr > 0).astype(np.uint8) * 255
    return masks


def _pick_carry_seed(masks: list[np.ndarray], fallback: np.ndarray) -> np.ndarray:
    """Carry forward the latest solid mask (>=16 px) so stray noise or brief end-of-chunk occlusion never loses tracking."""
    for mk in reversed(masks):
        if int(np.count_nonzero(mk > 0)) >= 16:
            return mk
    return fallback


def _apply_blur_or_pixelate(bgr: np.ndarray, mask_u8: np.ndarray, mode: str, strength: int) -> np.ndarray:
    if not np.any(mask_u8):
        return bgr
    h, w = bgr.shape[:2]
    dil = cv2.dilate(mask_u8, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (11, 11)), iterations=1)
    feather = cv2.GaussianBlur(dil.astype(np.float32) / 255.0, (21, 21), 0)[..., None]
    if mode == "pixelate":
        block = max(8, min(48, int(round(strength * 0.65))))
        small = cv2.resize(bgr, (max(1, w // block), max(1, h // block)), interpolation=cv2.INTER_LINEAR)
        effect = cv2.resize(small, (w, h), interpolation=cv2.INTER_NEAREST)
    else:
        k = max(15, int(strength) | 1)
        effect = cv2.GaussianBlur(bgr, (k, k), 0)
    out = bgr.astype(np.float32) * (1.0 - feather) + effect.astype(np.float32) * feather
    return np.clip(out + 0.5, 0, 255).astype(np.uint8)


def _smooth_centers(raw_cx: list[float], alpha: float = 0.08) -> list[float]:
    if not raw_cx:
        return []
    # Forward-backward EMA smoothing eliminates jitter and lag completely.
    fwd = [raw_cx[0]]
    for c in raw_cx[1:]:
        fwd.append(fwd[-1] * (1.0 - alpha) + c * alpha)
    bwd = [fwd[-1]]
    for c in reversed(fwd[:-1]):
        bwd.append(bwd[-1] * (1.0 - alpha) + c * alpha)
    bwd.reverse()
    return bwd


def _encode_pipe(ffmpeg: str, out_mp4: str, src_clip: str, w: int, h: int, fps: float):
    tmp_out = out_mp4 + ".part.mp4"
    codecs = []
    if w >= 160 and h >= 144 and probe_nvenc_available(ffmpeg):
        codecs.append(["-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p"])
    codecs.append(["-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"])
    for vcodec in codecs:
        cmd = [
            ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", "bgr24", "-s", f"{w}x{h}", "-r", f"{fps:.4f}", "-i", "pipe:0",
            "-i", src_clip,
            "-map", "0:v:0", "-map", "1:a:0?",
            *vcodec, "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
            tmp_out,
        ]
        yield cmd, tmp_out


def main() -> int:
    ap = argparse.ArgumentParser(description="SAM 2.1 moving-object blur/pixelate and Smart 9:16 Auto-Reframe.")
    ap.add_argument("--input", required=True)
    ap.add_argument("--mask", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--mode", choices=["blur", "pixelate", "reframe"], default="blur")
    ap.add_argument("--strength", type=int, default=45)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=30.0)
    ap.add_argument("--model-dir", default=DEFAULT_MODEL_DIR)
    ap.add_argument("--chunk-frames", type=int, default=90)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    args = ap.parse_args()

    ff = resolve_bin(args.ffmpeg or FFMPEG_DEFAULT, "ffmpeg")
    ffp = resolve_bin(args.ffprobe or FFPROBE_DEFAULT, "ffprobe")

    inp = os.path.abspath(args.input)
    mask_in = os.path.abspath(args.mask)
    out_path = os.path.abspath(args.output)
    if not os.path.isfile(inp) or not os.path.isfile(mask_in):
        raise FileNotFoundError("Input video or mask is missing.")
    if not os.path.isdir(args.model_dir):
        raise FileNotFoundError(f"SAM 2.1 model directory not found: {args.model_dir}")

    dur = min(max(1.0, float(args.duration)), 120.0)
    start = max(0.0, float(args.start))
    device = "cuda" if torch.cuda.is_available() else "cpu"
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    _, _, probed_fps, fps_raw, _, _, _ = probe_video(inp, ffprobe=ffp)
    with tempfile.TemporaryDirectory(prefix="lowbeam_sam2fx_") as tmp:
        clip_mp4 = os.path.join(tmp, "clip.mp4")
        print("PROGRESS 5|Preparing video section…", flush=True)
        subprocess.run(
            [
                ff, "-hide_banner", "-loglevel", "error", "-y",
                "-ss", f"{start:.3f}", "-i", inp, "-t", f"{dur:.3f}",
                "-fps_mode", "cfr",
                "-vf", f"fps={fps_raw},scale=trunc(iw/2)*2:trunc(ih/2)*2",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k", clip_mp4,
            ],
            check=True,
        )

        cap = cv2.VideoCapture(clip_mp4)
        w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
        h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
        fps = float(probed_fps or cap.get(cv2.CAP_PROP_FPS) or 30.0)
        total_est = max(1, int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or round(fps * dur)))
        cap.release()

        raw_mask = cv2.imread(mask_in, cv2.IMREAD_UNCHANGED)
        if raw_mask is None:
            raise RuntimeError("Could not decode painted mask.")
        if raw_mask.ndim == 3 and raw_mask.shape[2] == 4:
            m = np.maximum(cv2.cvtColor(raw_mask[:, :, :3], cv2.COLOR_BGR2GRAY), raw_mask[:, :, 3])
        elif raw_mask.ndim == 3:
            m = cv2.cvtColor(raw_mask, cv2.COLOR_BGR2GRAY)
        else:
            m = raw_mask
        if m.shape[:2] != (h, w):
            m = cv2.resize(m, (w, h), interpolation=cv2.INTER_NEAREST)
        _, cur_seed_mask = cv2.threshold(m, 32, 255, cv2.THRESH_BINARY)

        print("PROGRESS 12|Loading SAM 2.1 Tiny (~400 MB VRAM)…", flush=True)
        processor = Sam2VideoProcessor.from_pretrained(args.model_dir, local_files_only=True)
        model = Sam2VideoModel.from_pretrained(args.model_dir, local_files_only=True).to(device, dtype=dtype)
        model.eval()

        # Pass 1 (chunked): adapt chunk size to frame area so 4K clips never blow CPU RAM.
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        px = w * h
        auto_cap = 24 if px > 1920 * 1080 else (45 if px > 1280 * 720 else 90)
        chunk_len = max(16, min(int(args.chunk_frames), auto_cap))
        try:
            if args.mode == "reframe":
                # Enforce exact 9:16 crop on both landscape AND tall portrait inputs.
                max_even_w = max(2, w - (w % 2))
                max_even_h = max(2, h - (h % 2))
                aspect = w / max(1.0, float(h))
                if aspect < (9.0 / 16.0) - 0.01:
                    # Tall portrait (e.g. 1:2) -> keep width, crop height cleanly to 9:16.
                    out_w = max_even_w
                    out_h = min(max_even_h, int(round(out_w * 16.0 / 9.0)))
                    out_h -= out_h % 2
                else:
                    out_h = max_even_h
                    out_w = min(max_even_w, int(round(out_h * 9.0 / 16.0)))
                    out_w -= out_w % 2
                out_w = max(2, min(max_even_w, out_w))
                out_h = max(2, min(max_even_h, out_h))

                if out_w >= max_even_w - 2 and out_h >= max_even_h - 2:
                    # Already 9:16 — no tracking pan needed; copy prepared CFR clip cleanly.
                    print("PROGRESS 80|Video is already 9:16 — saving clean vertical copy…", flush=True)
                    shutil.copy2(clip_mp4, out_path)
                    print("PEAK_VRAM_MB=0", flush=True)
                    print("PROGRESS 100|Done", flush=True)
                    return 0

                # Compute smoothed 9:16 crop center X across chunks, then render single clean pass.
                raw_centers: list[float] = []
                last_cx = w / 2.0
                cap = cv2.VideoCapture(clip_mp4)
                processed = 0
                first_chunk = True
                try:
                    while True:
                        chunk_rgb: list[np.ndarray] = []
                        while len(chunk_rgb) < chunk_len:
                            ok, bgr = cap.read()
                            if not ok:
                                break
                            chunk_rgb.append(cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB))
                        if not chunk_rgb:
                            break
                        masks = _track_chunk_masks(model, processor, chunk_rgb, cur_seed_mask, device, dtype, use_mask_prompt=not first_chunk)
                        first_chunk = False
                        for mk in masks:
                            ys, xs = np.nonzero(mk > 0)
                            if len(xs) >= 16:
                                last_cx = float(np.median(xs))
                            raw_centers.append(last_cx)
                        cur_seed_mask = _pick_carry_seed(masks, cur_seed_mask)
                        processed += len(chunk_rgb)
                        pct = 15 + int(min(1.0, processed / total_est) * 60)
                        print(f"PROGRESS {pct}|Tracking subject ({processed}/{total_est} frames)…", flush=True)
                finally:
                    cap.release()

                smooth_cx = _smooth_centers(raw_centers, alpha=0.07)
                y0 = max(0, (h - out_h) // 2)

                print("PROGRESS 78|Rendering smooth 9:16 vertical crop…", flush=True)
                rendered = False
                for cmd, tmp_out in _encode_pipe(ff, out_path, clip_mp4, out_w, out_h, fps):
                    if os.path.isfile(tmp_out):
                        try:
                            os.remove(tmp_out)
                        except OSError:
                            pass
                    enc = subprocess.Popen(cmd, stdin=subprocess.PIPE)
                    cap = cv2.VideoCapture(clip_mp4)
                    idx = 0
                    pipe_broken = False
                    failed_exc = False
                    rc = -1
                    try:
                        assert enc.stdin is not None
                        while True:
                            ok, bgr = cap.read()
                            if not ok:
                                break
                            cx = smooth_cx[min(idx, len(smooth_cx) - 1)] if smooth_cx else (w / 2.0)
                            x0 = int(round(max(0.0, min(w - out_w, cx - out_w / 2.0))))
                            crop = np.ascontiguousarray(bgr[y0 : y0 + out_h, x0 : x0 + out_w])
                            try:
                                enc.stdin.write(crop.tobytes())
                            except (BrokenPipeError, OSError):
                                pipe_broken = True
                                break
                            idx += 1
                    except BaseException:
                        failed_exc = True
                        raise
                    finally:
                        cap.release()
                        if enc.stdin:
                            try:
                                enc.stdin.close()
                            except (BrokenPipeError, OSError):
                                pipe_broken = True
                        if failed_exc or pipe_broken:
                            if enc.poll() is None:
                                try:
                                    enc.kill()
                                except OSError:
                                    pass
                        else:
                            try:
                                enc.wait(timeout=10)
                            except subprocess.TimeoutExpired:
                                if enc.poll() is None:
                                    try:
                                        enc.kill()
                                    except OSError:
                                        pass
                        rc = enc.wait()
                    if not pipe_broken and rc == 0 and os.path.isfile(tmp_out) and os.path.getsize(tmp_out) > 1024:
                        shutil.move(tmp_out, out_path)
                        rendered = True
                        break
                    if os.path.isfile(tmp_out):
                        try:
                            os.remove(tmp_out)
                        except OSError:
                            pass
                if not rendered:
                    raise RuntimeError("Failed to encode 9:16 Auto-Reframe output.")
            else:
                # Blur or pixelate: stream chunked tracking straight into FFmpeg encoder!
                rendered = False
                for cmd, tmp_out in _encode_pipe(ff, out_path, clip_mp4, w, h, fps):
                    if os.path.isfile(tmp_out):
                        try:
                            os.remove(tmp_out)
                        except OSError:
                            pass
                    enc = subprocess.Popen(cmd, stdin=subprocess.PIPE)
                    cap = cv2.VideoCapture(clip_mp4)
                    processed = 0
                    seed = cur_seed_mask.copy()
                    first_chunk = True
                    pipe_broken = False
                    failed_exc = False
                    rc = -1
                    try:
                        assert enc.stdin is not None
                        while True:
                            chunk_bgr: list[np.ndarray] = []
                            chunk_rgb: list[np.ndarray] = []
                            while len(chunk_bgr) < chunk_len:
                                ok, bgr = cap.read()
                                if not ok:
                                    break
                                chunk_bgr.append(bgr)
                                chunk_rgb.append(cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB))
                            if not chunk_bgr:
                                break
                            masks = _track_chunk_masks(model, processor, chunk_rgb, seed, device, dtype, use_mask_prompt=not first_chunk)
                            first_chunk = False
                            for bgr_f, mk in zip(chunk_bgr, masks):
                                out_f = _apply_blur_or_pixelate(bgr_f, mk, args.mode, args.strength)
                                try:
                                    enc.stdin.write(np.ascontiguousarray(out_f).tobytes())
                                except (BrokenPipeError, OSError):
                                    pipe_broken = True
                                    break
                            if pipe_broken:
                                break
                            seed = _pick_carry_seed(masks, seed)
                            processed += len(chunk_bgr)
                            pct = 15 + int(min(1.0, processed / total_est) * 80)
                            label = "Blurring" if args.mode == "blur" else "Pixelating"
                            print(f"PROGRESS {pct}|{label} tracked object ({processed}/{total_est} frames)…", flush=True)
                    except BaseException:
                        failed_exc = True
                        raise
                    finally:
                        cap.release()
                        if enc.stdin:
                            try:
                                enc.stdin.close()
                            except (BrokenPipeError, OSError):
                                pipe_broken = True
                        if failed_exc or pipe_broken:
                            if enc.poll() is None:
                                try:
                                    enc.kill()
                                except OSError:
                                    pass
                        else:
                            try:
                                enc.wait(timeout=10)
                            except subprocess.TimeoutExpired:
                                if enc.poll() is None:
                                    try:
                                        enc.kill()
                                    except OSError:
                                        pass
                        rc = enc.wait()
                    if not pipe_broken and rc == 0 and os.path.isfile(tmp_out) and os.path.getsize(tmp_out) > 1024:
                        shutil.move(tmp_out, out_path)
                        rendered = True
                        break
                    if os.path.isfile(tmp_out):
                        try:
                            os.remove(tmp_out)
                        except OSError:
                            pass
                if not rendered:
                    raise RuntimeError(f"Failed to encode SAM 2.1 {args.mode} video.")

            peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
            print(f"PEAK_VRAM_MB={peak_mb}", flush=True)
            print("PROGRESS 100|Done", flush=True)
            return 0
        finally:
            del model
            del processor
            gc.collect()
            if device == "cuda":
                torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
