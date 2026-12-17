"""Decode camera RAW files (.dng/.cr2/.cr3/.nef/.arw/.raf/.orf/.rw2) to PNG for Pictures Mode."""
from __future__ import annotations

import argparse
import os
import cv2
import rawpy


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--max-width", type=int, default=0)
    args = ap.parse_args()

    with rawpy.imread(args.input) as raw:
        rgb = raw.postprocess(use_camera_wb=True, no_auto_bright=False, output_bps=8)

    if args.max_width > 0 and rgb.shape[1] > args.max_width:
        scale = args.max_width / float(rgb.shape[1])
        new_h = max(1, int(round(rgb.shape[0] * scale)))
        rgb = cv2.resize(rgb, (args.max_width, new_h), interpolation=cv2.INTER_AREA)

    bgr = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    if not cv2.imwrite(args.output, bgr):
        raise RuntimeError(f"Failed writing decoded RAW PNG to {args.output}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
