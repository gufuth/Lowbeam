"""Optimized local DarkIR low-light video restore:
- Raw ffmpeg RGB24 stdout -> stdin pipes (zero PNG disk I/O)
- BF16 autocast with automatic FP32 fallback if frame 1 luminance is dark/NaN
- Tiled inference fallback for >1080p frames
- GPU black_point() stretch
- h264_nvenc output (with libx264 fallback) + original audio stream copy
"""
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
import numpy as np
import torch
import torch.nn.functional as F

LOCAL_COMP = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components")
TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
DARKIR_DIR = os.path.join(LOCAL_COMP, "DarkIR") if os.path.isfile(os.path.join(LOCAL_COMP, "DarkIR", "models", "DarkIR_384.pt")) else os.path.join(TOOLS_ROOT, "DarkIR")
WEIGHT = os.path.join(DARKIR_DIR, "models", "DarkIR_384.pt")
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE = r"C:\ffmpeg\bin\ffprobe.exe"


def probe_video(path: str) -> tuple[int, int, str, int]:
    cmd = [
        FFPROBE, "-v", "error", "-select_streams", "v:0",
        "-show_entries", "stream=width,height,r_frame_rate,nb_frames:stream_tags=rotate:stream_side_data=rotation:format=duration",
        "-of", "json", path,
    ]
    r = subprocess.run(cmd, capture_output=True, text=True, check=True)
    data = json.loads(r.stdout)
    st = data["streams"][0]
    w, h = int(st["width"]), int(st["height"])
    rot = 0
    tags = st.get("tags") or {}
    if "rotate" in tags:
        try:
            rot = int(round(float(tags["rotate"])))
        except (ValueError, TypeError):
            rot = 0
    for sd in st.get("side_data_list") or []:
        if "rotation" in sd:
            try:
                rot = int(round(float(sd["rotation"])))
            except (ValueError, TypeError):
                pass
    if abs(rot) % 180 == 90:
        w, h = h, w
    fps = st.get("r_frame_rate", "30")
    num, den = (fps.split("/") + ["1"])[:2]
    fps_val = float(num) / max(1.0, float(den))
    nb = st.get("nb_frames")
    if nb and str(nb).isdigit():
        total_frames = int(nb)
    else:
        dur = float(data.get("format", {}).get("duration", 0) or 0)
        total_frames = max(1, int(round(dur * fps_val)))
    return w, h, fps, total_frames


