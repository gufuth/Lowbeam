"""Lowbeam v2 — Self-contained CodeFormer Video Face Refiner (GPU, 0 MB idle VRAM).
Restores blurry or splotchy faces frame-by-frame with RetinaFace + ParseNet feathered paste-back
so the background stays untouched and real facial identity is preserved (fidelity w=0.65 default).
Streams raw RGB24 through FFmpeg pipes via _video_pipe.py (zero disk PNG bloat).
"""
from __future__ import annotations

import argparse
import gc
import os
import sys
import time

import cv2
import numpy as np
import torch

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _codeformer_arch import CodeFormer
from _video_pipe import read_exact, run_piped_video


def _default_weights_dir() -> str:
    local = os.environ.get("LOCALAPPDATA", "")
    return os.path.join(local, "Lowbeam", "Components", "Models", "EnhanceWeights")


def _load_models(weights_dir: str, device: torch.device):
    from facexlib.utils.face_restoration_helper import FaceRestoreHelper

    for req_name in ("codeformer.pth", "detection_Resnet50_Final.pth", "parsing_parsenet.pth"):
        req_path = os.path.join(weights_dir, req_name)
        if not os.path.isfile(req_path):
            raise FileNotFoundError(f"CodeFormer required weight missing: {req_path}")
    ckpt_path = os.path.join(weights_dir, "codeformer.pth")

    net = CodeFormer(
        dim_embd=512,
        codebook_size=1024,
        n_head=8,
        n_layers=9,
        connect_list=["32", "64", "128", "256"],
    ).to(device)
    ckpt = torch.load(ckpt_path, map_location="cpu", weights_only=True)
    state = ckpt.get("params_ema", ckpt.get("params", ckpt))
    net.load_state_dict(state, strict=True)
    net.eval()

    face_helper = FaceRestoreHelper(
        upscale_factor=1,
        face_size=512,
        crop_ratio=(1, 1),
        det_model="retinaface_resnet50",
        save_ext="png",
        use_parse=True,
        device=device,
        model_rootpath=weights_dir,
    )
    return net, face_helper


def _restore_frame_bgr(
    bgr: np.ndarray,
    net: CodeFormer,
    face_helper,
    fidelity: float,
    device: torch.device,
) -> tuple[np.ndarray, int]:
    face_helper.clean_all()
    face_helper.read_image(bgr)
    num_det = face_helper.get_face_landmarks_5(
        only_center_face=False,
        resize=640,
        eye_dist_threshold=5,
    )
    if not num_det or len(face_helper.all_landmarks_5) == 0:
        return bgr, 0

    try:
        face_helper.align_warp_face()
        valid_faces = 0
        for cropped_bgr in face_helper.cropped_faces:
            if cropped_bgr is None or cropped_bgr.size == 0:
                continue
            rgb = cv2.cvtColor(cropped_bgr, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
            t = torch.from_numpy(rgb.transpose(2, 0, 1)).unsqueeze(0).to(device)
            t = (t - 0.5) / 0.5
            with torch.inference_mode():
                out_t = net(t, w=fidelity, adain=True)
            out_rgb = ((out_t.squeeze(0).clamp(-1.0, 1.0) * 0.5 + 0.5).permute(1, 2, 0).cpu().numpy() * 255.0).round().astype(np.uint8)
            face_helper.add_restored_face(cv2.cvtColor(out_rgb, cv2.COLOR_RGB2BGR))
            valid_faces += 1

        if valid_faces == 0 or any(m is None for m in face_helper.affine_matrices):
            return bgr, 0
        face_helper.get_inverse_affine(None)
        restored = face_helper.paste_faces_to_input_image()
        return restored, valid_faces
    except cv2.error:
        return bgr, 0


def main() -> int:
    ap = argparse.ArgumentParser(description="Lowbeam CodeFormer Video Face Refiner")
    ap.add_argument("--input", default="")
    ap.add_argument("--output", default="")
    ap.add_argument("--image-in", default="")
    ap.add_argument("--image-out", default="")
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--seconds", type=float, default=0.0)
    ap.add_argument("--fidelity", type=float, default=0.65, help="0.35 (stronger restore) .. 0.85 (strict original)")
    ap.add_argument("--weights-dir", default="")
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    args = ap.parse_args()

    fidelity = max(0.2, min(0.95, float(args.fidelity)))
    weights_dir = args.weights_dir or _default_weights_dir()
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    if device.type == "cuda":
        torch.cuda.reset_peak_memory_stats()

    print(f"PROGRESS=1 STAGE=Loading CodeFormer face refiner (fidelity {fidelity:.2f})...", flush=True)
    net, face_helper = _load_models(weights_dir, device)
    faces_total = 0

    try:
        if args.image_in and args.image_out:
            bgr = cv2.imread(args.image_in, cv2.IMREAD_COLOR)
            if bgr is None:
                raise RuntimeError(f"Could not read image: {args.image_in}")
            restored_bgr, n_faces = _restore_frame_bgr(bgr, net, face_helper, fidelity, device)
            os.makedirs(os.path.dirname(os.path.abspath(args.image_out)), exist_ok=True)
            cv2.imwrite(args.image_out, restored_bgr)
            print(f"CODEFORMER_IMG_OK faces={n_faces}", flush=True)
            return 0
        if not args.input or not args.output:
            raise ValueError("Specify --input and --output (or --image-in and --image-out).")
        def process(dec, enc, w: int, h: int, total_frames: int, t0: float) -> int:
            nonlocal faces_total
            frame_bytes = w * h * 3
            idx = 0
            last_pct = 2
            while True:
                raw = read_exact(dec.stdout, frame_bytes)
                if len(raw) < frame_bytes:
                    break
                rgb = np.frombuffer(raw, dtype=np.uint8).reshape(h, w, 3)
                bgr = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)
                restored_bgr, n_faces = _restore_frame_bgr(bgr, net, face_helper, fidelity, device)
                faces_total += n_faces
                out_rgb = cv2.cvtColor(restored_bgr, cv2.COLOR_BGR2RGB)
                enc.stdin.write(out_rgb.tobytes())
                idx += 1
                pct = min(98, 2 + int(95 * idx / max(1, total_frames)))
                if pct >= last_pct + 2 or idx == 1:
                    last_pct = pct
                    elapsed = max(0.1, time.perf_counter() - t0)
                    fps_now = idx / elapsed
                    eta = max(0, int((total_frames - idx) / max(0.01, fps_now)))
                    print(
                        f"PROGRESS={pct} STAGE=Refining faces frame {idx}/{total_frames} ({fps_now:.1f} fps, ~{eta}s left)",
                        flush=True,
                    )
            return idx

        frames_done, elapsed = run_piped_video(
            args.input,
            args.output,
            args.start,
            args.seconds,
            scale_factor=1,
            fps_multiplier=1,
            prepass="none",
            process_fn=process,
            ffmpeg=args.ffmpeg,
            ffprobe=args.ffprobe,
        )
        vram_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if torch.cuda.is_available() else 0
        print(f"PROGRESS=100 STAGE=Done ({frames_done} frames, {faces_total} face passes in {elapsed:.1f}s)", flush=True)
        print(f"CODEFORMER_OK frames={frames_done} faces={faces_total} peak_vram_mb={vram_mb} elapsed={elapsed:.2f}s", flush=True)
        return 0
    finally:
        del net, face_helper
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
