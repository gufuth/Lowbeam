"""Local semantic visual scene search via SigLIP 2 (ViT-SO400M-16-SigLIP2-384) on CUDA BF16.
Caches per-video normalized image embeddings in .npz so repeat searches on the same video are instant.
Exits immediately with 0 MB idle VRAM.
"""
import argparse
import glob
import hashlib
import json
import os
import subprocess
import sys
import threading
import numpy as np
import torch
from PIL import Image

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE = r"C:\ffmpeg\bin\ffprobe.exe"
SIGLIP2_MODEL_NAME = "ViT-SO400M-16-SigLIP2-384"
SIZE = 384


def find_local_siglip2_weights() -> str:
    hub = os.path.join(os.path.expanduser("~"), ".cache", "huggingface", "hub")
    hits = glob.glob(os.path.join(hub, "models--timm--ViT-SO400M-16-SigLIP2-384", "snapshots", "*", "open_clip_model.safetensors"))
    if hits:
        return hits[0]
    return ""


def probe_duration(path: str) -> float:
    cmd = [FFPROBE, "-v", "error", "-show_entries", "format=duration", "-of", "json", path]
    r = subprocess.run(cmd, capture_output=True, text=True, check=True)
    data = json.loads(r.stdout)
    return max(0.5, float(data.get("format", {}).get("duration", 1.0) or 1.0))


def video_cache_key(path: str) -> str:
    st = os.stat(path)
    ident = f"{os.path.abspath(path).lower()}|{st.st_size}|{st.st_mtime_ns}|{SIGLIP2_MODEL_NAME}|v1"
    return hashlib.sha256(ident.encode("utf-8")).hexdigest()[:24]


def extract_frames(video_path: str, step_sec: float) -> tuple[list[int], list[Image.Image]]:
    cmd = [
        FFMPEG, "-hide_banner", "-loglevel", "error",
        "-i", video_path,
        "-vf", f"fps=1/{step_sec:.4f},scale={SIZE}:{SIZE}:force_original_aspect_ratio=disable",
        "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
    ]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    err_chunks: list[bytes] = []

    def _drain():
        if proc.stderr:
            d = proc.stderr.read()
            if d:
                err_chunks.append(d)

    t = threading.Thread(target=_drain, daemon=True)
    t.start()
    frame_bytes = SIZE * SIZE * 3
    frames: list[Image.Image] = []
    timestamps_ms: list[int] = []
    idx = 0
    try:
        while True:
            raw = proc.stdout.read(frame_bytes) if proc.stdout else b""
            if not raw or len(raw) < frame_bytes:
                break
            arr = np.frombuffer(raw, dtype=np.uint8).reshape(SIZE, SIZE, 3)
            frames.append(Image.fromarray(arr))
            timestamps_ms.append(int(round(idx * step_sec * 1000.0)))
            idx += 1
    finally:
        if proc.stdout:
            proc.stdout.close()
        rc = proc.wait()
        t.join(timeout=5)
        if rc != 0 and not frames:
            raise RuntimeError(f"ffmpeg frame extract failed: {b''.join(err_chunks).decode(errors='replace')}")
    return timestamps_ms, frames


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--video", required=True)
    ap.add_argument("--query", required=True)
    ap.add_argument("--top-k", type=int, default=6)
    ap.add_argument("--interval", type=float, default=2.0)
    ap.add_argument("--cache-dir", default=os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Siglip2Cache"))
    args = ap.parse_args()

    video = os.path.abspath(args.video)
    if not os.path.isfile(video):
        raise FileNotFoundError(f"Video not found: {video}")
    weights = find_local_siglip2_weights()
    if not weights:
        raise FileNotFoundError("Cached SigLIP 2 weights (ViT-SO400M-16-SigLIP2-384) not found in HuggingFace cache.")

    import open_clip

    os.makedirs(args.cache_dir, exist_ok=True)
    cache_file = os.path.join(args.cache_dir, video_cache_key(video) + ".npz")
    device = "cuda" if torch.cuda.is_available() else "cpu"

    print("PROGRESS 10", flush=True)
    model, _, preprocess = open_clip.create_model_and_transforms(SIGLIP2_MODEL_NAME, pretrained=weights, device=device)
    model.eval()
    tokenizer = open_clip.get_tokenizer(SIGLIP2_MODEL_NAME)

    if os.path.isfile(cache_file):
        npz = np.load(cache_file)
        timestamps_ms = npz["timestamps_ms"].tolist()
        img_feats = torch.from_numpy(npz["features"]).to(device=device, dtype=torch.float32)
        print("PROGRESS 70", flush=True)
    else:
        dur = probe_duration(video)
        step = max(args.interval, dur / 120.0)
        print("PROGRESS 20", flush=True)
        timestamps_ms, frames = extract_frames(video, step)
        if not frames:
            raise RuntimeError("No frames extracted from video.")

        feats_list: list[torch.Tensor] = []
        batch_size = 8
        with torch.inference_mode():
            for i in range(0, len(frames), batch_size):
                batch = torch.stack([preprocess(im) for im in frames[i : i + batch_size]]).to(device)
                if device == "cuda":
                    with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                        f = model.encode_image(batch)
                else:
                    f = model.encode_image(batch)
                f = f.float()
                f = f / f.norm(dim=-1, keepdim=True).clamp_min(1e-6)
                feats_list.append(f)
                pct = 25 + int(55 * min(1.0, (i + batch_size) / len(frames)))
                print(f"PROGRESS {pct}", flush=True)
        img_feats = torch.cat(feats_list, dim=0)
        np.savez_compressed(
            cache_file,
            timestamps_ms=np.array(timestamps_ms, dtype=np.int64),
            features=img_feats.cpu().to(torch.float16).numpy(),
        )

    with torch.inference_mode():
        tokens = tokenizer([args.query]).to(device)
        if device == "cuda":
            with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                txt_feat = model.encode_text(tokens)
        else:
            txt_feat = model.encode_text(tokens)
        txt_feat = txt_feat.float()
        txt_feat = txt_feat / txt_feat.norm(dim=-1, keepdim=True).clamp_min(1e-6)
        sims = (img_feats @ txt_feat.T).squeeze(-1).cpu().numpy()

    order = np.argsort(-sims)[: max(1, args.top_k)]
    results = [{"time_ms": int(timestamps_ms[i]), "score": round(float(sims[i]), 4)} for i in order]
    print("RESULTS_JSON=" + json.dumps(results), flush=True)
    if torch.cuda.is_available():
        print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        torch.cuda.empty_cache()
    print("PROGRESS 100", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
