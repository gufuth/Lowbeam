"""FastDVDnet 5-frame temporal video denoiser (no-ghosting grain/noise removal) for Lowbeam.

Runs in .venv-vision (CUDA PyTorch), loads official m-tassano/fastdvdnet weights with strict=True,
processes 5-frame sliding windows, emits PROGRESS=, and frees all GPU memory on exit.
"""
from __future__ import annotations

import argparse
import gc
import glob
import os

import cv2
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F


class CvBlock(nn.Module):
    def __init__(self, in_ch: int, out_ch: int) -> None:
        super().__init__()
        self.convblock = nn.Sequential(
            nn.Conv2d(in_ch, out_ch, kernel_size=3, padding=1, bias=False),
            nn.BatchNorm2d(out_ch),
            nn.ReLU(inplace=True),
            nn.Conv2d(out_ch, out_ch, kernel_size=3, padding=1, bias=False),
            nn.BatchNorm2d(out_ch),
            nn.ReLU(inplace=True),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.convblock(x)


class InputCvBlock(nn.Module):
    def __init__(self, num_in_frames: int, out_ch: int) -> None:
        super().__init__()
        self.interm_ch = 30
        self.convblock = nn.Sequential(
            nn.Conv2d(num_in_frames * (3 + 1), num_in_frames * self.interm_ch, kernel_size=3, padding=1, groups=num_in_frames, bias=False),
            nn.BatchNorm2d(num_in_frames * self.interm_ch),
            nn.ReLU(inplace=True),
            nn.Conv2d(num_in_frames * self.interm_ch, out_ch, kernel_size=3, padding=1, bias=False),
            nn.BatchNorm2d(out_ch),
            nn.ReLU(inplace=True),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.convblock(x)


class DownBlock(nn.Module):
    def __init__(self, in_ch: int, out_ch: int) -> None:
        super().__init__()
        self.convblock = nn.Sequential(
            nn.Conv2d(in_ch, out_ch, kernel_size=3, stride=2, padding=1, bias=False),
            nn.BatchNorm2d(out_ch),
            nn.ReLU(inplace=True),
            CvBlock(out_ch, out_ch),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.convblock(x)


class UpBlock(nn.Module):
    def __init__(self, in_ch: int, out_ch: int) -> None:
        super().__init__()
        self.convblock = nn.Sequential(
            CvBlock(in_ch, in_ch),
            nn.Conv2d(in_ch, out_ch * 4, kernel_size=3, padding=1, bias=False),
            nn.PixelShuffle(2),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.convblock(x)


class OutputCvBlock(nn.Module):
    def __init__(self, in_ch: int, out_ch: int) -> None:
        super().__init__()
        self.convblock = nn.Sequential(
            nn.Conv2d(in_ch, in_ch, kernel_size=3, padding=1, bias=False),
            nn.BatchNorm2d(in_ch),
            nn.ReLU(inplace=True),
            nn.Conv2d(in_ch, out_ch, kernel_size=3, padding=1, bias=False),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.convblock(x)


class DenBlock(nn.Module):
    def __init__(self, num_input_frames: int = 3) -> None:
        super().__init__()
        self.chs_lyr0 = 32
        self.chs_lyr1 = 64
        self.chs_lyr2 = 128

        self.inc = InputCvBlock(num_in_frames=num_input_frames, out_ch=self.chs_lyr0)
        self.downc0 = DownBlock(in_ch=self.chs_lyr0, out_ch=self.chs_lyr1)
        self.downc1 = DownBlock(in_ch=self.chs_lyr1, out_ch=self.chs_lyr2)
        self.upc2 = UpBlock(in_ch=self.chs_lyr2, out_ch=self.chs_lyr1)
        self.upc1 = UpBlock(in_ch=self.chs_lyr1, out_ch=self.chs_lyr0)
        self.outc = OutputCvBlock(in_ch=self.chs_lyr0, out_ch=3)

    @staticmethod
    def _interleave(frames: torch.Tensor, noise_map: torch.Tensor) -> torch.Tensor:
        # Interleave each RGB frame with the noise map so grouped conv sees [R,G,B,noise] per frame.
        b, c, h, w = frames.shape
        n = c // 3
        parts = []
        for i in range(n):
            parts.append(frames[:, i * 3 : (i + 1) * 3])
            parts.append(noise_map)
        return torch.cat(parts, dim=1)

    def forward(self, in0: torch.Tensor, in1: torch.Tensor, in2: torch.Tensor, noise_map: torch.Tensor) -> torch.Tensor:
        x0 = self.inc(self._interleave(torch.cat((in0, in1, in2), dim=1), noise_map))
        x1 = self.downc0(x0)
        x2 = self.downc1(x1)
        x2 = self.upc2(x2)
        x1 = self.upc1(x1 + x2)
        x = self.outc(x0 + x1)
        return in1 - x


class FastDVDnet(nn.Module):
    def __init__(self, num_input_frames: int = 5) -> None:
        super().__init__()
        self.num_input_frames = num_input_frames
        self.temp1 = DenBlock(num_input_frames=3)
        self.temp2 = DenBlock(num_input_frames=3)

    def forward(self, x: torch.Tensor, noise_map: torch.Tensor) -> torch.Tensor:
        f0, f1, f2, f3, f4 = (x[:, 0:3], x[:, 3:6], x[:, 6:9], x[:, 9:12], x[:, 12:15])
        d0 = self.temp1(f0, f1, f2, noise_map)
        d1 = self.temp1(f1, f2, f3, noise_map)
        d2 = self.temp1(f2, f3, f4, noise_map)
        return self.temp2(d0, d1, d2, noise_map)


def _load_rgb_tensor(path: str, device: torch.device) -> torch.Tensor:
    bgr = cv2.imread(path, cv2.IMREAD_COLOR)
    if bgr is None:
        raise RuntimeError(f"Could not read frame: {path}")
    rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
    return torch.from_numpy(rgb).permute(2, 0, 1).unsqueeze(0).to(device)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input-dir", required=True)
    ap.add_argument("--output-dir", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--sigma", type=float, default=22.0)
    args = ap.parse_args()

    frames = sorted(glob.glob(os.path.join(args.input_dir, "*.png")))
    if not frames:
        raise RuntimeError(f"No PNG frames found in {args.input_dir}")
    os.makedirs(args.output_dir, exist_ok=True)

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = None
    try:
        model = FastDVDnet(num_input_frames=5)
        sd = torch.load(args.model, map_location="cpu", weights_only=True)
        cleaned_sd = {k.removeprefix("module."): v for k, v in sd.items()}
        model.load_state_dict(cleaned_sd, strict=True)
        model = model.to(device).eval()

        sigma_norm = float(np.clip(args.sigma, 2.0, 55.0)) / 255.0
        n = len(frames)
        cache: dict[int, torch.Tensor] = {}

        def get_frame(idx: int) -> torch.Tensor:
            clamped = max(0, min(n - 1, idx))
            if clamped not in cache:
                cache[clamped] = _load_rgb_tensor(frames[clamped], device)
            return cache[clamped]

        with torch.inference_mode():
            for i, path in enumerate(frames):
                win = [get_frame(i + off) for off in (-2, -1, 0, 1, 2)]
                x = torch.cat(win, dim=1)
                _, _, h, w = x.shape
                pad_h = (4 - h % 4) % 4
                pad_w = (4 - w % 4) % 4
                if pad_h or pad_w:
                    x = F.pad(x, (0, pad_w, 0, pad_h), mode="reflect")
                noise_map = torch.full((1, 1, x.shape[2], x.shape[3]), sigma_norm, device=device, dtype=x.dtype)
                out = model(x, noise_map)
                if pad_h or pad_w:
                    out = out[:, :, :h, :w]
                out_np = (out.squeeze(0).clamp(0.0, 1.0).permute(1, 2, 0).cpu().numpy() * 255.0 + 0.5).astype(np.uint8)
                bgr_out = cv2.cvtColor(out_np, cv2.COLOR_RGB2BGR)
                cv2.imwrite(os.path.join(args.output_dir, os.path.basename(path)), bgr_out)

                # Evict frames no longer needed in the sliding window.
                old = i - 3
                if old >= 0 and old in cache:
                    del cache[old]

                pct = int(((i + 1) / n) * 100)
                print(f"PROGRESS={pct}", flush=True)
        return 0
    finally:
        if model is not None:
            del model
        gc.collect()
        if torch.cuda.is_available():
            torch.cuda.empty_cache()


if __name__ == "__main__":
    raise SystemExit(main())
