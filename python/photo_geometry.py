"""Lowbeam Pictures Mode geometry & CPU exposure fusion (0 MB GPU VRAM).

Modes:
  - auto-straighten: OpenCV Canny + Hough line horizon detection + rotation + inscribed auto-crop
  - crop: exact pixel or normalized crop + optional arbitrary angle straighten
  - fuse: OpenCV cv2.createMergeMertens() exposure fusion for 2+ bracketed exposures
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys


def _detect_horizon_angle(bgr) -> float:
    import cv2
    import numpy as np

    h, w = bgr.shape[:2]
    scale = min(1.0, 1024.0 / max(h, w))
    small = cv2.resize(bgr, (int(w * scale), int(h * scale))) if scale < 1.0 else bgr
    gray = cv2.cvtColor(small, cv2.COLOR_BGR2GRAY)
    blur = cv2.GaussianBlur(gray, (5, 5), 0)
    edges = cv2.Canny(blur, 50, 150, apertureSize=3)
    min_len = max(40, int(min(small.shape[:2]) * 0.14))
    lines = cv2.HoughLinesP(edges, 1, np.pi / 180.0, threshold=60, minLineLength=min_len, maxLineGap=15)
    if lines is None:
        return 0.0

    angles: list[tuple[float, float]] = []
    for line in lines[:, 0]:
        x1, y1, x2, y2 = line
        dx = float(x2 - x1)
        dy = float(y2 - y1)
        length = math.hypot(dx, dy)
        if length < min_len:
            continue
        deg = math.degrees(math.atan2(dy, dx))
        # Normalize near-horizontal (-15..+15) or near-vertical (75..105 -> -15..+15)
        if -15.0 <= deg <= 15.0:
            angles.append((deg, length))
        elif 75.0 <= deg <= 105.0:
            angles.append((deg - 90.0, length))
        elif -105.0 <= deg <= -75.0:
            angles.append((deg + 90.0, length))

    if not angles:
        return 0.0
    # Weighted median to resist outliers
    angles.sort(key=lambda t: t[0])
    total_w = sum(w_ for _, w_ in angles)
    acc = 0.0
    for deg, w_ in angles:
        acc += w_
        if acc >= total_w * 0.5:
            return round(deg, 2)
    return 0.0


def _rotate_and_inscribe(bgr, angle_deg: float):
    import cv2

    if abs(angle_deg) < 0.08:
        return bgr
    h, w = bgr.shape[:2]
    cx, cy = w / 2.0, h / 2.0
    mat = cv2.getRotationMatrix2D((cx, cy), angle_deg, 1.0)
    rot = cv2.warpAffine(bgr, mat, (w, h), flags=cv2.INTER_CUBIC, borderMode=cv2.BORDER_REPLICATE)

    # Largest axis-aligned inscribed rectangle after rotation
    rad = math.radians(abs(angle_deg))
    sin_a, cos_a = math.sin(rad), math.cos(rad)
    w_long, h_short = (w, h) if w >= h else (h, w)
    if h_short <= 2.0 * sin_a * cos_a * w_long or abs(sin_a - cos_a) < 1e-6:
        x = 0.5 * h_short
        wr = x / max(sin_a, 1e-6) if w >= h else x / max(cos_a, 1e-6)
        hr = x / max(cos_a, 1e-6) if w >= h else x / max(sin_a, 1e-6)
    else:
        cos_2a = cos_a * cos_a - sin_a * sin_a
        wr = (w * cos_a - h * sin_a) / cos_2a
        hr = (h * cos_a - w * sin_a) / cos_2a

    cw = max(16, min(w, int(math.floor(wr))))
    ch = max(16, min(h, int(math.floor(hr))))
    x0 = max(0, (w - cw) // 2)
    y0 = max(0, (h - ch) // 2)
    return rot[y0 : y0 + ch, x0 : x0 + cw]


def _save_atomic_preserve_exif(bgr, out_path: str, exif_source: str | None = None) -> None:
    import cv2
    from PIL import Image

    ext = os.path.splitext(out_path)[1].lower() or ".png"
    part = out_path + ".part" + ext
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
    pil_img = Image.fromarray(rgb)
    save_kwargs: dict = {}
    if exif_source and os.path.isfile(exif_source):
        try:
            with Image.open(exif_source) as orig:
                if "exif" in orig.info and ext in (".jpg", ".jpeg", ".webp", ".tif", ".tiff"):
                    save_kwargs["exif"] = orig.info["exif"]
                if "icc_profile" in orig.info:
                    save_kwargs["icc_profile"] = orig.info["icc_profile"]
        except Exception:
            pass
    if ext in (".jpg", ".jpeg"):
        save_kwargs["quality"] = 95
        save_kwargs["subsampling"] = 0
    elif ext == ".webp":
        save_kwargs["quality"] = 94
    try:
        pil_img.save(part, **save_kwargs)
        os.replace(part, out_path)
    finally:
        if os.path.isfile(part):
            try:
                os.remove(part)
            except OSError:
                pass


def main() -> int:
    ap = argparse.ArgumentParser(description="Lowbeam photo geometry & Mertens exposure fusion.")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_det = sub.add_parser("detect-angle")
    p_det.add_argument("--input", required=True)

    p_str = sub.add_parser("straighten")
    p_str.add_argument("--input", required=True)
    p_str.add_argument("--output", required=True)
    p_str.add_argument("--angle", type=float, default=None, help="Explicit angle in degrees; omit to auto-detect.")

    p_crop = sub.add_parser("crop")
    p_crop.add_argument("--input", required=True)
    p_crop.add_argument("--output", required=True)
    p_crop.add_argument("--x", type=float, required=True, help="Normalized 0..1 left")
    p_crop.add_argument("--y", type=float, required=True, help="Normalized 0..1 top")
    p_crop.add_argument("--w", type=float, required=True, help="Normalized 0..1 width")
    p_crop.add_argument("--h", type=float, required=True, help="Normalized 0..1 height")
    p_crop.add_argument("--angle", type=float, default=0.0)

    p_fuse = sub.add_parser("fuse")
    p_fuse.add_argument("--inputs", nargs="+", required=True)
    p_fuse.add_argument("--output", required=True)

    args = ap.parse_args()
    import cv2
    import numpy as np

    if args.cmd == "detect-angle":
        bgr = cv2.imread(args.input, cv2.IMREAD_COLOR)
        if bgr is None:
            print("Could not decode image.", file=sys.stderr)
            return 2
        deg = _detect_horizon_angle(bgr)
        print(json.dumps({"angle_deg": deg}))
        return 0

    if args.cmd == "straighten":
        print("PROGRESS 20|Analyzing horizon lines…", flush=True)
        bgr = cv2.imread(args.input, cv2.IMREAD_COLOR)
        if bgr is None:
            print("Could not decode image.", file=sys.stderr)
            return 2
        deg = _detect_horizon_angle(bgr) if args.angle is None else float(args.angle)
        print(f"PROGRESS 65|Straightening by {deg:+.2f}°…", flush=True)
        out = _rotate_and_inscribe(bgr, deg)
        _save_atomic_preserve_exif(out, args.output, exif_source=args.input)
        print(f"ANGLE|{deg:.2f}", flush=True)
        print("PROGRESS 100|Done", flush=True)
        return 0

    if args.cmd == "crop":
        print("PROGRESS 25|Applying crop & straighten…", flush=True)
        bgr = cv2.imread(args.input, cv2.IMREAD_COLOR)
        if bgr is None:
            print("Could not decode image.", file=sys.stderr)
            return 2
        if abs(args.angle) >= 0.08:
            bgr = _rotate_and_inscribe(bgr, args.angle)
        h, w = bgr.shape[:2]
        x0 = max(0, min(w - 2, int(round(args.x * w))))
        y0 = max(0, min(h - 2, int(round(args.y * h))))
        cw = max(2, min(w - x0, int(round(args.w * w))))
        ch = max(2, min(h - y0, int(round(args.h * h))))
        cropped = bgr[y0 : y0 + ch, x0 : x0 + cw]
        _save_atomic_preserve_exif(cropped, args.output, exif_source=args.input)
        print("PROGRESS 100|Done", flush=True)
        return 0

    if args.cmd == "fuse":
        if len(args.inputs) < 2:
            print("Select at least 2 photos for exposure fusion.", file=sys.stderr)
            return 2
        print(f"PROGRESS 15|Loading {len(args.inputs)} exposures…", flush=True)
        imgs = []
        base_shape = None
        for p in args.inputs:
            im = cv2.imread(p, cv2.IMREAD_COLOR)
            if im is None:
                continue
            if base_shape is None:
                base_shape = (im.shape[1], im.shape[0])
            elif (im.shape[1], im.shape[0]) != base_shape:
                im = cv2.resize(im, base_shape, interpolation=cv2.INTER_AREA)
            imgs.append(im)
        if len(imgs) < 2:
            print("Need at least 2 readable images.", file=sys.stderr)
            return 2
        print("PROGRESS 45|Aligning handheld exposures (MTB)…", flush=True)
        try:
            align = cv2.createAlignMTB()
            align.process(imgs, imgs)
        except Exception:
            pass
        print("PROGRESS 72|Merging highlights & shadows (Mertens fusion)…", flush=True)
        mertens = cv2.createMergeMertens()
        fused = mertens.process(imgs)
        fused_u8 = np.clip(fused * 255.0, 0, 255).astype(np.uint8)
        _save_atomic_preserve_exif(fused_u8, args.output, exif_source=args.inputs[0])
        print("PROGRESS 100|Done", flush=True)
        return 0

    return 1


if __name__ == "__main__":
    raise SystemExit(main())
