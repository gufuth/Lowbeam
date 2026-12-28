"""Plain-English Local Photo Editor for Lowbeam Pictures Mode via OmniGen-v1 (MIT).

Runs 100% locally in .venv-vision using `diffusers.OmniGenPipeline` (`Shitao/OmniGen-v1-diffusers`)
in bfloat16 with sequential/model CPU offload so peak VRAM stays safely inside 12 GB and drops to
0 MB idle immediately on exit.
"""
from __future__ import annotations

import argparse
import gc
import os
import re
import shutil

import torch
from PIL import Image, ImageOps

DEFAULT_MODEL_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "OmniGen",
)


def main() -> int:
    ap = argparse.ArgumentParser(description="Plain-English local photo editor (OmniGen-v1).")
    ap.add_argument("--input", default="")
    ap.add_argument("--output", default="")
    ap.add_argument("--prompt", default="")
    ap.add_argument("--steps", type=int, default=28)
    ap.add_argument("--img-guidance", type=float, default=1.6, help="Higher hugs the original photo tighter (1.2..2.4)")
    ap.add_argument("--guidance", type=float, default=2.5)
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--model-dir", default=DEFAULT_MODEL_DIR)
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()

    from diffusers import OmniGenPipeline

    if args.self_test:
        assert OmniGenPipeline is not None and os.path.isdir(args.model_dir)
        print(f"OMNIGEN_SELF_TEST_OK cuda={torch.cuda.is_available()}", flush=True)
        return 0

    inp = os.path.abspath(args.input)
    out_path = os.path.abspath(args.output)
    user_prompt = (args.prompt or "").strip()
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input image not found: {inp}")
    if not user_prompt:
        raise ValueError("Type what you want to change (for example: remove harsh glare, warm sunset lighting).")
    if not os.path.isdir(args.model_dir):
        raise FileNotFoundError(f"OmniGen model folder missing: {args.model_dir}")

    # Sanitize any raw <|image_N|> tokens from user prompt before wrapping so processor never asserts.
    clean_prompt = re.sub(r"<img>\s*<\|image_\d+\|>\s*</img>", "", user_prompt)
    clean_prompt = re.sub(r"<\|image_\d+\|>", "", clean_prompt).strip()
    if not clean_prompt:
        raise ValueError("Type what you want to change (for example: remove harsh glare, warm sunset lighting).")
    full_prompt = f"{clean_prompt} in <img><|image_1|></img>"

    device = "cuda" if torch.cuda.is_available() else "cpu"
    dtype = torch.bfloat16 if device == "cuda" else torch.float32
    if device == "cuda":
        torch.cuda.reset_peak_memory_stats()

    raw_img = ImageOps.exif_transpose(Image.open(inp))
    if raw_img.mode in ("RGBA", "LA") or (raw_img.mode == "P" and "transparency" in raw_img.info):
        rgba = raw_img.convert("RGBA")
        bg = Image.new("RGBA", rgba.size, (255, 255, 255, 255))
        src = Image.alpha_composite(bg, rgba).convert("RGB")
    else:
        src = raw_img.convert("RGB")

    print("PROGRESS 12|Loading OmniGen local photo editor…", flush=True)
    pipe = OmniGenPipeline.from_pretrained(
        args.model_dir,
        dtype=dtype,
        local_files_only=True,
    )
    if device == "cuda":
        total_vram_gb = torch.cuda.get_device_properties(0).total_memory / (1024 ** 3)
        if total_vram_gb < 10.5:
            pipe.enable_sequential_cpu_offload()
        else:
            pipe.enable_model_cpu_offload()
    else:
        pipe = pipe.to("cpu")

    try:
        steps = max(12, min(50, int(args.steps)))
        gen = torch.Generator(device="cpu").manual_seed(int(args.seed))

        def _cb(_pipe, step_idx, _timestep, cb_kwargs):
            pct = 22 + int(((step_idx + 1) / steps) * 72)
            print(f"PROGRESS {pct}|Editing photo (step {step_idx + 1}/{steps})…", flush=True)
            return cb_kwargs

        print("PROGRESS 20|Applying your edit on GPU…", flush=True)
        with torch.inference_mode():
            res = pipe(
                prompt=full_prompt,
                input_images=[src],
                max_input_image_size=1024,
                num_inference_steps=steps,
                guidance_scale=float(args.guidance),
                img_guidance_scale=float(args.img_guidance),
                use_input_image_size_as_output=True,
                generator=gen,
                callback_on_step_end=_cb,
            )
            edited = res.images[0]

        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        tmp_out = out_path + ".part.png"
        try:
            edited.save(tmp_out, format="PNG")
            shutil.move(tmp_out, out_path)
        finally:
            if os.path.isfile(tmp_out):
                try:
                    os.remove(tmp_out)
                except OSError:
                    pass
        peak_mb = int(torch.cuda.max_memory_allocated() / (1024 * 1024)) if device == "cuda" else 0
        print(f"PEAK_VRAM_MB={peak_mb}", flush=True)
        print("PROGRESS 100|Done", flush=True)
        return 0
    finally:
        del pipe
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
