"""MatAnyone 2 Hair-Accurate Moving Person Video Cutout for Lowbeam.

Uses Apache-2.0 `PeiqingYang/MatAnyone2` seeded from a frame-0 user mask (refined automatically
with SAM 2.1 Tiny on frame 0 so loose paint strokes lock cleanly onto the person's full silhouette!).

Background modes (`--bg-mode`):
- `green` : Clean chroma-key green screen MP4 (for OBS / Premiere / CapCut)
- `blur`  : Creamy blurred background portrait MP4 (subject isolated cleanly around hair strands)
- `alpha` : Transparent VP9 `.webm` (`yuva420p`) with real alpha channel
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

from _video_pipe import FFMPEG_DEFAULT, FFPROBE_DEFAULT, probe_nvenc_available, probe_video, resolve_bin

LOCAL_COMP = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components")
MATANYONE_REPO = os.path.join(LOCAL_COMP, "Models", "MatAnyone2", "repo")
MATANYONE_WEIGHTS = os.path.join(LOCAL_COMP, "Models", "MatAnyone2", "weights")
SAM2_MODEL_DIR = os.path.join(LOCAL_COMP, "Models", "SAM2", "sam2.1-hiera-tiny")


def _refine_frame0_mask_with_sam2(frame0_rgb: np.ndarray, painted_bin: np.ndarray, device: str) -> np.ndarray:
    """Use SAM 2.1 Tiny on frame 0 alone to turn a rough brush stroke into a crisp full-person mask."""
    ys, xs = np.nonzero(painted_bin > 0)
    if len(xs) == 0:
        raise RuntimeError("Painted mask is empty. Paint over the person first.")
    if not os.path.isdir(SAM2_MODEL_DIR):
        raise FileNotFoundError(f"SAM 2.1 model directory missing: {SAM2_MODEL_DIR}")
    from transformers import Sam2Model, Sam2Processor

    h, w = frame0_rgb.shape[:2]
    x1, y1, x2, y2 = float(xs.min()), float(ys.min()), float(xs.max()), float(ys.max())
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    proc = Sam2Processor.from_pretrained(SAM2_MODEL_DIR, local_files_only=True)
    mdl = Sam2Model.from_pretrained(SAM2_MODEL_DIR, local_files_only=True).to(device, dtype=dtype)
    mdl.eval()
    try:
        from PIL import Image
        inputs = proc(images=Image.fromarray(frame0_rgb), input_boxes=[[[x1, y1, x2, y2]]], return_tensors="pt").to(device)
        with torch.inference_mode():
            outputs = mdl(**inputs)
        masks = proc.post_process_masks(outputs.pred_masks.cpu(), inputs["original_sizes"])[0]
        scores = outputs.iou_scores.cpu().numpy().reshape(-1)
        best_idx = int(np.argmax(scores)) if len(scores) > 0 else 0
        arr = masks[0, best_idx].numpy() if masks.ndim >= 3 else masks[0].numpy()
        refined = (arr > 0).astype(np.uint8) * 255
        if refined.shape[:2] != (h, w):
            refined = cv2.resize(refined, (w, h), interpolation=cv2.INTER_NEAREST)
        if not np.any(refined):
            raise RuntimeError("SAM 2.1 could not detect a person under the painted mask. Paint a wider stroke over the subject.")
        return refined
    finally:
        del mdl
        del proc
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()


def main() -> int:
    ap = argparse.ArgumentParser(description="MatAnyone 2 hair-accurate moving-person video cutout.")
    ap.add_argument("--input", required=True)
    ap.add_argument("--mask", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--bg-mode", choices=["green", "blur", "alpha"], default="green")
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=15.0)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    args = ap.parse_args()

    ff = resolve_bin(args.ffmpeg or FFMPEG_DEFAULT, "ffmpeg")
    ffp = resolve_bin(args.ffprobe or FFPROBE_DEFAULT, "ffprobe")

    inp = os.path.abspath(args.input)
    mask_in = os.path.abspath(args.mask)
    out_path = os.path.abspath(args.output)
    if args.bg_mode == "alpha" and not out_path.lower().endswith(".webm"):
        raise ValueError("Transparent alpha cutout requires a .webm output path.")
    if not os.path.isfile(inp) or not os.path.isfile(mask_in):
        raise FileNotFoundError("Input video or mask is missing.")
    if not os.path.isdir(MATANYONE_REPO) or not os.path.isdir(MATANYONE_WEIGHTS):
        raise FileNotFoundError("MatAnyone 2 model files are not installed.")

    if MATANYONE_REPO not in sys.path:
        sys.path.insert(0, MATANYONE_REPO)

    from matanyone2.inference.inference_core import InferenceCore
    from matanyone2.model.matanyone2 import MatAnyone2

    dur = min(max(1.0, float(args.duration)), 60.0)
    start = max(0.0, float(args.start))
    device = "cuda" if torch.cuda.is_available() else "cpu"
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    _, _, probed_fps, fps_raw, _, _, _ = probe_video(inp, ffprobe=ffp)
    with tempfile.TemporaryDirectory(prefix="lowbeam_mat2_") as tmp:
        clip_mp4 = os.path.join(tmp, "clip.mp4")
        print("PROGRESS 5|Preparing video section…", flush=True)
        # Cap longest edge to 1280px (covers both 4K landscape and 4K portrait safely).
        scale_vf = f"fps={fps_raw},scale='if(gt(iw,ih),min(1280,iw),-2)':'if(gt(iw,ih),-2,min(1280,ih))',scale=trunc(iw/2)*2:trunc(ih/2)*2"
        subprocess.run(
            [
                ff, "-hide_banner", "-loglevel", "error", "-y",
                "-ss", f"{start:.3f}", "-i", inp, "-t", f"{dur:.3f}",
                "-fps_mode", "cfr",
                "-vf", scale_vf,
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
        ok0, frame0_bgr = cap.read()
        cap.release()
        if not ok0:
            raise RuntimeError("Could not read first frame.")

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
        _, bin_mask0 = cv2.threshold(m, 32, 255, cv2.THRESH_BINARY)
        if not np.any(bin_mask0):
            raise RuntimeError("Painted mask is empty. Paint over the person first.")

        print("PROGRESS 12|Snapping mask to person (SAM 2.1)…", flush=True)
        seed_mask = _refine_frame0_mask_with_sam2(cv2.cvtColor(frame0_bgr, cv2.COLOR_BGR2RGB), bin_mask0, device)

        print("PROGRESS 20|Loading MatAnyone 2 hair-accurate matting…", flush=True)
        model = MatAnyone2.from_pretrained(MATANYONE_WEIGHTS, local_files_only=True).to(device).eval()

        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        is_alpha = args.bg_mode == "alpha" or out_path.lower().endswith(".webm")
        tmp_out = out_path + (".part.webm" if is_alpha else ".part.mp4")

        if is_alpha:
            enc_cmds = [[
                ff, "-hide_banner", "-loglevel", "error", "-y",
                "-f", "rawvideo", "-pix_fmt", "rgba", "-s", f"{w}x{h}", "-r", f"{fps:.4f}", "-i", "pipe:0",
                "-i", clip_mp4,
                "-map", "0:v:0", "-map", "1:a:0?",
                "-c:v", "libvpx-vp9", "-pix_fmt", "yuva420p", "-crf", "26", "-b:v", "0", "-deadline", "good", "-cpu-used", "4",
                "-c:a", "libopus", "-b:a", "128k", "-shortest", tmp_out,
            ]]
        else:
            enc_cmds = []
            if w >= 160 and h >= 144 and probe_nvenc_available(ff):
                enc_cmds.append([
                    ff, "-hide_banner", "-loglevel", "error", "-y",
                    "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{w}x{h}", "-r", f"{fps:.4f}", "-i", "pipe:0",
                    "-i", clip_mp4,
                    "-map", "0:v:0", "-map", "1:a:0?",
                    "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", tmp_out,
                ])
            enc_cmds.append([
                ff, "-hide_banner", "-loglevel", "error", "-y",
                "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{w}x{h}", "-r", f"{fps:.4f}", "-i", "pipe:0",
                "-i", clip_mp4,
                "-map", "0:v:0", "-map", "1:a:0?",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", tmp_out,
            ])

        green_bg = np.array([120.0, 255.0, 155.0], dtype=np.float32).reshape(1, 1, 3)
        n_warmup = 6
        processor = None
        try:
            rendered = False
            for enc_cmd in enc_cmds:
                if os.path.isfile(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
                processor = InferenceCore(model, cfg=model.cfg, device=device)
                with torch.inference_mode(), torch.amp.autocast("cuda", dtype=torch.float16, enabled=(device == "cuda")):
                    f0_rgb = cv2.cvtColor(frame0_bgr, cv2.COLOR_BGR2RGB)
                    f0_t = torch.from_numpy(f0_rgb).permute(2, 0, 1).float().to(device) / 255.0
                    m0_t = torch.from_numpy(seed_mask.astype(np.float32)).to(device)
                    processor.step(f0_t, m0_t, objects=[1])
                    for _ in range(n_warmup):
                        processor.step(f0_t, first_frame_pred=True)

                    enc = subprocess.Popen(enc_cmd, stdin=subprocess.PIPE)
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
                            rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
                            img_t = torch.from_numpy(rgb).permute(2, 0, 1).float().to(device) / 255.0
                            prob = processor.step(img_t)
                            alpha = processor.output_prob_to_mask(prob).detach().float().cpu().numpy()
                            alpha = np.clip(alpha, 0.0, 1.0)[..., None]

                            if is_alpha:
                                a_u8 = np.clip(alpha * 255.0 + 0.5, 0, 255).astype(np.uint8)
                                frame_bytes = np.ascontiguousarray(np.concatenate([rgb, a_u8], axis=2)).tobytes()
                            elif args.bg_mode == "blur":
                                bg = cv2.GaussianBlur(rgb, (41, 41), 0).astype(np.float32)
                                comp = rgb.astype(np.float32) * alpha + bg * (1.0 - alpha)
                                frame_bytes = np.ascontiguousarray(np.clip(comp + 0.5, 0, 255).astype(np.uint8)).tobytes()
                            else:
                                comp = rgb.astype(np.float32) * alpha + green_bg * (1.0 - alpha)
                                frame_bytes = np.ascontiguousarray(np.clip(comp + 0.5, 0, 255).astype(np.uint8)).tobytes()
                            try:
                                enc.stdin.write(frame_bytes)
                            except (BrokenPipeError, OSError):
                                pipe_broken = True
                                break

                            idx += 1
                            if idx % 10 == 0 or idx >= total_est:
                                pct = 24 + int(min(1.0, idx / total_est) * 72)
                                print(f"PROGRESS {pct}|Matting person ({idx}/{total_est} frames)…", flush=True)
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
                raise RuntimeError("MatAnyone 2 FFmpeg encode failed on both GPU and CPU encoders.")

            peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
            print(f"PEAK_VRAM_MB={peak_mb}", flush=True)
            print("PROGRESS 100|Done", flush=True)
            return 0
        finally:
            if os.path.isfile(tmp_out):
                try:
                    os.remove(tmp_out)
                except OSError:
                    pass
            del processor
            del model
            gc.collect()
            if device == "cuda":
                torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
