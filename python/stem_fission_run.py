"""Lowbeam Meta Stem Fission runner (MIT, arXiv:2612.27694).

Supports:
  - dereverb-v1-Large (7 GB bf16): studio vocal de-reverb (vocals / reverb)
  - v1-Small (4 GB bf16, ~40x faster): 4-stem separation (vocals / drums / bass / other)
  - v1-Large (7 GB bf16): maximum-purity 4-stem separation

Uses pure WAV tensor I/O (zero TorchCodec dependency), atomic .part writes,
chunked streaming for long files, and guaranteed 0 MB idle VRAM on exit.
"""
from __future__ import annotations

import argparse
import gc
import os
import shutil
import subprocess
import sys
import tempfile


def _resolve_ffmpeg(explicit: str | None) -> str:
    if explicit and os.path.isfile(explicit):
        return explicit
    d = r"C:\ffmpeg\bin\ffmpeg.exe"
    return d if os.path.isfile(d) else "ffmpeg"


def _extract_wav(ffmpeg: str, src: str, dst: str, start: float, seconds: float | None, sr: int = 44100) -> None:
    cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
    if start > 0:
        cmd += ["-ss", f"{start:.3f}"]
    cmd += ["-i", src]
    if seconds is not None and seconds > 0:
        cmd += ["-t", f"{seconds:.3f}"]
    cmd += ["-vn", "-ac", "2", "-ar", str(sr), "-c:a", "pcm_f32le", dst]
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0 or not os.path.isfile(dst):
        raise RuntimeError(f"FFmpeg audio extract failed: {r.stderr.strip()}")


