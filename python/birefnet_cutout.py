"""Background removal cutout: BiRefNet ONNX (CUDA) / BiRefNet HF with IS-Net fallback."""
import argparse
import os
import numpy as np
from PIL import Image

TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
ISNET_ONNX = os.path.join(TOOLS_ROOT, "enhance_weights", "u2net_home", "models", "isnet-general-use", "isnet-general-use.onnx")
BIREFNET_ONNX = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "BiRefNet",
    "birefnet.onnx",
)


def run_birefnet_onnx(img: Image.Image) -> Image.Image | None:
    if not os.path.isfile(BIREFNET_ONNX):
        return None
    from _ort_cuda import get_ort
    ort = get_ort()

    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    sess = ort.InferenceSession(BIREFNET_ONNX, providers=providers)
    inp_meta = sess.get_inputs()[0]
    in_name = inp_meta.name
    shape = inp_meta.shape
    h = shape[2] if len(shape) >= 4 and isinstance(shape[2], int) and shape[2] > 0 else 1024
    w = shape[3] if len(shape) >= 4 and isinstance(shape[3], int) and shape[3] > 0 else 1024
    is_fp16 = "float16" in str(inp_meta.type).lower()

    resized = img.resize((w, h), Image.BILINEAR)
    arr = np.asarray(resized, dtype=np.float32) / 255.0
    mean = np.array([0.485, 0.456, 0.406], dtype=np.float32)
    std = np.array([0.229, 0.224, 0.225], dtype=np.float32)
    arr = (arr - mean) / std
    inp = np.transpose(arr, (2, 0, 1))[None, ...]
    if is_fp16:
        inp = inp.astype(np.float16)

    raw = sess.run(None, {in_name: inp})[-1][0, 0].astype(np.float32)
    # Apply sigmoid if logits exceed [0, 1]
    if raw.min() < -0.05 or raw.max() > 1.05:
        pred = 1.0 / (1.0 + np.exp(-np.clip(raw, -30.0, 30.0)))
    else:
        pred = raw
    mask = Image.fromarray((np.clip(pred, 0.0, 1.0) * 255.0).astype(np.uint8)).resize(img.size, Image.BILINEAR)
    out = img.convert("RGBA")
    out.putalpha(mask)
    print(f"ENGINE=birefnet_onnx ({sess.get_providers()[0]})", flush=True)
    return out


def run_birefnet_hf(img: Image.Image) -> Image.Image | None:
    model = None
    x = None
    try:
        import torch
        from torchvision import transforms
        from transformers import AutoModelForImageSegmentation

        model = AutoModelForImageSegmentation.from_pretrained(
            "ZhengPeng7/BiRefNet",
            trust_remote_code=True,
            local_files_only=True,
        ).to("cuda", dtype=torch.bfloat16).eval()

        tf = transforms.Compose([
            transforms.Resize((1024, 1024)),
            transforms.ToTensor(),
            transforms.Normalize([0.485, 0.456, 0.406], [0.229, 0.224, 0.225]),
        ])
        x = tf(img).unsqueeze(0).to("cuda", dtype=torch.bfloat16)
        with torch.inference_mode():
            preds = model(x)[-1].sigmoid().float().cpu()[0, 0].numpy()
        mask = Image.fromarray((np.clip(preds, 0, 1) * 255).astype(np.uint8)).resize(img.size, Image.BILINEAR)
        out = img.convert("RGBA")
        out.putalpha(mask)
        print("ENGINE=birefnet_cuda", flush=True)
        print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        return out
    except Exception:
        return None
    finally:
        try:
            import gc
            import torch
            del model
            del x
            gc.collect()
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
        except Exception:
            pass


def run_isnet_onnx(img: Image.Image) -> Image.Image:
    if not os.path.exists(ISNET_ONNX):
        raise FileNotFoundError(f"Neither local BiRefNet ({BIREFNET_ONNX}) nor {ISNET_ONNX} found")
    import onnxruntime as ort

    providers = [p for p in ("CUDAExecutionProvider", "CPUExecutionProvider") if p in ort.get_available_providers()]
    sess = ort.InferenceSession(ISNET_ONNX, providers=providers)
    in_name = sess.get_inputs()[0].name
    resized = img.resize((1024, 1024), Image.BILINEAR)
    arr = np.asarray(resized, dtype=np.float32) / 255.0
    arr = (arr - 0.5) / 1.0
    inp = np.transpose(arr, (2, 0, 1))[None, ...]
    pred = sess.run(None, {in_name: inp})[0][0, 0]
    lo, hi = float(pred.min()), float(pred.max())
    if hi > lo:
        pred = (pred - lo) / (hi - lo)
    mask = Image.fromarray((np.clip(pred, 0, 1) * 255).astype(np.uint8)).resize(img.size, Image.BILINEAR)
    out = img.convert("RGBA")
    out.putalpha(mask)
    print(f"ENGINE=isnet_onnx ({sess.get_providers()[0]})", flush=True)
    return out


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    args = ap.parse_args()

    print("PROGRESS 15|Removing background…", flush=True)
    img = Image.open(args.input).convert("RGB")
    out = run_birefnet_onnx(img) or run_birefnet_hf(img) or run_isnet_onnx(img)
    out_path = os.path.abspath(args.output)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    _, ext = os.path.splitext(out_path)
    ext = ext or ".png"
    tmp_out = out_path + ".part" + ext
    print("PROGRESS 95|Saving cutout…", flush=True)
    try:
        out.save(tmp_out, format="PNG")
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
