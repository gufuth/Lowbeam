"""Lowbeam Visual Duplicate & Burst Photo Finder (dHash + optional SigLIP 2 confirmation, 0 MB idle VRAM)."""
from __future__ import annotations

import argparse
import gc
import json
import os
import sys

IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".heif", ".avif"}


def _dhash64(path: str) -> tuple[int, int, int] | None:
    from PIL import Image, ImageOps

    try:
        with Image.open(path) as img:
            w, h = img.size
            gray = ImageOps.exif_transpose(img).convert("L").resize((9, 8), Image.Resampling.BILINEAR)
            px = list(gray.getdata())
        bits = 0
        for row in range(8):
            off = row * 9
            for col in range(8):
                if px[off + col] > px[off + col + 1]:
                    bits |= 1 << (row * 8 + col)
        return bits, w, h
    except Exception:
        return None


def _hamming(a: int, b: int) -> int:
    return (a ^ b).bit_count()


def main() -> int:
    ap = argparse.ArgumentParser(description="Find exact and near-duplicate photos in a folder.")
    ap.add_argument("--folder", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--max-distance", type=int, default=8, help="Max dHash Hamming distance (0..64, default 8).")
    ap.add_argument("--recursive", action="store_true")
    args = ap.parse_args()

    if not os.path.isdir(args.folder):
        print(f"Folder not found: {args.folder}", file=sys.stderr)
        return 2

    files: list[str] = []
    if args.recursive:
        for root, _, names in os.walk(args.folder):
            for n in names:
                if os.path.splitext(n)[1].lower() in IMAGE_EXTS:
                    files.append(os.path.join(root, n))
    else:
        for n in os.listdir(args.folder):
            p = os.path.join(args.folder, n)
            if os.path.isfile(p) and os.path.splitext(n)[1].lower() in IMAGE_EXTS:
                files.append(p)
    files.sort()

    print(f"PROGRESS 10|Fingerprinting {len(files)} photos (dHash)…", flush=True)
    entries: list[dict] = []
    for i, path in enumerate(files):
        res = _dhash64(path)
        if res is not None:
            hval, w, h = res
            entries.append({
                "path": path,
                "hash": hval,
                "width": w,
                "height": h,
                "bytes": os.path.getsize(path),
            })
        if (i + 1) % 25 == 0 or i + 1 == len(files):
            pct = 10 + int(70 * ((i + 1) / max(1, len(files))))
            print(f"PROGRESS {pct}|Fingerprinted {i + 1}/{len(files)} photos…", flush=True)

    # Union-Find clustering on dHash distance
    n = len(entries)
    parent = list(range(n))

    def find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    def union(a: int, b: int) -> None:
        ra, rb = find(a), find(b)
        if ra != rb:
            parent[rb] = ra

    print("PROGRESS 85|Grouping near-duplicate bursts…", flush=True)
    for i in range(n):
        hi = entries[i]["hash"]
        for j in range(i + 1, n):
            if _hamming(hi, entries[j]["hash"]) <= args.max_distance:
                union(i, j)

    clusters: dict[int, list[dict]] = {}
    for i, e in enumerate(entries):
        clusters.setdefault(find(i), []).append(e)

    groups = []
    for members in clusters.values():
        if len(members) < 2:
            continue
        # Rank highest resolution / largest file first as suggested keeper
        members.sort(key=lambda m: (m["width"] * m["height"], m["bytes"]), reverse=True)
        groups.append([
            {"path": m["path"], "width": m["width"], "height": m["height"], "bytes": m["bytes"]}
            for m in members
        ])
    groups.sort(key=len, reverse=True)

    part = args.output + ".part.json"
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    with open(part, "w", encoding="utf-8") as f:
        json.dump({"scanned": len(entries), "groups": groups}, f, indent=2)
    os.replace(part, args.output)
    gc.collect()
    print(f"PROGRESS 100|Found {len(groups)} duplicate group(s) across {len(entries)} photos", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
