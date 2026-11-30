"""Magic Eraser inpainting: LaMa ONNX (CUDA) with OpenCV Telea fallback."""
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


def run_lama_onnx(img_bgr: np.ndarray, mask_u8: np.ndarray) -> np.ndarray | None:
    if not os.path.exists(LAMA_ONNX):
        return None
    import onnxruntime as ort

    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    sess = ort.InferenceSession(LAMA_ONNX, providers=providers)
    h, w = img_bgr.shape[:2]
    pad_h = (8 - h % 8) % 8
    pad_w = (8 - w % 8) % 8
    rgb = cv2.cvtColor(img_bgr, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
    m = (mask_u8 > 127).astype(np.float32)
    if pad_h or pad_w:
        rgb = np.pad(rgb, ((0, pad_h), (0, pad_w), (0, 0)), mode="reflect")
        m = np.pad(m, ((0, pad_h), (0, pad_w)), mode="constant")
    img_t = np.transpose(rgb, (2, 0, 1))[None, ...]
    mask_t = m[None, None, ...]
    out = sess.run(None, {"image": img_t, "mask": mask_t})[0][0]
    out = np.transpose(out, (1, 2, 0))[:h, :w]
    out_bgr = cv2.cvtColor(np.clip(out * 255.0, 0, 255).astype(np.uint8), cv2.COLOR_RGB2BGR)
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

    out = run_lama_onnx(img, mask)
    if out is None:
        out = cv2.inpaint(img, (mask > 127).astype(np.uint8) * 255, 5, cv2.INPAINT_TELEA)
        print("ENGINE=opencv_telea", flush=True)

    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    cv2.imwrite(args.output, out)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
