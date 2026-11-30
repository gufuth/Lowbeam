"""Offline live-action upscaling via Spandrel (RealPLKSR / SPAN / ESRGAN / SwinIR) with tiled CUDA BF16/FP16."""
import argparse
import os
import sys
import cv2
import numpy as np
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


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--tile", type=int, default=512)
    args = ap.parse_args()

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    loaded = ModelLoader(device=device).load_from_file(args.model)
    loaded.eval()

    img = cv2.cvtColor(cv2.imread(args.input), cv2.COLOR_BGR2RGB)
    t = torch.from_numpy(img).permute(2, 0, 1).unsqueeze(0).to(device).float().div_(255.0)
    with torch.inference_mode():
        out = upscale_tile(loaded, t, tile=args.tile)
    out_np = (torch.clamp(out, 0, 1)[0].permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    cv2.imwrite(args.output, cv2.cvtColor(out_np, cv2.COLOR_RGB2BGR))
    if torch.cuda.is_available():
        print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        torch.cuda.empty_cache()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
