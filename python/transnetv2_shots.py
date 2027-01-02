"""Lowbeam TransNetV2 visual shot-boundary detector (<1 GB VRAM, 0 MB idle).

Streams 48x27 RGB frames directly from FFmpeg (zero temp files) and outputs JSON:
  {"fps": 29.97, "shots_ms": [0, 4210, 12800, ...]}
"""
from __future__ import annotations

import argparse
import gc
import json
import os
import subprocess
import sys


def _resolve_bin(name: str, explicit: str | None) -> str:
    if explicit and os.path.isfile(explicit):
        return explicit
    default_bin = os.path.join(r"C:\ffmpeg\bin", f"{name}.exe")
    return default_bin if os.path.isfile(default_bin) else name


def _read_exact(stream, n: int) -> bytes:
    chunks: list[bytes] = []
    rem = n
    while rem > 0:
        part = stream.read(rem)
        if not part:
            break
        chunks.append(part)
        rem -= len(part)
    return b"".join(chunks)


def _probe_fps(ffprobe: str, media_path: str) -> float:
    cmd = [
        ffprobe, "-v", "error", "-select_streams", "v:0",
        "-show_entries", "stream=avg_frame_rate,r_frame_rate",
        "-of", "default=noprint_wrappers=1:nokey=1", media_path,
    ]
    res = subprocess.run(cmd, capture_output=True, text=True)
    for line in (res.stdout or "").splitlines():
        line = line.strip()
        if not line or line in ("0/0", "N/A"):
            continue
        try:
            if "/" in line:
                num, den = line.split("/", 1)
                d = float(den)
                if d > 0:
                    val = float(num) / d
                    if 1.0 <= val <= 240.0:
                        return val
            else:
                val = float(line)
                if 1.0 <= val <= 240.0:
                    return val
        except ValueError:
            continue
    return 30.0


def _ensure_weights() -> str:
    local_app = os.environ.get("LOCALAPPDATA", "")
    model_dir = os.path.join(local_app, "Lowbeam", "Components", "VisionModels")
    os.makedirs(model_dir, exist_ok=True)
    dst = os.path.join(model_dir, "transnetv2-pytorch-weights.pth")
    if os.path.isfile(dst) and os.path.getsize(dst) > 1_000_000:
        return dst
    from huggingface_hub import hf_hub_download

    downloaded = hf_hub_download(
        repo_id="MiaoshouAI/transnetv2-pytorch-weights",
        filename="transnetv2-pytorch-weights.pth",
        local_dir=model_dir,
    )
    return downloaded


def main() -> int:
    ap = argparse.ArgumentParser(description="Detect exact visual shot cuts with TransNetV2 (PyTorch).")
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--threshold", type=float, default=0.45)
    ap.add_argument("--min-gap-ms", type=int, default=1200)
    ap.add_argument("--max-shots", type=int, default=64)
    ap.add_argument("--ffmpeg", default=None)
    ap.add_argument("--ffprobe", default=None)
    args = ap.parse_args()

    if not os.path.isfile(args.input):
        print(f"Input file not found: {args.input}", file=sys.stderr)
        return 2

    ffmpeg = _resolve_bin("ffmpeg", args.ffmpeg)
    ffprobe = _resolve_bin("ffprobe", args.ffprobe)

    print("PROGRESS 5|Probing video frame rate…", flush=True)
    fps = _probe_fps(ffprobe, args.input)

    import numpy as np
    import torch
    from transnetv2_pytorch import TransNetV2

    print("PROGRESS 15|Loading TransNetV2 shot detector…", flush=True)
    weights = _ensure_weights()
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = TransNetV2()
    state = torch.load(weights, map_location="cpu", weights_only=True)
    model.load_state_dict(state)
    model.eval().to(device)

    cmd = [
        ffmpeg, "-hide_banner", "-loglevel", "error",
        "-i", args.input,
        "-an", "-sn", "-dn",
        "-vf", "scale=48:27:flags=fast_bilinear",
        "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
    ]
    frame_bytes = 48 * 27 * 3
    frames: list[np.ndarray] = []
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    err_occurred = False
    try:
        assert proc.stdout is not None
        print("PROGRESS 30|Scanning video frames for scene cuts…", flush=True)
        while True:
            raw = _read_exact(proc.stdout, frame_bytes)
            if len(raw) < frame_bytes:
                break
            frames.append(np.frombuffer(raw, dtype=np.uint8).reshape(27, 48, 3))
    except Exception:
        err_occurred = True
        raise
    finally:
        try:
            if proc.stdout:
                proc.stdout.close()
        except OSError:
            pass
        if err_occurred:
            proc.kill()
            proc.wait()
        else:
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()

    if len(frames) < 5:
        out_data = {"fps": fps, "shots_ms": [0]}
        part = args.output + ".part.json"
        with open(part, "w", encoding="utf-8") as f:
            json.dump(out_data, f)
        os.replace(part, args.output)
        print("PROGRESS 100|Done", flush=True)
        return 0

    print("PROGRESS 65|Running TransNetV2 neural shot boundary pass…", flush=True)
    vid = np.stack(frames, axis=0)
    del frames
    n_frames = len(vid)
    preds: list[np.ndarray] = []
    try:
        # 100-frame sliding windows with 25-frame padding on each side (official TransNetV2 protocol)
        pad_start = np.repeat(vid[:1], 25, axis=0)
        rem = (50 - (n_frames % 50)) % 50
        pad_end = np.repeat(vid[-1:], 25 + rem, axis=0)
        padded = np.concatenate([pad_start, vid, pad_end], axis=0)
        del vid

        with torch.inference_mode():
            idx = 0
            total_steps = max(1, (n_frames + 49) // 50)
            step = 0
            while idx + 100 <= len(padded):
                batch = torch.from_numpy(padded[idx : idx + 100]).unsqueeze(0).to(device)
                single_pred, _ = model(batch)
                prob = torch.sigmoid(single_pred).squeeze(0).squeeze(-1)[25:75].float().cpu().numpy()
                preds.append(prob)
                idx += 50
                step += 1
                if step % 20 == 0:
                    pct = 65 + int(28 * min(1.0, step / total_steps))
                    print(f"PROGRESS {pct}|Analyzing scene transitions ({step}/{total_steps})…", flush=True)
        all_probs = np.concatenate(preds)[:n_frames]
    finally:
        del model
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()

    # Peak-pick shot transitions above threshold separated by min_gap_ms
    candidates: list[tuple[float, int]] = []
    for i in range(1, len(all_probs) - 1):
        p = float(all_probs[i])
        if p >= args.threshold and p >= float(all_probs[i - 1]) and p >= float(all_probs[i + 1]):
            ms = int(round((i / fps) * 1000.0))
            if ms >= args.min_gap_ms:
                candidates.append((p, ms))
    candidates.sort(key=lambda t: t[0], reverse=True)
    accepted: list[int] = []
    for _, ms in candidates:
        if len(accepted) >= max(1, args.max_shots - 1):
            break
        if all(abs(ms - existing) >= args.min_gap_ms for existing in accepted):
            accepted.append(ms)
    accepted.sort()
    shots_ms = [0] + accepted

    part = args.output + ".part.json"
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    with open(part, "w", encoding="utf-8") as f:
        json.dump({"fps": round(fps, 4), "shots_ms": shots_ms}, f)
    os.replace(part, args.output)
    print(f"PROGRESS 100|Found {len(shots_ms)} chapters", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
