"""Archival / de-reverb voice rescue via ClearerVoice-Studio MossFormer2_SE_48K on CUDA.
Handles audio or video inputs (lossless -c:v copy mux for video) and exits cleanly to 0 MB idle VRAM.
"""
import argparse
import gc
import os
import shutil
import subprocess
import tempfile
import numpy as np
import soundfile as sf
import torch
from clearvoice import ClearVoice

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
VIDEO_EXTS = {
    ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp",
    ".mts", ".vob", ".ogv", ".mxf", ".3g2", ".asf", ".wtv",
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    args = ap.parse_args()

    inp = os.path.abspath(args.input)
    out_path = os.path.abspath(args.output)
    if not os.path.isfile(inp):
        raise FileNotFoundError(f"Input file missing: {inp}")

    ffmpeg = FFMPEG if os.path.exists(FFMPEG) else "ffmpeg"
    is_video = os.path.splitext(inp)[1].lower() in VIDEO_EXTS

    with tempfile.TemporaryDirectory(prefix="lowbeam_moss_") as tmp:
        wav_in = os.path.join(tmp, "in48.wav")
        wav_out = os.path.join(tmp, "out48.wav")

        print("PROGRESS 15", flush=True)
        cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
        if args.start > 0:
            cmd.extend(["-ss", f"{args.start:.3f}"])
        cmd.extend(["-i", inp])
        if args.duration > 0:
            cmd.extend(["-t", f"{args.duration:.3f}"])
        cmd.extend(["-vn", "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", wav_in])
        subprocess.run(cmd, check=True)

        print("PROGRESS 20", flush=True)
        audio_np, sr = sf.read(wav_in, dtype="float32", always_2d=False)
        if audio_np.ndim > 1:
            audio_np = audio_np.mean(axis=1)

        cv_root = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components", "AudioModels", "ClearVoice")
        os.makedirs(cv_root, exist_ok=True)
        orig_cwd = os.getcwd()
        cv = None
        try:
            os.chdir(cv_root)
            cv = ClearVoice(task="speech_enhancement", model_names=["MossFormer2_SE_48K"])
            print("ENGINE=mossformer2", flush=True)

            chunk_sec = 30.0
            overlap_sec = 0.5
            chunk_len = int(chunk_sec * sr)
            overlap_len = int(overlap_sec * sr)
            step_len = max(1, chunk_len - overlap_len)
            total_len = len(audio_np)

            if total_len <= chunk_len:
                enhanced = cv(input_path=wav_in, online_write=False)
                cv.write(enhanced, output_path=wav_out)
            else:
                starts = list(range(0, max(1, total_len - overlap_len), step_len))
                if starts[-1] + chunk_len < total_len:
                    nxt = max(0, total_len - chunk_len)
                    if nxt > starts[-1]:
                        starts.append(nxt)
                out_acc = np.zeros(total_len, dtype=np.float32)
                wt_acc = np.zeros(total_len, dtype=np.float32)
                for idx, s_idx in enumerate(starts):
                    e_idx = min(total_len, s_idx + chunk_len)
                    c_in = os.path.join(tmp, f"chunk_{idx}.wav")
                    c_out = os.path.join(tmp, f"chunk_{idx}_out.wav")
                    sf.write(c_in, audio_np[s_idx:e_idx], sr, subtype="PCM_16")
                    enhanced_chunk = cv(input_path=c_in, online_write=False)
                    cv.write(enhanced_chunk, output_path=c_out)
                    seg_out, _ = sf.read(c_out, dtype="float32", always_2d=False)
                    if seg_out.ndim > 1:
                        seg_out = seg_out.mean(axis=1)
                    n = min(len(seg_out), e_idx - s_idx)
                    w = np.ones(n, dtype=np.float32)
                    if idx > 0:
                        ov_in = min(overlap_len, n // 3)
                        if ov_in > 0:
                            w[:ov_in] *= np.linspace(0.0, 1.0, ov_in, dtype=np.float32)
                    if idx < len(starts) - 1:
                        ov_out = min(overlap_len, n // 3)
                        if ov_out > 0:
                            w[-ov_out:] *= np.linspace(1.0, 0.0, ov_out, dtype=np.float32)
                    out_acc[s_idx:s_idx + n] += seg_out[:n] * w
                    wt_acc[s_idx:s_idx + n] += w
                    try:
                        os.remove(c_in)
                        os.remove(c_out)
                    except OSError:
                        pass
                    pct = min(82, 25 + int(((idx + 1) / len(starts)) * 57))
                    print(f"PROGRESS {pct}", flush=True)
                mask = wt_acc > 1e-6
                merged = np.zeros(total_len, dtype=np.float32)
                merged[mask] = np.clip(out_acc[mask] / wt_acc[mask], -1.0, 1.0)
                sf.write(wav_out, merged, sr, subtype="PCM_16")
        finally:
            os.chdir(orig_cwd)
            if cv is not None:
                del cv
            gc.collect()
            if torch.cuda.is_available():
                print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
                torch.cuda.empty_cache()

        print("PROGRESS 85", flush=True)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        _, ext = os.path.splitext(out_path)
        if is_video:
            tmp_out = out_path + ".part" + (ext or ".mp4")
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
            try:
                subprocess.run(mux, check=True)
                os.replace(tmp_out, out_path)
            finally:
                if os.path.exists(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
        elif out_path.lower().endswith(".wav"):
            tmp_out = out_path + ".part.wav"
            try:
                shutil.copy2(wav_out, tmp_out)
                os.replace(tmp_out, out_path)
            finally:
                if os.path.exists(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
        else:
            tmp_out = out_path + ".part" + (ext or ".m4a")
            try:
                subprocess.run(
                    [ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", wav_out, "-c:a", "aac", "-b:a", "192k", tmp_out],
                    check=True,
                )
                os.replace(tmp_out, out_path)
            finally:
                if os.path.exists(tmp_out):
                    try:
                        os.remove(tmp_out)
                    except OSError:
                        pass
        print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
