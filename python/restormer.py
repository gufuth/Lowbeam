"""Self-contained Restormer wrapper for Lowbeam (Real_Denoising / Motion_Deblurring)."""
from __future__ import annotations

import argparse
import gc
import os
from runpy import run_path

import cv2
import numpy as np
import torch
import torch.nn.functional as F

LOCAL_COMP = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components")
LEGACY_TOOLS = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
RESTORMER_REPO = os.path.join(LOCAL_COMP, "Restormer") if os.path.isfile(os.path.join(LOCAL_COMP, "Restormer", "basicsr", "models", "archs", "restormer_arch.py")) else os.path.join(LEGACY_TOOLS, "Restormer")
WEIGHTS_DIR = os.path.join(LOCAL_COMP, "Models", "EnhanceWeights") if os.path.isdir(os.path.join(LOCAL_COMP, "Models", "EnhanceWeights")) else os.path.join(LEGACY_TOOLS, "enhance_weights")
TASKS = {
    "Real_Denoising": ("real_denoising.pth", "BiasFree"),
    "Motion_Deblurring": ("motion_deblurring.pth", "WithBias"),
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--task", default="Real_Denoising", choices=list(TASKS))
    ap.add_argument("--tile", type=int, default=512)
    ap.add_argument("--tile_overlap", type=int, default=32)
    args = ap.parse_args()

    wfile, ln = TASKS[args.task]
    arch = run_path(os.path.join(RESTORMER_REPO, "basicsr", "models", "archs", "restormer_arch.py"))
    params = dict(
        inp_channels=3, out_channels=3, dim=48, num_blocks=[4, 6, 6, 8],
        num_refinement_blocks=4, heads=[1, 2, 4, 8], ffn_expansion_factor=2.66,
        bias=False, LayerNorm_type=ln, dual_pixel_task=False,
    )
    dev = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = None
    try:
        print("PROGRESS 15|Loading Restormer…", flush=True)
        model = arch["Restormer"](**params).to(dev)
        ck = torch.load(os.path.join(WEIGHTS_DIR, wfile), map_location=dev, weights_only=True)
        model.load_state_dict(ck["params"])
        model.eval()

        bgr = cv2.imread(args.input)
        if bgr is None:
            raise RuntimeError(f"Could not read input image: {args.input}")
        img = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        x = torch.from_numpy(img).float().div(255.0).permute(2, 0, 1).unsqueeze(0).to(dev)
        h, w = x.shape[2:]

        def run(t: torch.Tensor) -> torch.Tensor:
            hh, ww = t.shape[2:]
            ph, pw = (8 - hh % 8) % 8, (8 - ww % 8) % 8
            t = F.pad(t, (0, pw, 0, ph), "reflect")
            return model(t)[:, :, :hh, :ww]

        print("PROGRESS 35|Restoring image…", flush=True)
        with torch.inference_mode():
            ts, ov = args.tile, args.tile_overlap
            if ts is None or ts <= 0 or (h <= ts and w <= ts):
                out = run(x)
            else:
                stride = ts - ov
                acc = torch.zeros_like(x)
                wt = torch.zeros_like(x)
                hs = list(range(0, h - ts, stride)) + [max(h - ts, 0)]
                ws = list(range(0, w - ts, stride)) + [max(w - ts, 0)]
                for i in hs:
                    for j in ws:
                        patch = x[..., i : i + ts, j : j + ts]
                        acc[..., i : i + ts, j : j + ts].add_(run(patch))
                        wt[..., i : i + ts, j : j + ts].add_(1)
                out = acc.div_(wt)

        out_np = torch.clamp(out, 0, 1)[0].permute(1, 2, 0).cpu().numpy()
        out_path = os.path.abspath(args.output)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        _, ext = os.path.splitext(out_path)
        ext = ext or ".png"
        tmp_out = out_path + ".part" + ext
        print("PROGRESS 95|Saving result…", flush=True)
        try:
            if not cv2.imwrite(tmp_out, cv2.cvtColor((out_np * 255.0).round().astype(np.uint8), cv2.COLOR_RGB2BGR)):
                raise RuntimeError(f"Failed to write output image: {tmp_out}")
            os.replace(tmp_out, out_path)
        finally:
            if os.path.exists(tmp_out):
                try:
                    os.remove(tmp_out)
                except OSError:
                    pass
        if torch.cuda.is_available():
            print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / 2**20:.0f}", flush=True)
        print("PROGRESS 100|Done", flush=True)
        return 0
    finally:
        if model is not None:
            del model
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
