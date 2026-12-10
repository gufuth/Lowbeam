"""Studio voice restoration via local Resemble Enhance running directly inside .venv-audio on CUDA.
Uses on-disk model_repo/enhancer_stage2 weights, keeps video lossless (-c:v copy), and exits to 0 MB idle VRAM.
"""
import argparse
import os
import shutil
import subprocess
import sys
import tempfile
import types
from pathlib import Path

import pathlib
if os.name == "nt":
    pathlib.PosixPath = pathlib.WindowsPath

os.environ.setdefault("TORCH_FORCE_NO_WEIGHTS_ONLY_LOAD", "1")

# resemble_enhance.enhancer.train imports DeepSpeedConfig at module import time even for inference.
if "deepspeed" not in sys.modules:
    import importlib.abc
    import importlib.util

    class _DummyMod(types.ModuleType):
        __path__ = []
        def __getattr__(self, name):
            if name.startswith("__"):
                raise AttributeError(name)
            return object

    class _DeepSpeedStubFinder(importlib.abc.MetaPathFinder):
        def find_spec(self, fullname, path, target=None):
            if fullname == "deepspeed" or fullname.startswith("deepspeed."):
                return importlib.util.spec_from_loader(fullname, _DeepSpeedStubLoader(), is_package=True)
            return None

    class _DeepSpeedStubLoader(importlib.abc.Loader):
        def create_module(self, spec):
            return _DummyMod(spec.name)
        def exec_module(self, module):
            pass

    sys.meta_path.insert(0, _DeepSpeedStubFinder())

import numpy as np
import soundfile as sf
import torch
from resemble_enhance.enhancer.inference import denoise, enhance

TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
DEFAULT_RUN_DIR = os.path.join(
    TOOLS_ROOT, "resemble", "venv", "Lib", "site-packages", "resemble_enhance", "model_repo", "enhancer_stage2"
)
LOCAL_RUN_DIR = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components", "AudioModels", "resemble_enhancer_stage2")
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"

VIDEO_EXTS = {".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp"}


def _resolve_run_dir() -> Path:
    for candidate in (LOCAL_RUN_DIR, DEFAULT_RUN_DIR):
        if candidate and os.path.isdir(candidate):
            return Path(candidate)
    raise FileNotFoundError(f"Resemble Enhance model_repo not found at {LOCAL_RUN_DIR} or {DEFAULT_RUN_DIR}")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--denoise-only", action="store_true")
    ap.add_argument("--solver", default="midpoint")
    ap.add_argument("--nfe", type=int, default=32)
    ap.add_argument("--mix", type=float, default=1.0)
    ap.add_argument("--chain-mossformer", action="store_true")
    args = ap.parse_args()
    mix = max(0.0, min(1.0, float(args.mix)))

    inp = os.path.abspath(args.input)
    out_path = os.path.abspath(args.output)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input file missing: {inp}")

    run_dir = _resolve_run_dir()
    device = "cuda" if torch.cuda.is_available() else "cpu"
    ext = os.path.splitext(inp)[1].lower()
    is_video = ext in VIDEO_EXTS
    ffmpeg = FFMPEG if os.path.exists(FFMPEG) else "ffmpeg"

    with tempfile.TemporaryDirectory(prefix="lowbeam_resemble_") as tmp:
        wav_in = os.path.join(tmp, "in.wav")
        wav_out = os.path.join(tmp, "out.wav")

        print("PROGRESS 15", flush=True)
        extract_cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
        if args.start > 0:
            extract_cmd.extend(["-ss", f"{args.start:.3f}"])
        extract_cmd.extend(["-i", inp])
        if args.duration > 0:
            extract_cmd.extend(["-t", f"{args.duration:.3f}"])
        extract_cmd.extend(["-vn", "-ac", "1", "-ar", "44100", "-c:a", "pcm_f32le", wav_in])
        subprocess.run(extract_cmd, check=True)

        print("PROGRESS 30", flush=True)
        work_in = wav_in
        if args.chain_mossformer:
            mf_script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "mossformer_rescue.py")
            if os.path.isfile(mf_script):
                mf_wav = os.path.join(tmp, "mf.wav")
                subprocess.run([sys.executable, mf_script, "--input", wav_in, "--output", mf_wav], check=True)
                if os.path.isfile(mf_wav):
                    work_in = mf_wav

        audio_np, sr = sf.read(work_in, dtype="float32", always_2d=False)
        if audio_np.ndim > 1:
            audio_np = audio_np.mean(axis=1)
        dwav = torch.from_numpy(audio_np)

        with torch.inference_mode():
            if args.denoise_only:
                hwav, new_sr = denoise(dwav, sr, device=device, run_dir=run_dir)
            else:
                hwav, new_sr = enhance(
                    dwav,
                    sr,
                    device=device,
                    nfe=args.nfe,
                    solver=args.solver,
                    lambd=0.9,
                    tau=0.5,
                    run_dir=run_dir,
                )

        hwav_np = hwav.detach().cpu().numpy()
        if mix < 0.999:
            dry_np = audio_np
            if int(new_sr) != sr:
                dry_t = torch.from_numpy(dry_np)[None, None, :]
                dry_np = torch.nn.functional.interpolate(dry_t, size=len(hwav_np), mode="linear", align_corners=False)[0, 0].numpy()
            n = min(len(hwav_np), len(dry_np))
            hwav_np = (dry_np[:n] * (1.0 - mix)) + (hwav_np[:n] * mix)
        hwav_np = np.clip(hwav_np, -1.0, 1.0)
        sf.write(wav_out, hwav_np, int(new_sr), subtype="PCM_16")

        print(f"ENGINE=resemble_enhance ({device})", flush=True)
        if torch.cuda.is_available():
            print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
            torch.cuda.empty_cache()

        print("PROGRESS 85", flush=True)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        if is_video:
            tmp_out = out_path + ".part.mp4"
            mux = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
            if args.start > 0:
                mux.extend(["-ss", f"{args.start:.3f}"])
            mux.extend(["-i", inp])
            if args.duration > 0:
                mux.extend(["-t", f"{args.duration:.3f}"])
            mux.extend([
                "-i", wav_out,
                "-map", "0:v:0", "-map", "1:a:0",
                "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart",
                tmp_out,
            ])
            subprocess.run(mux, check=True)
            shutil.move(tmp_out, out_path)
        else:
            if out_path.lower().endswith(".wav"):
                shutil.copy2(wav_out, out_path)
            else:
                subprocess.run(
                    [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", wav_out, "-c:a", "aac", "-b:a", "192k", out_path],
                    check=True,
                )
        print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
