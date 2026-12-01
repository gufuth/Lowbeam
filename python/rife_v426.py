"""2x Video Frame Interpolation via Practical-RIFE v4.26 (CUDA FP16/BF16) in .venv-vision.
Reads %08d.png frames from --input-dir and writes 2x interpolated %08d.png frames to --output-dir.
"""
import argparse
import glob
import os
import sys
import types
import cv2
import numpy as np
import torch
import torch.nn.functional as F

RIFE_V426_DIR = os.path.join(
    os.environ.get("LOCALAPPDATA", ""),
    "Lowbeam",
    "Components",
    "Models",
    "RIFE",
    "rife-v4.26",
    "train_log",
)


def _install_rife_model_shims() -> None:
    if "model.warplayer" in sys.modules:
        return
    backwarp_grid: dict[tuple[int, int, str, torch.dtype], torch.Tensor] = {}

    def warp(tenInput: torch.Tensor, tenFlow: torch.Tensor) -> torch.Tensor:
        key = (tenFlow.shape[2], tenFlow.shape[3], str(tenFlow.device), tenFlow.dtype)
        if key not in backwarp_grid:
            tenHorizontal = torch.linspace(-1.0, 1.0, tenFlow.shape[3], device=tenFlow.device, dtype=tenFlow.dtype).view(1, 1, 1, tenFlow.shape[3]).expand(1, -1, tenFlow.shape[2], -1)
            tenVertical = torch.linspace(-1.0, 1.0, tenFlow.shape[2], device=tenFlow.device, dtype=tenFlow.dtype).view(1, 1, tenFlow.shape[2], 1).expand(1, -1, -1, tenFlow.shape[3])
            backwarp_grid[key] = torch.cat([tenHorizontal, tenVertical], 1)

        tenFlowScaled = torch.cat([
            tenFlow[:, 0:1, :, :] / ((tenInput.shape[3] - 1.0) / 2.0),
            tenFlow[:, 1:2, :, :] / ((tenInput.shape[2] - 1.0) / 2.0),
        ], 1)
        g = (backwarp_grid[key] + tenFlowScaled).permute(0, 2, 3, 1)
        return F.grid_sample(input=tenInput, grid=g, mode="bilinear", padding_mode="border", align_corners=True)

    m_pkg = types.ModuleType("model")
    m_pkg.__path__ = []
    m_warp = types.ModuleType("model.warplayer")
    m_warp.warp = warp
    class _NoopModule(torch.nn.Module):
        pass

    m_loss = types.ModuleType("model.loss")
    m_loss.EPE = _NoopModule
    m_loss.SOBEL = _NoopModule
    m_loss.__all__ = ["EPE", "SOBEL"]
    sys.modules["model"] = m_pkg
    sys.modules["model.warplayer"] = m_warp
    sys.modules["model.loss"] = m_loss


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input-dir", required=True)
    ap.add_argument("--output-dir", required=True)
    ap.add_argument("--model-dir", default=RIFE_V426_DIR)
    args = ap.parse_args()

    model_dir = args.model_dir
    if not os.path.isfile(os.path.join(model_dir, "flownet.pkl")):
        raise FileNotFoundError(f"RIFE v4.26 flownet.pkl not found in {model_dir}")

    parent_dir = os.path.dirname(model_dir)
    if model_dir not in sys.path:
        sys.path.insert(0, model_dir)
    if parent_dir not in sys.path:
        sys.path.insert(0, parent_dir)

    _install_rife_model_shims()
    from RIFE_HDv3 import Model  # type: ignore

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = Model()
    model.load_model(model_dir, -1)
    model.eval()
    model.device()
    print(f"ENGINE=rife_v4.26 ({device.type})", flush=True)

    frames = sorted(glob.glob(os.path.join(args.input_dir, "*.png")))
    if not frames:
        raise RuntimeError(f"No PNG frames found in {args.input_dir}")

    os.makedirs(args.output_dir, exist_ok=True)
    out_idx = 1

    def to_tensor(bgr: np.ndarray) -> tuple[torch.Tensor, int, int]:
        h, w = bgr.shape[:2]
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        t = torch.from_numpy(rgb).to(device, non_blocking=True).permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
        ph = ((h - 1) // 64 + 1) * 64
        pw = ((w - 1) // 64 + 1) * 64
        if ph != h or pw != w:
            t = F.pad(t, (0, pw - w, 0, ph - h))
        return t, h, w

    def save_tensor(t: torch.Tensor, h: int, w: int, idx: int) -> None:
        arr = (t[0, :, :h, :w].clamp(0, 1).permute(1, 2, 0) * 255.0).round().to(torch.uint8).cpu().numpy()
        cv2.imwrite(os.path.join(args.output_dir, f"{idx:08d}.png"), cv2.cvtColor(arr, cv2.COLOR_RGB2BGR))

    prev_bgr = cv2.imread(frames[0], cv2.IMREAD_COLOR)
    prev_t, h, w = to_tensor(prev_bgr)
    save_tensor(prev_t, h, w, out_idx)
    out_idx += 1

    with torch.inference_mode():
        for i in range(1, len(frames)):
            cur_bgr = cv2.imread(frames[i], cv2.IMREAD_COLOR)
            cur_t, _, _ = to_tensor(cur_bgr)
            with torch.amp.autocast("cuda", dtype=torch.float16, enabled=(device.type == "cuda")):
                mid = model.inference(prev_t, cur_t, timestep=0.5, scale=1.0)
            save_tensor(mid, h, w, out_idx)
            out_idx += 1
            save_tensor(cur_t, h, w, out_idx)
            out_idx += 1
            prev_t = cur_t
            if i % 10 == 0 or i + 1 == len(frames):
                pct = min(80, 35 + int((i / max(1, len(frames) - 1)) * 45))
                print(f"PROGRESS {pct}", flush=True)

    if torch.cuda.is_available():
        print(f"PEAK_VRAM_MB={torch.cuda.max_memory_allocated() / (1024 * 1024):.0f}", flush=True)
        torch.cuda.empty_cache()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