def compute_gpu_black_point(tensor_chw: torch.Tensor) -> float:
    # tensor_chw: (1, 3, H, W) in [0, 1]
    luma = (0.2126 * tensor_chw[0, 0] + 0.7152 * tensor_chw[0, 1] + 0.0722 * tensor_chw[0, 2]).reshape(-1)
    if luma.numel() > 250_000:
        luma = luma[:: max(1, luma.numel() // 250_000)]
    lo = float(torch.quantile(luma.float(), 0.005).item()) * 255.0
    if lo <= 20.0:
        return 0.0
    return min(lo, 80.0) * 0.8 / 255.0


def infer_frame(model, t: torch.Tensor, use_bf16: bool, tile: int = 1024, overlap: int = 64) -> torch.Tensor:
    _, _, H, W = t.shape

    def run_patch(p: torch.Tensor) -> torch.Tensor:
        _, _, ph, pw = p.shape
        pad_h = (8 - ph % 8) % 8
        pad_w = (8 - pw % 8) % 8
        if pad_h or pad_w:
            p = F.pad(p, (0, pad_w, 0, pad_h))
        if use_bf16:
            with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                r = model(p, side_loss=False)
        else:
            r = model(p, side_loss=False)
        if isinstance(r, (tuple, list)):
            r = r[0]
        return r[:, :, :ph, :pw].float()

    if H <= 1088 and W <= 1928:
        return run_patch(t)

    stride = tile - overlap
    out = torch.zeros_like(t, dtype=torch.float32)
    wt = torch.zeros_like(t, dtype=torch.float32)
    hs = list(range(0, max(1, H - tile), stride)) + [max(0, H - tile)]
    ws = list(range(0, max(1, W - tile), stride)) + [max(0, W - tile)]
    for y in sorted(set(hs)):
        for x in sorted(set(ws)):
            ye, xe = min(H, y + tile), min(W, x + tile)
            out[:, :, y:ye, x:xe] += run_patch(t[:, :, y:ye, x:xe])
            wt[:, :, y:ye, x:xe] += 1.0
    return out / wt.clamp_min(1.0)


def load_model(pg_dir: str):
    sys.path.insert(0, DARKIR_DIR)
    import torch.distributed as dist

    os.environ["USE_LIBUV"] = "0"
    if dist.is_available() and not dist.is_initialized():
        dist.init_process_group(
            backend="gloo",
            init_method="file:///" + os.path.join(pg_dir, "pg_store").replace("\\", "/"),
            rank=0,
            world_size=1,
        )
    from archs import create_model

    netopt = dict(
        name="DarkIR", img_channels=3, width=32,
        middle_blk_num_enc=2, middle_blk_num_dec=2,
        enc_blk_nums=[1, 2, 3], dec_blk_nums=[3, 1, 1],
        dilations=[1, 4, 9], extra_depth_wise=True,
    )
    res = create_model(netopt, 0)
    model = res[0] if isinstance(res, (tuple, list)) else res
    ck = torch.load(WEIGHT, map_location="cpu", weights_only=False)
    w = ck.get("params", ck)
    loaded = False
    for cand in (w, {"module." + k: v for k, v in w.items()}):
        for tg in (model, getattr(model, "module", model)):
            try:
                tg.load_state_dict(cand)
                loaded = True
                break
            except Exception:
                pass
        if loaded:
            break
    if not loaded:
        raise RuntimeError("DarkIR weights failed to load")
    return model.to("cuda").eval()


def run_pipe(inp: str, out: str, use_nvenc: bool = True) -> None:
    w, h, fps, total_frames = probe_video(inp)
    frame_bytes = w * h * 3

    with tempfile.TemporaryDirectory(prefix="lowbeam_darkir_") as pg_dir:
        model = load_model(pg_dir)
        torch.backends.cudnn.benchmark = True

        import shutil
        from _video_pipe import read_exact

        part_out = out + ".part.mp4"
        if os.path.exists(part_out):
            try:
                os.remove(part_out)
            except OSError:
                pass
        dec_cmd = [
            FFMPEG, "-hide_banner", "-loglevel", "error",
            "-i", inp, "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
        ]
        vcodec = ["-c:v", "h264_nvenc", "-preset", "p4", "-cq", "18"] if use_nvenc else ["-c:v", "libx264", "-preset", "fast", "-crf", "17"]
        enc_cmd = [
            FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{w}x{h}", "-r", fps, "-i", "pipe:0",
            "-i", inp, "-map", "0:v:0", "-map", "1:a?",
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
            *vcodec, "-pix_fmt", "yuv420p", "-c:a", "copy", "-movflags", "+faststart", part_out,
        ]

        dec = subprocess.Popen(dec_cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        enc = subprocess.Popen(enc_cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE)

        dec_err_chunks: list[bytes] = []
        enc_err_chunks: list[bytes] = []

        def _drain(pipe, bucket: list[bytes]) -> None:
            if pipe is None:
                return
            try:
                data = pipe.read()
                if data:
                    bucket.append(data)
            except Exception:
                pass

        dec_err_thread = threading.Thread(target=_drain, args=(dec.stderr, dec_err_chunks), daemon=True)
        enc_err_thread = threading.Thread(target=_drain, args=(enc.stderr, enc_err_chunks), daemon=True)
        dec_err_thread.start()
        enc_err_thread.start()

        use_bf16 = True
        bp_lo = None
        count = 0
        t0 = time.perf_counter()

        retry_cpu = False
        pipe_exc: BaseException | None = None
        try:
            with torch.inference_mode():
                while True:
                    raw = read_exact(dec.stdout, frame_bytes)
                    if not raw or len(raw) < frame_bytes:
                        break
                    arr = np.frombuffer(raw, dtype=np.uint8).reshape(h, w, 3)
                    t = torch.from_numpy(arr.copy()).to("cuda", non_blocking=True).permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
                    out_t = infer_frame(model, t, use_bf16=use_bf16)

                    if count == 0:
                        mean_val = float(out_t.mean().item())
                        if not np.isfinite(mean_val) or mean_val < 0.01:
                            use_bf16 = False
                            out_t = infer_frame(model, t, use_bf16=False)
                            print("PRECISION_FALLBACK=fp32", flush=True)
                        else:
                            print("PRECISION=bf16", flush=True)
                        bp_lo = compute_gpu_black_point(out_t)

                    if bp_lo and bp_lo > 0.0:
                        out_t = (out_t - bp_lo) / (1.0 - bp_lo)
                    out_u8 = (torch.clamp(out_t, 0.0, 1.0)[0].permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
                    enc.stdin.write(out_u8.tobytes())
                    count += 1
                    if count % 15 == 0 or count == total_frames:
                        pct = min(98, int(count / max(1, total_frames) * 95) + 2)
                        print(f"PROGRESS {pct}", flush=True)
        except BaseException as exc:
            pipe_exc = exc
        finally:
            if dec.stdout:
                try:
                    dec.stdout.close()
                except Exception:
                    pass
            if enc.stdin:
                try:
                    enc.stdin.close()
                except Exception:
                    pass
            if pipe_exc is not None:
                for p in (dec, enc):
                    if p.poll() is None:
                        try:
                            p.kill()
                        except Exception:
                            pass
            dec_rc = dec.wait()
            enc_rc = enc.wait()
            dec_err_thread.join(timeout=5)
            enc_err_thread.join(timeout=5)
            del model
            import gc as _gc
            _gc.collect()
            try:
                import torch.distributed as _dist
                if _dist.is_available() and _dist.is_initialized():
                    _dist.destroy_process_group()
            except Exception:
                pass
            torch.cuda.empty_cache()

        if use_nvenc and enc_rc != 0 and (pipe_exc is None or isinstance(pipe_exc, (BrokenPipeError, OSError))):
            if os.path.exists(part_out):
                try:
                    os.remove(part_out)
                except OSError:
                    pass
            retry_cpu = True
        else:
            if pipe_exc is not None:
                if os.path.exists(part_out):
                    try:
                        os.remove(part_out)
                    except OSError:
                        pass
                raise pipe_exc
            if dec_rc != 0:
                if os.path.exists(part_out):
                    try:
                        os.remove(part_out)
                    except OSError:
                        pass
                raise RuntimeError(f"ffmpeg decode rc={dec_rc}: {b''.join(dec_err_chunks).decode(errors='replace')}")
            if enc_rc != 0:
                if os.path.exists(part_out):
                    try:
                        os.remove(part_out)
                    except OSError:
                        pass
                err_msg = b"".join(enc_err_chunks).decode(errors="replace")
                raise RuntimeError(f"ffmpeg encode rc={enc_rc}: {err_msg}")

        if retry_cpu:
            print("NVENC_FALLBACK=libx264", flush=True)
            run_pipe(inp, out, use_nvenc=False)
            return

        shutil.move(part_out, out)

        elapsed = max(0.001, time.perf_counter() - t0)
        peak_mb = torch.cuda.max_memory_allocated() / (1024 * 1024)
        print(f"PEAK_VRAM_MB={peak_mb:.0f}", flush=True)
        print(f"DARKIR_FPS={count / elapsed:.2f}", flush=True)
        print("PROGRESS 100", flush=True)
        torch.cuda.empty_cache()


def run_image(inp: str, out: str) -> None:
    import cv2
    device = torch.device("cuda")
    model = None
    with tempfile.TemporaryDirectory(prefix="lowbeam_darkir_img_") as pg_dir:
        try:
            model = load_model(pg_dir)
            bgr = cv2.imread(inp, cv2.IMREAD_COLOR)
            if bgr is None:
                raise RuntimeError(f"Could not read image: {inp}")
            rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
            t = torch.from_numpy(rgb).to(device).permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
            with torch.inference_mode():
                out_t = infer_frame(model, t, use_bf16=True)
                mean_val = float(out_t.mean().item())
                if not np.isfinite(mean_val) or mean_val < 0.01:
                    out_t = infer_frame(model, t, use_bf16=False)
                bp_lo = compute_gpu_black_point(out_t)
                if bp_lo and bp_lo > 0.0:
                    out_t = (out_t - bp_lo) / (1.0 - bp_lo)
                out_u8 = (torch.clamp(out_t, 0.0, 1.0)[0].permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
            os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
            cv2.imwrite(out, cv2.cvtColor(out_u8, cv2.COLOR_RGB2BGR))
        finally:
            if model is not None:
                del model
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
    print("PROGRESS 100", flush=True)


def main() -> int:
    if len(sys.argv) == 4 and sys.argv[1] == "--image":
        inp, out = os.path.abspath(sys.argv[2]), os.path.abspath(sys.argv[3])
        if not os.path.isfile(inp) or not os.path.isfile(WEIGHT) or not torch.cuda.is_available():
            return 2
        run_image(inp, out)
        return 0
    if len(sys.argv) != 3:
        print("Usage: darkir_fast.py [--image] <in> <out>")
        return 1
    inp, out = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
    if not os.path.isfile(inp):
        print(f"Input missing: {inp}", file=sys.stderr)
        return 2
    if not os.path.isfile(WEIGHT):
        print(f"Weight missing: {WEIGHT}", file=sys.stderr)
        return 2
    if not torch.cuda.is_available():
        print("CUDA unavailable", file=sys.stderr)
        return 2
    w, h, _, _ = probe_video(inp)
    run_pipe(inp, out, use_nvenc=(w >= 160 and h >= 144))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
