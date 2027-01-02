"""Self-contained DDColor wrapper for Lowbeam still-frame colorization."""
from __future__ import annotations

import argparse
import gc
import os
import sys
import types

import cv2
import torch

LOCAL_COMP = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components")
LEGACY_TOOLS = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
DDCOLOR_REPO = os.path.join(LOCAL_COMP, "DDColor") if os.path.isdir(os.path.join(LOCAL_COMP, "DDColor", "ddcolor")) else os.path.join(LEGACY_TOOLS, "DDColor")
WEIGHTS_PATH = os.path.join(LOCAL_COMP, "Models", "EnhanceWeights", "ddcolor_modelscope.bin") if os.path.isfile(os.path.join(LOCAL_COMP, "Models", "EnhanceWeights", "ddcolor_modelscope.bin")) else os.path.join(LEGACY_TOOLS, "enhance_weights", "ddcolor_modelscope.bin")


def _shim_torchvision() -> None:
    try:
        import torchvision.transforms.functional_tensor  # noqa: F401
    except Exception:
        import torchvision.transforms.functional as tf_func
        mod = types.ModuleType("torchvision.transforms.functional_tensor")
        mod.rgb_to_grayscale = tf_func.rgb_to_grayscale
        sys.modules["torchvision.transforms.functional_tensor"] = mod


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--input_size", type=int, default=512)
    args = ap.parse_args()

    _shim_torchvision()
    sys.path.insert(0, DDCOLOR_REPO)
    from ddcolor import ColorizationPipeline, DDColor, build_ddcolor_model

    dev = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = None
    try:
        print("PROGRESS 15|Loading DDColor…", flush=True)
        model = build_ddcolor_model(DDColor, model_path=WEIGHTS_PATH, input_size=args.input_size, model_size="large", device=dev)
        img = cv2.imread(args.input)
        if img is None:
            raise RuntimeError(f"Could not read input image: {args.input}")
        print("PROGRESS 50|Colorizing photo…", flush=True)
        out = ColorizationPipeline(model, input_size=args.input_size, device=dev).process(img)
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
