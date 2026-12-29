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

        print("PROGRESS 20", flush=True)
        dry_orig_np, dry_orig_sr = sf.read(wav_in, dtype="float32", always_2d=False)
        if dry_orig_np.ndim > 1:
            dry_orig_np = dry_orig_np.mean(axis=1)

        work_in = wav_in
        if args.chain_mossformer:
            mf_script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "mossformer_rescue.py")
            if os.path.isfile(mf_script):
                mf_wav = os.path.join(tmp, "mf.wav")
                mf_proc = subprocess.Popen(
                    [sys.executable, mf_script, "--input", wav_in, "--output", mf_wav],
                    stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT,
                    text=True,
                    errors="replace",
                )
                mf_tail: list[str] = []
                try:
                    assert mf_proc.stdout is not None
                    for mf_line in mf_proc.stdout:
                        mf_line = mf_line.strip()
                        if mf_line:
                            mf_tail.append(mf_line)
                            if len(mf_tail) > 40:
                                del mf_tail[:20]
                        if mf_line.startswith("PROGRESS "):
                            try:
                                sub_pct = float(mf_line.split()[1].split("|")[0])
                                mapped = 20 + int(round((sub_pct / 100.0) * 25.0))
                                print(f"PROGRESS {mapped}", flush=True)
                            except (ValueError, IndexError):
                                pass
                    if mf_proc.wait() != 0:
                        raise RuntimeError(f"MossFormer2 pre-clean failed: {' | '.join(mf_tail[-6:])}")
                finally:
                    if mf_proc.poll() is None:
                        try:
                            mf_proc.kill()
                        except OSError:
                            pass
                if os.path.isfile(mf_wav):
                    work_in = mf_wav

        print("PROGRESS 45", flush=True)
        audio_np, sr = sf.read(work_in, dtype="float32", always_2d=False)
        if audio_np.ndim > 1:
            audio_np = audio_np.mean(axis=1)

        # Chunked 30s inference with 0.5s crossfade overlap-add so long files never OOM CUDA VRAM.
        chunk_sec = 30.0
        overlap_sec = 0.5
        chunk_len = int(chunk_sec * sr)
        overlap_len = int(overlap_sec * sr)
        step_len = max(1, chunk_len - overlap_len)
        total_len = len(audio_np)

        def _run_chunk(chunk_arr: np.ndarray) -> tuple[np.ndarray, int]:
            dwav = torch.from_numpy(chunk_arr)
            with torch.inference_mode():
                if args.denoise_only:
                    hwav, out_sr = denoise(dwav, sr, device=device, run_dir=run_dir)
                else:
                    hwav, out_sr = enhance(
                        dwav,
                        sr,
                        device=device,
                        nfe=args.nfe,
                        solver=args.solver,
                        lambd=0.9,
                        tau=0.5,
                        run_dir=run_dir,
                    )
            return hwav.detach().cpu().numpy(), int(out_sr)

        if total_len <= chunk_len + overlap_len:
            hwav_np, new_sr = _run_chunk(audio_np)
        else:
            starts = [0]
            while starts[-1] + chunk_len < total_len:
                nxt = starts[-1] + step_len
                if nxt + chunk_len >= total_len:
                    if total_len - nxt < max(overlap_len * 2, sr):
                        final_s = max(starts[-1] + 1, total_len - chunk_len)
                        if final_s > starts[-1]:
                            starts.append(final_s)
                    else:
                        starts.append(nxt)
                    break
                starts.append(nxt)
            new_sr = sr
            out_acc = None
            wt_acc = None
            for idx, s_idx in enumerate(starts):
                e_idx = min(total_len, s_idx + chunk_len)
                seg_out, seg_sr = _run_chunk(audio_np[s_idx:e_idx])
                if out_acc is None:
                    new_sr = seg_sr
                    scale = float(new_sr) / float(sr)
                    est_total = int(round(total_len * scale)) + seg_sr
                    out_acc = np.zeros(est_total, dtype=np.float32)
                    wt_acc = np.zeros(est_total, dtype=np.float32)
                scale = float(new_sr) / float(sr)
                out_s = int(round(s_idx * scale))
                out_e = out_s + len(seg_out)
                if out_e > len(out_acc):
                    pad = out_e - len(out_acc)
                    out_acc = np.pad(out_acc, (0, pad))
                    wt_acc = np.pad(wt_acc, (0, pad))
                w = np.ones(len(seg_out), dtype=np.float32)
                if idx > 0:
                    prev_end = min(total_len, starts[idx - 1] + chunk_len)
                    ov_in = min(int(round(max(0, prev_end - s_idx) * scale)), len(seg_out) // 3)
                    if ov_in > 0:
                        w[:ov_in] *= np.linspace(0.0, 1.0, ov_in, dtype=np.float32)
                if idx < len(starts) - 1:
                    ov_out = min(int(round(max(0, e_idx - starts[idx + 1]) * scale)), len(seg_out) // 3)
                    if ov_out > 0:
                        w[-ov_out:] *= np.linspace(1.0, 0.0, ov_out, dtype=np.float32)
                out_acc[out_s:out_e] += seg_out * w
                wt_acc[out_s:out_e] += w
                pct = min(82, 46 + int(((idx + 1) / len(starts)) * 36))
                print(f"PROGRESS {pct}", flush=True)
            target_out_len = int(round(total_len * (float(new_sr) / float(sr))))
            mask = wt_acc[:target_out_len] > 1e-6
            hwav_np = np.zeros(target_out_len, dtype=np.float32)
            hwav_np[mask] = out_acc[:target_out_len][mask] / wt_acc[:target_out_len][mask]

        if mix < 0.999:
            dry_np = dry_orig_np
            if int(new_sr) != dry_orig_sr:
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
            in_ext = os.path.splitext(inp)[1].lower()
            can_stream_copy = in_ext in (".mp4", ".mov", ".m4v") and args.start <= 0
            try:
                def _build_mux(reencode_video: bool) -> list[str]:
                    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
                    if args.start > 0:
                        cmd.extend(["-ss", f"{args.start:.3f}"])
                    if args.duration > 0:
                        cmd.extend(["-t", f"{args.duration:.3f}"])
                    cmd.extend(["-i", inp, "-i", wav_out, "-map", "0:v:0", "-map", "1:a:0"])
                    if reencode_video:
                        cmd.extend([
                            "-c:v", "libx264", "-crf", "18", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
                            tmp_out,
                        ])
                    else:
                        cmd.extend([
                            "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-shortest",
                            "-avoid_negative_ts", "make_zero", "-movflags", "+faststart",
                            tmp_out,
                        ])
                    return cmd

                try:
                    subprocess.run(_build_mux(reencode_video=not can_stream_copy), check=True)
                except subprocess.CalledProcessError:
                    if can_stream_copy:
                        subprocess.run(_build_mux(reencode_video=True), check=True)
                    else:
                        raise
                shutil.move(tmp_out, out_path)
            finally:
                if os.path.exists(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
        else:
            if out_path.lower().endswith(".wav"):
                tmp_wav = out_path + ".part.wav"
                try:
                    shutil.copy2(wav_out, tmp_wav)
                    shutil.move(tmp_wav, out_path)
                finally:
                    if os.path.exists(tmp_wav):
                        try:
                            os.remove(tmp_wav)
                        except OSError:
                            pass
            else:
                tmp_aud = out_path + ".part.m4a"
                try:
                    subprocess.run(
                        [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", wav_out, "-c:a", "aac", "-b:a", "192k", tmp_aud],
                        check=True,
                    )
                    shutil.move(tmp_aud, out_path)
                finally:
                    if os.path.exists(tmp_aud):
                        try:
                            os.remove(tmp_aud)
                        except OSError:
                            pass
        print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
