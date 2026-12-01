"""Archival / de-reverb voice rescue via ClearerVoice-Studio MossFormer2_SE_48K on CUDA.
Handles audio or video inputs (lossless -c:v copy mux for video) and exits cleanly to 0 MB idle VRAM.
"""
import argparse
import os
import shutil
import subprocess
import tempfile
import torch
from clearvoice import ClearVoice

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
VIDEO_EXTS = {".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp"}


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

        print("PROGRESS 35", flush=True)
        cv_root = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components", "AudioModels", "ClearVoice")
        os.makedirs(cv_root, exist_ok=True)
        orig_cwd = os.getcwd()
        os.chdir(cv_root)
        try:
            cv = ClearVoice(task="speech_enhancement", model_names=["MossFormer2_SE_48K"])
            print("ENGINE=mossformer2", flush=True)
            enhanced = cv(input_path=wav_in, online_write=False)
            cv.write(enhanced, output_path=wav_out)
        finally:
            os.chdir(orig_cwd)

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
        elif out_path.lower().endswith(".wav"):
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
