"""Magic Eraser inpainting: LaMa ONNX (CUDA) with dynamic shape handling and feathered full-res compositing."""
import argparse
import os
import cv2
import numpy as np

LAMA_ONNX = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "LaMa",
    "lama.onnx",
)


def _feather_composite(orig_bgr: np.ndarray, inpainted_bgr: np.ndarray, mask_u8: np.ndarray) -> np.ndarray:
    m_bin = (mask_u8 > 127).astype(np.float32)
    # Dilate slightly and blur for seamless full-resolution blending outside the erased region
    dilated = cv2.dilate(m_bin, np.ones((7, 7), np.uint8), iterations=1)
    alpha = cv2.GaussianBlur(dilated, (11, 11), 0)[:, :, None]
    blended = orig_bgr.astype(np.float32) * (1.0 - alpha) + inpainted_bgr.astype(np.float32) * alpha
    return np.clip(blended, 0, 255).astype(np.uint8)


def run_lama_onnx(img_bgr: np.ndarray, mask_u8: np.ndarray) -> np.ndarray | None:
    if not os.path.exists(LAMA_ONNX):
        return None
    from _ort_cuda import get_ort
    ort = get_ort()

    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    sess = ort.InferenceSession(LAMA_ONNX, providers=providers)
    inputs = sess.get_inputs()
    img_in_name = inputs[0].name
    mask_in_name = inputs[1].name
    in_shape = inputs[0].shape

    h, w = img_bgr.shape[:2]
    fixed_h = in_shape[2] if len(in_shape) >= 4 and isinstance(in_shape[2], int) and in_shape[2] > 0 else None
    fixed_w = in_shape[3] if len(in_shape) >= 4 and isinstance(in_shape[3], int) and in_shape[3] > 0 else None

    if fixed_h is not None and fixed_w is not None:
        rgb_res = cv2.cvtColor(cv2.resize(img_bgr, (fixed_w, fixed_h), interpolation=cv2.INTER_AREA), cv2.COLOR_BGR2RGB)
        m_res = cv2.resize((mask_u8 > 127).astype(np.float32), (fixed_w, fixed_h), interpolation=cv2.INTER_NEAREST)
        img_t = np.transpose(rgb_res.astype(np.float32) / 255.0, (2, 0, 1))[None, ...]
        mask_t = (m_res > 0.5).astype(np.float32)[None, None, ...]
        out = sess.run(None, {img_in_name: img_t, mask_in_name: mask_t})[0][0]
        if out.max() <= 1.5:
            out = out * 255.0
        out_rgb = np.clip(np.transpose(out, (1, 2, 0)), 0, 255).astype(np.uint8)
        out_full = cv2.resize(cv2.cvtColor(out_rgb, cv2.COLOR_RGB2BGR), (w, h), interpolation=cv2.INTER_CUBIC)
        out_bgr = _feather_composite(img_bgr, out_full, mask_u8)
    else:
        pad_h = (8 - h % 8) % 8
        pad_w = (8 - w % 8) % 8
        rgb = cv2.cvtColor(img_bgr, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
        m = (mask_u8 > 127).astype(np.float32)
        if pad_h or pad_w:
            rgb = np.pad(rgb, ((0, pad_h), (0, pad_w), (0, 0)), mode="reflect")
            m = np.pad(m, ((0, pad_h), (0, pad_w)), mode="constant")
        img_t = np.transpose(rgb, (2, 0, 1))[None, ...]
        mask_t = m[None, None, ...]
        out = sess.run(None, {img_in_name: img_t, mask_in_name: mask_t})[0][0]
        if out.max() <= 1.5:
            out = out * 255.0
        out_rgb = np.clip(np.transpose(out, (1, 2, 0))[:h, :w], 0, 255).astype(np.uint8)
        out_bgr = _feather_composite(img_bgr, cv2.cvtColor(out_rgb, cv2.COLOR_RGB2BGR), mask_u8)

    print(f"ENGINE=lama_onnx ({sess.get_providers()[0]})", flush=True)
    return out_bgr


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--mask", required=True)
    ap.add_argument("--output", required=True)
    args = ap.parse_args()

    img = cv2.imread(args.input, cv2.IMREAD_COLOR)
    raw_mask = cv2.imread(args.mask, cv2.IMREAD_UNCHANGED)
    if img is None or raw_mask is None:
        raise RuntimeError("Could not read input image or mask")

    if raw_mask.ndim == 3 and raw_mask.shape[2] == 4:
        gray = cv2.cvtColor(raw_mask[:, :, :3], cv2.COLOR_BGR2GRAY)
        mask = np.maximum(gray, raw_mask[:, :, 3])
    elif raw_mask.ndim == 3:
        mask = cv2.cvtColor(raw_mask, cv2.COLOR_BGR2GRAY)
    else:
        mask = raw_mask

    if mask.shape[:2] != img.shape[:2]:
        mask = cv2.resize(mask, (img.shape[1], img.shape[0]), interpolation=cv2.INTER_NEAREST)

    print("PROGRESS 15|Erasing masked area…", flush=True)
    out = run_lama_onnx(img, mask)
    if out is None:
        out = cv2.inpaint(img, (mask > 127).astype(np.uint8) * 255, 5, cv2.INPAINT_TELEA)
        print("ENGINE=opencv_telea", flush=True)

    out_path = os.path.abspath(args.output)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    _, ext = os.path.splitext(out_path)
    ext = ext or ".png"
    tmp_out = out_path + ".part" + ext
    print("PROGRESS 95|Saving result…", flush=True)
    try:
        if not cv2.imwrite(tmp_out, out):
            raise RuntimeError(f"Failed to write output image: {tmp_out}")
        os.replace(tmp_out, out_path)
    finally:
        if os.path.exists(tmp_out):
            try:
                os.remove(tmp_out)
            except OSError:
                pass
    print("PROGRESS 100|Done", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