def main() -> int:
    ap = argparse.ArgumentParser(description="Meta Stem Fission separation & vocal dereverb.")
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True, help="Output vocals/dereverbed WAV (or MP4 when --mux-video).")
    ap.add_argument("--music-output", default=None, help="Optional residual music/reverb WAV output.")
    ap.add_argument("--model", choices=["dereverb-v1-Large", "v1-Small", "v1-Large"], default="dereverb-v1-Large")
    ap.add_argument("--quality", choices=["medium", "high", "highest"], default=None)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--seconds", type=float, default=None)
    ap.add_argument("--mux-video", action="store_true", help="Mux cleaned audio back onto source video copy.")
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--weights-dir", default=None)
    args = ap.parse_args()

    if not os.path.isfile(args.input):
        print(f"Input not found: {args.input}", file=sys.stderr)
        return 2

    ffmpeg = _resolve_ffmpeg(args.ffmpeg)
    local_app = os.environ.get("LOCALAPPDATA", "")
    weights_dir = args.weights_dir or os.path.join(local_app, "Lowbeam", "Components", "AudioModels", "stem_fission")
    os.makedirs(weights_dir, exist_ok=True)

    tmp_dir = tempfile.mkdtemp(prefix="lowbeam_stemfission_")
    part_out = args.output + ".part" + (os.path.splitext(args.output)[1] or ".wav")
    part_music = (args.music_output + ".part.wav") if args.music_output else None
    try:
        print("PROGRESS 8|Extracting 44.1 kHz studio audio…", flush=True)
        in_wav = os.path.join(tmp_dir, "in.wav")
        _extract_wav(ffmpeg, args.input, in_wav, args.start, args.seconds, sr=44100)

        import numpy as np
        import soundfile as sf
        import torch
        from stem_fission import StemSeparator

        device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        dtype = torch.bfloat16 if device.type == "cuda" else torch.float32
        stems = ["vocals", "reverb"] if args.model == "dereverb-v1-Large" else ["vocals", "drums", "bass", "other"]
        quality = args.quality or ("medium" if args.model == "v1-Small" else "high")

        print(f"PROGRESS 18|Loading Meta Stem Fission ({args.model})…", flush=True)
        sep = StemSeparator.from_pretrained(
            args.model,
            stems=stems,
            quality=quality,
            device=device,
            dtype=dtype,
            weights_dir=weights_dir,
        )

        audio, sr = sf.read(in_wav, dtype="float32", always_2d=True)  # [T, C]
        if audio.shape[1] == 1:
            audio = np.repeat(audio, 2, axis=1)
        elif audio.shape[1] > 2:
            audio = audio[:, :2]

        total_samples = audio.shape[0]
        # Process in 120-second chunks with 2-second crossfade to keep peak VRAM & RAM strictly bounded.
        chunk_sec = 90 if args.model != "v1-Small" else 180
        chunk_len = int(chunk_sec * sr)
        overlap = int(2 * sr)
        step = max(sr, chunk_len - overlap)
        starts = list(range(0, max(1, total_samples - overlap), step)) if total_samples > chunk_len else [0]

        voc_acc = np.zeros_like(audio, dtype=np.float32)
        bg_acc = np.zeros_like(audio, dtype=np.float32) if args.music_output else None
        wt_acc = np.zeros((total_samples, 1), dtype=np.float32)

        try:
            for ci, s0 in enumerate(starts):
                s1 = min(total_samples, s0 + chunk_len)
                seg = audio[s0:s1]
                wav_t = torch.from_numpy(seg.T.copy())  # [2, N]
                pct = 24 + int((ci / max(1, len(starts))) * 64)
                print(f"PROGRESS {pct}|Running {args.model} (chunk {ci + 1}/{len(starts)})…", flush=True)
                with torch.inference_mode():
                    out_dict = sep.separate(wav_t, sr)

                v_t = out_dict["vocals"].float().cpu().numpy().T  # [N, 2]
                n = min(len(v_t), s1 - s0)
                win = np.ones((n, 1), dtype=np.float32)
                fade = min(overlap, n // 4)
                if fade > 8:
                    if s0 > 0:
                        win[:fade, 0] = np.linspace(0.0, 1.0, fade, dtype=np.float32)
                    if s1 < total_samples:
                        win[-fade:, 0] = np.linspace(1.0, 0.0, fade, dtype=np.float32)

                voc_acc[s0 : s0 + n] += v_t[:n] * win
                if bg_acc is not None:
                    bg_t = np.zeros((n, 2), dtype=np.float32)
                    for k, tensor in out_dict.items():
                        if k != "vocals":
                            arr = tensor.float().cpu().numpy().T
                            bg_t += arr[:n]
                    bg_acc[s0 : s0 + n] += bg_t * win
                wt_acc[s0 : s0 + n] += win
                del out_dict, wav_t
                if device.type == "cuda":
                    torch.cuda.empty_cache()
        finally:
            del sep
            gc.collect()
            if torch.cuda.is_available():
                torch.cuda.empty_cache()

        wt_safe = np.maximum(wt_acc, 1e-6)
        vocals = voc_acc / wt_safe
        print("PROGRESS 92|Writing studio output…", flush=True)
        os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)

        if args.mux_video:
            clean_wav = os.path.join(tmp_dir, "clean_48k.wav")
            sf.write(clean_wav, vocals, sr, subtype="PCM_24")
            mux_cmd = [ffmpeg, "-hide_banner", "-loglevel", "error", "-y"]
            if args.start > 0:
                mux_cmd += ["-ss", f"{args.start:.3f}"]
            mux_cmd += ["-i", args.input]
            if args.seconds is not None and args.seconds > 0:
                mux_cmd += ["-t", f"{args.seconds:.3f}"]
            mux_cmd += [
                "-i", clean_wav,
                "-map", "0:v:0", "-map", "1:a:0",
                "-c:v", "copy", "-c:a", "aac", "-b:a", "256k", "-ar", "48000",
                "-shortest", "-movflags", "+faststart", part_out,
            ]
            r = subprocess.run(mux_cmd, capture_output=True, text=True)
            if r.returncode != 0 or not os.path.isfile(part_out):
                raise RuntimeError(f"FFmpeg mux failed: {r.stderr.strip()}")
            os.replace(part_out, args.output)
        else:
            sf.write(part_out, vocals, sr, subtype="PCM_24")
            os.replace(part_out, args.output)

        if args.music_output and bg_acc is not None and part_music is not None:
            os.makedirs(os.path.dirname(os.path.abspath(args.music_output)), exist_ok=True)
            sf.write(part_music, bg_acc / wt_safe, sr, subtype="PCM_24")
            os.replace(part_music, args.music_output)

        print("PROGRESS 100|Done", flush=True)
        return 0
    finally:
        for p in (part_out, part_music):
            if p and os.path.isfile(p):
                try:
                    os.remove(p)
                except OSError:
                    pass
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
