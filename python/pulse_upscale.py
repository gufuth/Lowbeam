"""Fast 4x photo & video upscaling via PULSE ONNX (HerRei/localsr-models) on CUDAExecutionProvider.
Supports single-image (--input/--output) or batch directory (--input-dir/--output-dir) for video frames.
Exits cleanly with 0 MB idle VRAM.
"""
import argparse
import glob
import os
import _ort_cuda  # noqa: F401 - register torch/lib CUDA DLLs before onnxruntime
import cv2
import numpy as np

PULSE_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", os.path.expanduser("~")),
    "Lowbeam", "Components", "Models", "PULSE",
)


def _find_onnx(variant: str) -> str:
    preferred = (
        "4xLocalSRPhoto_PULSE-96x12.onnx" if variant == "m" else "4xLocalSRPhoto_PULSE-64x8.onnx"
    )
    cand = os.path.join(PULSE_DIR, preferred)
    if os.path.isfile(cand):
        return cand
    for fallback in ("4xLocalSRPhoto_PULSE-96x12.onnx", "4xLocalSRPhoto_PULSE-64x8.onnx"):
        p = os.path.join(PULSE_DIR, fallback)
        if os.path.isfile(p):
            return p
    raise FileNotFoundError(f"PULSE ONNX model missing in {PULSE_DIR}")


def _upscale_tile(sess, in_name: str, out_name: str, rgb_chw: np.ndarray, tile: int = 512, overlap: int = 32, scale: int = 4) -> np.ndarray:
    _, _, h, w = rgb_chw.shape
    if h <= tile and w <= tile:
        return np.clip(sess.run([out_name], {in_name: rgb_chw})[0], 0.0, 1.0)

    stride = max(64, tile - overlap)
    out = np.zeros((1, 3, h * scale, w * scale), dtype=np.float32)
    wt = np.zeros_like(out)
    hs = sorted(set(list(range(0, max(1, h - tile), stride)) + [max(0, h - tile)]))
    ws = sorted(set(list(range(0, max(1, w - tile), stride)) + [max(0, w - tile)]))
    for y in hs:
        for x0 in ws:
            ye, xe = min(h, y + tile), min(w, x0 + tile)
            patch = rgb_chw[:, :, y:ye, x0:xe]
            pred = sess.run([out_name], {in_name: patch})[0]
            out[:, :, y * scale : ye * scale, x0 * scale : xe * scale] += pred
            wt[:, :, y * scale : ye * scale, x0 * scale : xe * scale] += 1.0
    return np.clip(out / np.maximum(wt, 1.0), 0.0, 1.0)


def _process_one(sess, in_name: str, out_name: str, in_path: str, out_path: str, tile: int) -> None:
    raw = cv2.imread(in_path, cv2.IMREAD_UNCHANGED)
    if raw is None:
        raise RuntimeError(f"Could not read image: {in_path}")
    alpha = None
    if raw.ndim == 2:
        bgr = cv2.cvtColor(raw, cv2.COLOR_GRAY2BGR)
    elif raw.shape[2] == 4:
        bgr = raw[:, :, :3]
        alpha = raw[:, :, 3]
    else:
        bgr = raw[:, :, :3]
    rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
    chw = np.ascontiguousarray(np.transpose(rgb, (2, 0, 1))[None, ...], dtype=np.float32)
    pred = _upscale_tile(sess, in_name, out_name, chw, tile=tile, overlap=32, scale=4)
    out_rgb = (np.transpose(pred[0], (1, 2, 0)) * 255.0).round().clip(0, 255).astype(np.uint8)
    out_bgr = cv2.cvtColor(out_rgb, cv2.COLOR_RGB2BGR)
    if alpha is not None:
        h_out, w_out = out_bgr.shape[:2]
        alpha_up = cv2.resize(alpha, (w_out, h_out), interpolation=cv2.INTER_CUBIC)
        out_img = np.dstack([out_bgr, alpha_up])
    else:
        out_img = out_bgr
    out_abs = os.path.abspath(out_path)
    os.makedirs(os.path.dirname(out_abs), exist_ok=True)
    _, ext = os.path.splitext(out_abs)
    ext = ext or ".png"
    tmp_out = out_abs + ".part" + ext
    try:
        if not cv2.imwrite(tmp_out, out_img):
            raise RuntimeError(f"Failed to write output image: {tmp_out}")
        os.replace(tmp_out, out_abs)
    finally:
        if os.path.exists(tmp_out):
            try:
                os.remove(tmp_out)
            except OSError:
                pass


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input")
    ap.add_argument("--output")
    ap.add_argument("--input-dir")
    ap.add_argument("--output-dir")
    ap.add_argument("--variant", choices=["m", "s"], default="m")
    ap.add_argument("--tile", type=int, default=512)
    args = ap.parse_args()

    model_path = _find_onnx(args.variant)
    ort = _ort_cuda.get_ort()
    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    sess = ort.InferenceSession(model_path, providers=providers)
    in_name = sess.get_inputs()[0].name
    out_name = sess.get_outputs()[0].name
    active_prov = sess.get_providers()[0]
    print(f"ENGINE=pulse_photo_{args.variant}_{'cuda' if 'CUDA' in active_prov else 'cpu'} ({os.path.basename(model_path)})", flush=True)

    if args.input_dir and args.output_dir:
        os.makedirs(args.output_dir, exist_ok=True)
        files = sorted(glob.glob(os.path.join(args.input_dir, "*.png")))
        for idx, f in enumerate(files):
            _process_one(sess, in_name, out_name, f, os.path.join(args.output_dir, os.path.basename(f)), args.tile)
            if (idx + 1) % 5 == 0 or idx + 1 == len(files):
                pct = min(80, 35 + int(((idx + 1) / max(1, len(files))) * 45))
                print(f"PROGRESS {pct}", flush=True)
    elif args.input and args.output:
        print("PROGRESS 15|Upscaling photo (PULSE 4x)…", flush=True)
        _process_one(sess, in_name, out_name, args.input, args.output, args.tile)
        print("PROGRESS 95|Saved upscaled photo", flush=True)
        print("PROGRESS 100|Done", flush=True)
    else:
        raise ValueError("Provide either --input/--output or --input-dir/--output-dir")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
