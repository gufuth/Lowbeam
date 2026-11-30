"""Background removal cutout: BiRefNet (MIT) with local IS-Net ONNX CUDA fallback."""
import argparse
import os
import sys
import numpy as np
from PIL import Image

TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
ISNET_ONNX = os.path.join(TOOLS_ROOT, "enhance_weights", "u2net_home", "models", "isnet-general-use", "isnet-general-use.onnx")


def run_birefnet_hf(img: Image.Image) -> Image.Image | None:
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
        print("ENGINE=birefnet", flush=True)
        print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        torch.cuda.empty_cache()
        return out
    except Exception:
        return None


def run_isnet_onnx(img: Image.Image) -> Image.Image:
    if not os.path.exists(ISNET_ONNX):
        raise FileNotFoundError(f"Neither local BiRefNet cache nor {ISNET_ONNX} found")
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

    img = Image.open(args.input).convert("RGB")
    out = run_birefnet_hf(img) or run_isnet_onnx(img)
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    out.save(args.output, format="PNG")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
