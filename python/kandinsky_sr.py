"""Local photo restoration and super-resolution via Kandinsky ImageSR 2.0 (Q8_0 GGUF).
Runs 100% locally on CUDA, preserves alpha transparency when present, writes PNG atomically,
and releases all GPU memory before exiting (0 MB idle VRAM).
"""
from __future__ import annotations

import argparse
import gc
import os
import signal
import sys
from pathlib import Path

from PIL import Image


def _default_model_dir() -> str:
    local_app = os.environ.get("LOCALAPPDATA", "")
    return os.path.join(local_app, "Lowbeam", "Components", "Models", "KandinskySR")


def _emit_progress(pct: int, detail: str) -> None:
    print(f"PROGRESS={pct}|{detail}", flush=True)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--scale", type=int, choices=(1, 2, 4), default=2)
    ap.add_argument("--creativity", type=int, choices=range(0, 9), default=2)
    ap.add_argument("--model-dir", default=_default_model_dir())
    args = ap.parse_args()

    try:
        signal.signal(signal.SIGTERM, lambda _sig, _frame: sys.exit(143))
    except (AttributeError, ValueError):
        pass

    model_dir = os.path.abspath(args.model_dir)
    gguf_path = os.path.join(model_dir, "Kandinsky-ImageSR-2.0-x1-Q8_0.gguf")
    if not os.path.isfile(gguf_path):
        print(f"Kandinsky ImageSR 2.0 weights not found at {gguf_path}", file=sys.stderr)
        return 2

    import torch
    from kandinsky_image_sr.quantization import load_quantized_pipeline

    if not torch.cuda.is_available():
        print("CUDA GPU is required for Kandinsky ImageSR 2.0.", file=sys.stderr)
        return 3

    pipe = None
    try:
        _emit_progress(15, "Loading Kandinsky ImageSR 2.0 (Q8_0)…")
        img = Image.open(args.input)
        has_alpha = img.mode in ("RGBA", "LA") or (img.mode == "P" and "transparency" in img.info)
        alpha = img.convert("RGBA").getchannel("A") if has_alpha else None
        rgb_img = img.convert("RGB")

        pipe = load_quantized_pipeline(model_dir, Path(gguf_path), device="cuda")

        _emit_progress(45, f"Running {args.scale}× AI rescue (Creativity {args.creativity})…")
        with torch.inference_mode():
            out_img = pipe(
                rgb_img,
                upscale_factor=args.scale,
                creativity=args.creativity,
                overlap=0.25,
            ).images[0]

        if alpha is not None:
            resized_alpha = alpha.resize(out_img.size, Image.Resampling.LANCZOS)
            out_img = out_img.convert("RGBA")
            out_img.putalpha(resized_alpha)

        _emit_progress(90, "Saving restored PNG…")
        out_abs = os.path.abspath(args.output)
        os.makedirs(os.path.dirname(out_abs), exist_ok=True)
        tmp_out = f"{out_abs}.tmp.png"
        out_img.save(tmp_out, format="PNG")
        os.replace(tmp_out, out_abs)
        _emit_progress(100, "Done")
        return 0
    finally:
        if pipe is not None:
            del pipe
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
