"""Muffled / narrowband speech bandwidth rescue (16 kHz -> 48 kHz) via LavaSR v2.
Uses 20s overlap-add chunking, cutoff=None (input_sr // 2 = 8 kHz FastLRMerge) to keep
original vocal formants intact while restoring crisp high-frequency speech harmonics,
lossless -c:v copy muxing for video inputs, and 0 MB idle VRAM on exit.
"""
from __future__ import annotations

import argparse
import gc
import os
import shutil
import subprocess
import tempfile
import time

import numpy as np
import soundfile as sf
import torch

FFMPEG_DEFAULT = r"C:\ffmpeg\bin\ffmpeg.exe"
VIDEO_EXTS = {
    ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".mpg", ".mpeg",
    ".ts", ".m2ts", ".3gp", ".mts", ".vob", ".ogv", ".mxf", ".3g2", ".asf", ".wtv",
}


def resolve_model_dir() -> str:
    local_dir = os.path.join(
        os.environ.get("LOCALAPPDATA", ""),
        "Lowbeam",
        "Components",
        "AudioModels",
        "LavaSR",
    )
    v2_weights = os.path.join(local_dir, "enhancer_v2", "pytorch_model.bin")
    den_weights = os.path.join(local_dir, "denoiser", "denoiser.bin")
    if os.path.isfile(v2_weights) and os.path.isfile(den_weights):
        return local_dir
    os.makedirs(local_dir, exist_ok=True)
    from huggingface_hub import snapshot_download

    snapshot_download("YatharthS/LavaSR", local_dir=local_dir)
    return local_dir


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--no-denoise", action="store_true")
    ap.add_argument("--ffmpeg", default=None)
    args = ap.parse_args()

    inp = os.path.abspath(args.input)
    out_path = os.path.abspath(args.output)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input file missing: {inp}")

    ffmpeg = args.ffmpeg or (FFMPEG_DEFAULT if os.path.isfile(FFMPEG_DEFAULT) else "ffmpeg")
    is_video = os.path.splitext(inp)[1].lower() in VIDEO_EXTS
    device_str = "cuda" if torch.cuda.is_available() else "cpu"

    with tempfile.TemporaryDirectory(prefix="lowbeam_lavasr_") as tmp:
        wav_in = os.path.join(tmp, "in16.wav")
        wav_out = os.path.join(tmp, "out48.wav")

        print("PROGRESS=10|Extracting speech audio…", flush=True)
        cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
        if args.start > 0:
            cmd.extend(["-ss", f"{args.start:.3f}"])
        cmd.extend(["-i", inp])
        if args.duration > 0:
            cmd.extend(["-t", f"{args.duration:.3f}"])
        cmd.extend(["-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav_in])
        subprocess.run(cmd, check=True)

        audio_np, in_sr = sf.read(wav_in, dtype="float32", always_2d=False)
        if audio_np.ndim > 1:
            audio_np = audio_np.mean(axis=1)
        if len(audio_np) < 160:
            raise RuntimeError("Audio track is empty or too short.")

        print("PROGRESS=20|Loading LavaSR v2…", flush=True)
        model = None
        t0 = time.perf_counter()
        try:
            from LavaSR.enhancer.linkwitz_merge import FastLRMerge
            from LavaSR.model import LavaEnhance2

            model_dir = resolve_model_dir()
            model = LavaEnhance2(model_path=model_dir, device=device_str)
            # cutoff=None -> input_sr // 2 (8 kHz) keeps original voice formants intact.
            model.bwe_model.lr_refiner = FastLRMerge(
                device=device_str,
                cutoff=in_sr // 2,
                transition_bins=1024,
            )
            print(f"ENGINE=lavasr_v2 ({device_str})", flush=True)

            out_sr = 48000
            ratio = out_sr // in_sr  # 3
            chunk_sec = 20.0
            overlap_sec = 0.5
            chunk_in = int(chunk_sec * in_sr)
            overlap_in = int(overlap_sec * in_sr)
            step_in = max(1, chunk_in - overlap_in)
            total_in = len(audio_np)
            total_out = total_in * ratio

            if total_in <= chunk_in:
                wav_t = torch.from_numpy(audio_np).unsqueeze(0).to(device_str)
                with torch.inference_mode():
                    enh = model.enhance(wav_t, enhance=True, denoise=(not args.no_denoise), batch=False)
                out_np = enh.detach().float().cpu().numpy().reshape(-1)
                if len(out_np) > total_out:
                    out_np = out_np[:total_out]
                out_np = np.clip(out_np, -1.0, 1.0)
                sf.write(wav_out, out_np, out_sr, subtype="PCM_16")
                print("PROGRESS=82|LavaSR v2 finished", flush=True)
            else:
                starts = list(range(0, max(1, total_in - overlap_in), step_in))
                if starts[-1] + chunk_in < total_in:
                    nxt = max(0, total_in - chunk_in)
                    if nxt > starts[-1]:
                        starts.append(nxt)

                out_acc = np.zeros(total_out, dtype=np.float32)
                wt_acc = np.zeros(total_out, dtype=np.float32)
                overlap_out = overlap_in * ratio

                for idx, s_in in enumerate(starts):
                    e_in = min(total_in, s_in + chunk_in)
                    seg = audio_np[s_in:e_in]
                    wav_t = torch.from_numpy(seg).unsqueeze(0).to(device_str)
                    with torch.inference_mode():
                        enh = model.enhance(wav_t, enhance=True, denoise=(not args.no_denoise), batch=False)
                    seg_out = enh.detach().float().cpu().numpy().reshape(-1)

                    s_out = s_in * ratio
                    expected_n = min(total_out - s_out, (e_in - s_in) * ratio)
                    n = min(len(seg_out), expected_n)
                    if n <= 0:
                        continue
                    w = np.ones(n, dtype=np.float32)
                    if idx > 0:
                        ov_in = min(overlap_out, n // 3)
                        if ov_in > 0:
                            w[:ov_in] *= np.linspace(0.0, 1.0, ov_in, dtype=np.float32)
                    if idx < len(starts) - 1:
                        ov_out = min(overlap_out, n // 3)
                        if ov_out > 0:
                            w[-ov_out:] *= np.linspace(1.0, 0.0, ov_out, dtype=np.float32)

                    out_acc[s_out : s_out + n] += seg_out[:n] * w
                    wt_acc[s_out : s_out + n] += w
                    pct = min(82, 22 + int(((idx + 1) / len(starts)) * 60))
                    print(f"PROGRESS={pct}|LavaSR chunk {idx + 1}/{len(starts)}", flush=True)

                mask = wt_acc > 1e-6
                merged = np.zeros(total_out, dtype=np.float32)
                merged[mask] = np.clip(out_acc[mask] / wt_acc[mask], -1.0, 1.0)
                sf.write(wav_out, merged, out_sr, subtype="PCM_16")

            print(f"ELAPSED_SEC={time.perf_counter() - t0:.2f}", flush=True)
        finally:
            if model is not None:
                del model
            gc.collect()
            if torch.cuda.is_available():
                print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
                torch.cuda.empty_cache()

        print("PROGRESS=88|Saving 48 kHz copy…", flush=True)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        if is_video:
            tmp_out = out_path + ".part.mp4"
            try:
                exact_trim = args.start > 0.001
                copied_ok = False
                if not exact_trim:
                    mux = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
                    if args.duration > 0:
                        mux.extend(["-t", f"{args.duration:.3f}"])
                    mux.extend([
                        "-i", inp, "-i", wav_out,
                        "-map", "0:v:0", "-map", "1:a:0",
                        "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
                        "-avoid_negative_ts", "make_zero", "-shortest", "-movflags", "+faststart",
                        tmp_out,
                    ])
                    res_copy = subprocess.run(mux, capture_output=True)
                    copied_ok = res_copy.returncode == 0 and os.path.exists(tmp_out) and os.path.getsize(tmp_out) > 4096
                    if not copied_ok and os.path.exists(tmp_out):
                        try:
                            os.remove(tmp_out)
                        except OSError:
                            pass
                if not copied_ok:
                    # Fallback for non-MP4 codecs (WMV/AVI/VP8/ProRes) or sample-accurate start trims.
                    base_mux = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
                    if args.start > 0.001:
                        base_mux.extend(["-ss", f"{args.start:.3f}"])
                    if args.duration > 0:
                        base_mux.extend(["-t", f"{args.duration:.3f}"])
                    base_mux.extend([
                        "-i", inp, "-i", wav_out,
                        "-map", "0:v:0", "-map", "1:a:0",
                        "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                    ])
                    nvenc_mux = base_mux + [
                        "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "17", "-pix_fmt", "yuv420p",
                        "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
                        tmp_out,
                    ]
                    res = subprocess.run(nvenc_mux, capture_output=True)
                    if res.returncode != 0:
                        if os.path.exists(tmp_out):
                            try:
                                os.remove(tmp_out)
                            except OSError:
                                pass
                        cpu_mux = base_mux + [
                            "-c:v", "libx264", "-crf", "16", "-preset", "fast", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart",
                            tmp_out,
                        ]
                        subprocess.run(cpu_mux, check=True)
                shutil.move(tmp_out, out_path)
            finally:
                if os.path.exists(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
        elif out_path.lower().endswith(".wav"):
            shutil.copy2(wav_out, out_path)
        else:
            tmp_out = out_path + ".part.m4a"
            try:
                subprocess.run(
                    [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", wav_out, "-c:a", "aac", "-b:a", "192k", tmp_out],
                    check=True,
                )
                shutil.move(tmp_out, out_path)
            finally:
                if os.path.exists(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass

        print("PROGRESS=100|Done", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
