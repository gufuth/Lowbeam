"""ProPainter local GPU video object erasure (wrapper around tools/propainter).
Extracts a bounded clip, normalizes/resizes the user mask, runs inference_propainter.py,
and muxes the original audio track cleanly back onto the inpainted video.
"""
import argparse
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import cv2
import numpy as np

LOCAL_COMP = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lowbeam", "Components")
TOOLS_ROOT = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools")
PROPAINTER_DIR = os.path.join(LOCAL_COMP, "ProPainter") if os.path.isfile(os.path.join(LOCAL_COMP, "ProPainter", "weights", "ProPainter.pth")) else os.path.join(TOOLS_ROOT, "propainter")
_legacy_pp_py = os.path.join(TOOLS_ROOT, "propainter", "venv", "Scripts", "python.exe")
PROPAINTER_PY = _legacy_pp_py if os.path.isfile(_legacy_pp_py) else sys.executable
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE = r"C:\ffmpeg\bin\ffprobe.exe"


def _drain(pipe, bucket: list[str]) -> None:
    if pipe is None:
        return
    try:
        for line in iter(pipe.readline, ""):
            if line:
                bucket.append(line.rstrip())
    except Exception:
        pass


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--mask", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=10.0)
    ap.add_argument("--track-moving", action="store_true", help="Track a moving object across frames with SAM 2.1 Tiny before ProPainter inpainting.")
    args = ap.parse_args()

    inp = os.path.abspath(args.input)
    mask_in = os.path.abspath(args.mask)
    out_path = os.path.abspath(args.output)
    if not os.path.isfile(inp) or not os.path.isfile(mask_in):
        raise FileNotFoundError("Input video or mask file is missing.")
    if not os.path.isdir(PROPAINTER_DIR):
        raise FileNotFoundError(f"ProPainter folder not found: {PROPAINTER_DIR}")

    py_exe = PROPAINTER_PY if os.path.isfile(PROPAINTER_PY) else sys.executable
    dur = 10.0 if args.duration <= 0 else min(args.duration, 60.0)
    start = max(0.0, args.start)

    with tempfile.TemporaryDirectory(prefix="lowbeam_propainter_") as tmp:
        clip_mp4 = os.path.join(tmp, "clip.mp4")
        mask_png = os.path.join(tmp, "mask_bin.png")
        pp_out = os.path.join(tmp, "out")
        os.makedirs(pp_out, exist_ok=True)

        print("PROGRESS 10", flush=True)
        cmd_cut = [
            FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
            "-ss", f"{start:.3f}", "-i", inp, "-t", f"{dur:.3f}",
            "-vf", "scale='min(1280,iw)':-2",
            "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k", clip_mp4,
        ]
        subprocess.run(cmd_cut, check=True)

        cap = cv2.VideoCapture(clip_mp4)
        w = int(cap.get(cv2.CAP_PROP_FRAME_WIDTH))
        h = int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
        cap.release()
        if w <= 0 or h <= 0:
            raise RuntimeError("Could not read clipped video dimensions.")

        raw_mask = cv2.imread(mask_in, cv2.IMREAD_UNCHANGED)
        if raw_mask is None:
            raise RuntimeError("Could not decode mask image.")
        if raw_mask.ndim == 3 and raw_mask.shape[2] == 4:
            gray = cv2.cvtColor(raw_mask[:, :, :3], cv2.COLOR_BGR2GRAY)
            mask = np.maximum(gray, raw_mask[:, :, 3])
        elif raw_mask.ndim == 3:
            mask = cv2.cvtColor(raw_mask, cv2.COLOR_BGR2GRAY)
        else:
            mask = raw_mask
        if mask.shape[:2] != (h, w):
            mask = cv2.resize(mask, (w, h), interpolation=cv2.INTER_NEAREST)
        _, bin_mask = cv2.threshold(mask, 32, 255, cv2.THRESH_BINARY)
        cv2.imwrite(mask_png, bin_mask)

        mask_arg = mask_png
        if args.track_moving:
            sam2_script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "sam2_track.py")
            sam2_model = os.path.join(LOCAL_COMP, "Models", "SAM2", "sam2.1-hiera-tiny")
            if os.path.isfile(sam2_script) and os.path.isdir(sam2_model):
                masks_dir = os.path.join(tmp, "sam2_masks")
                os.makedirs(masks_dir, exist_ok=True)
                print("PROGRESS 18|Tracking moving object (SAM 2.1)…", flush=True)
                sam2_cmd = [
                    sys.executable, sam2_script,
                    "--video", clip_mp4,
                    "--mask", mask_png,
                    "--mask-dir", masks_dir,
                    "--model-dir", sam2_model,
                ]
                sam2_proc = subprocess.Popen(
                    sam2_cmd,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    errors="replace",
                )
                sam2_err: list[str] = []
                t_err = threading.Thread(target=_drain, args=(sam2_proc.stderr, sam2_err), daemon=True)
                t_err.start()
                try:
                    if sam2_proc.stdout is not None:
                        for sline in iter(sam2_proc.stdout.readline, ""):
                            sline = sline.strip()
                            if sline.startswith("SAM2_PROGRESS "):
                                parts = sline.split(" ", 2)
                                try:
                                    spct = float(parts[1])
                                    mapped = 18.0 + (spct / 100.0) * 22.0
                                    print(f"PROGRESS {mapped:.0f}|Tracking object ({spct:.0f}%)…", flush=True)
                                except Exception:
                                    pass
                    sam2_rc = sam2_proc.wait()
                finally:
                    if sam2_proc.poll() is None:
                        try:
                            sam2_proc.kill()
                        except OSError:
                            pass
                    t_err.join(timeout=5)
                if sam2_rc == 0 and any(f.endswith(".png") for f in os.listdir(masks_dir)):
                    mask_arg = masks_dir
                else:
                    print("PROGRESS 35|Using static mask fallback…", flush=True)

        print("PROGRESS 42|Erasing object with ProPainter…", flush=True)
        pp_cmd = [
            py_exe,
            os.path.join(PROPAINTER_DIR, "inference_propainter.py"),
            "-i", clip_mp4,
            "-m", mask_arg,
            "-o", pp_out,
            "--fp16",
            "--subvideo_length", "40",
            "--neighbor_length", "8",
            "--ref_stride", "10",
        ]
        proc = subprocess.Popen(
            pp_cmd,
            cwd=PROPAINTER_DIR,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            errors="replace",
        )
        out_lines: list[str] = []
        last_pct = 42
        import re as _re
        pct_re = _re.compile(r"(\d{1,3})%\|")
        try:
            if proc.stdout is not None:
                for raw_line in iter(proc.stdout.readline, ""):
                    line = raw_line.strip()
                    if line:
                        out_lines.append(line)
                        if len(out_lines) > 80:
                            del out_lines[:40]
                    m = pct_re.search(line)
                    if m:
                        sub = min(100, max(0, int(m.group(1))))
                        mapped = min(83, max(last_pct, 42 + int(round(sub * 0.41))))
                        if mapped > last_pct:
                            last_pct = mapped
                            print(f"PROGRESS {mapped}|Erasing object ({sub}%)…", flush=True)
            rc = proc.wait()
        finally:
            if proc.poll() is None:
                try:
                    proc.kill()
                except OSError:
                    pass
        if rc != 0:
            tail = "\n".join(out_lines[-12:])
            raise RuntimeError(f"ProPainter failed (rc={rc}): {tail}")

        inpaint_mp4 = os.path.join(pp_out, "clip", "inpaint_out.mp4")
        if not os.path.isfile(inpaint_mp4):
            for root, _, files in os.walk(pp_out):
                if "inpaint_out.mp4" in files:
                    inpaint_mp4 = os.path.join(root, "inpaint_out.mp4")
                    break
        if not os.path.isfile(inpaint_mp4):
            raise RuntimeError("ProPainter did not produce inpaint_out.mp4.")

        print("PROGRESS 85|Muxing final video…", flush=True)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        tmp_out = out_path + ".part.mp4"
        try:
            mux_cmd = [
                FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
                "-i", inpaint_mp4, "-i", clip_mp4,
                "-map", "0:v:0", "-map", "1:a?",
                "-c:v", "libx264", "-crf", "18", "-preset", "fast", "-pix_fmt", "yuv420p",
                "-c:a", "copy", "-movflags", "+faststart", tmp_out,
            ]
            subprocess.run(mux_cmd, check=True)
            shutil.move(tmp_out, out_path)
        finally:
            if os.path.exists(tmp_out):
                try:
                    os.remove(tmp_out)
                except OSError:
                    pass
        print("PROGRESS 100|Done", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
