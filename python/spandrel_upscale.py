"""Offline live-action upscaling via Spandrel (RealPLKSR / SPAN / ESRGAN / SwinIR) with tiled CUDA BF16/FP16.
Supports single-image (--input/--output) or batch directory (--input-dir/--output-dir) for video frames.
"""
import argparse
import glob
import os
import cv2
import torch
from spandrel import ModelLoader


def upscale_tile(model, x: torch.Tensor, tile: int = 512, overlap: int = 32) -> torch.Tensor:
    _, _, h, w = x.shape
    scale = getattr(model, "scale", 2)
    if h <= tile and w <= tile:
        with torch.amp.autocast("cuda", dtype=torch.bfloat16):
            return model(x).float()

    stride = tile - overlap
    out = torch.zeros((1, 3, h * scale, w * scale), device=x.device, dtype=torch.float32)
    wt = torch.zeros_like(out)
    hs = list(range(0, max(1, h - tile), stride)) + [max(0, h - tile)]
    ws = list(range(0, max(1, w - tile), stride)) + [max(0, w - tile)]
    for y in sorted(set(hs)):
        for x0 in sorted(set(ws)):
            ye, xe = min(h, y + tile), min(w, x0 + tile)
            with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                p = model(x[:, :, y:ye, x0:xe]).float()
            out[:, :, y * scale : ye * scale, x0 * scale : xe * scale] += p
            wt[:, :, y * scale : ye * scale, x0 * scale : xe * scale] += 1.0
    return out / wt.clamp_min(1.0)


def process_one(loaded, device: torch.device, in_path: str, out_path: str, tile: int) -> None:
    bgr = cv2.imread(in_path, cv2.IMREAD_COLOR)
    if bgr is None:
        raise RuntimeError(f"Could not read image: {in_path}")
    img = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
    t = torch.from_numpy(img).permute(2, 0, 1).unsqueeze(0).to(device).float().div_(255.0)
    with torch.inference_mode():
        out = upscale_tile(loaded, t, tile=tile)
    out_np = (torch.clamp(out, 0, 1)[0].permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    cv2.imwrite(out_path, cv2.cvtColor(out_np, cv2.COLOR_RGB2BGR))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input")
    ap.add_argument("--output")
    ap.add_argument("--input-dir")
    ap.add_argument("--output-dir")
    ap.add_argument("--model", required=True)
    ap.add_argument("--tile", type=int, default=512)
    args = ap.parse_args()

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    loaded = ModelLoader(device=device).load_from_file(args.model)
    loaded.eval()
    print(f"ENGINE=spandrel_{device.type} ({os.path.basename(args.model)})", flush=True)

    if args.input_dir and args.output_dir:
        os.makedirs(args.output_dir, exist_ok=True)
        files = sorted(glob.glob(os.path.join(args.input_dir, "*.png")))
        for idx, f in enumerate(files):
            out_f = os.path.join(args.output_dir, os.path.basename(f))
            process_one(loaded, device, f, out_f, args.tile)
            if (idx + 1) % 5 == 0 or idx + 1 == len(files):
                pct = min(80, 35 + int(((idx + 1) / max(1, len(files))) * 45))
                print(f"PROGRESS {pct}", flush=True)
    elif args.input and args.output:
        process_one(loaded, device, args.input, args.output, args.tile)
    else:
        raise ValueError("Provide either --input/--output or --input-dir/--output-dir")

    if torch.cuda.is_available():
        print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        torch.cuda.empty_cache()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
