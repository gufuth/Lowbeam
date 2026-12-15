import os
import subprocess
import tempfile
import time
import cv2
import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
VISION_PY = os.path.join(ROOT, ".venv-vision", "Scripts", "python.exe")
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
DARKIR_FAST = os.path.join(ROOT, "python", "darkir_fast.py")
BIREFNET = os.path.join(ROOT, "python", "birefnet_cutout.py")
LAMA = os.path.join(ROOT, "python", "lama_inpaint.py")
RESTORMER = os.path.join(os.path.expanduser("~"), "Desktop", "PROJECT ZERO", "tools", "enhance_wrappers", "restormer.py")


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="lowbeam_p3_") as work:
        dark_mp4 = os.path.join(work, "dark_1080p.mp4")
        dark_out = os.path.join(work, "dark_out.mp4")
        still_png = os.path.join(work, "still.png")

        # 2s 1080p darkened clip with audio
        subprocess.run([
            FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-vf", "eq=brightness=-0.45:contrast=0.8",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", dark_mp4,
        ], check=True)
        subprocess.run([FFMPEG, "-hide_banner", "-loglevel", "error", "-y", "-i", dark_mp4, "-frames:v", "1", still_png], check=True)

        print("=== TEST 1: Optimized DarkIR (pipes + BF16 + NVENC) ===")
        t0 = time.perf_counter()
        r1 = subprocess.run([VISION_PY, DARKIR_FAST, dark_mp4, dark_out], capture_output=True, text=True)
        dt = time.perf_counter() - t0
        print(r1.stdout.strip())
        if r1.returncode != 0:
            print(r1.stderr)
            raise RuntimeError("darkir_fast.py failed")
        assert os.path.exists(dark_out) and os.path.getsize(dark_out) > 20_000
        print(f"DarkIR 2s 1080p elapsed={dt:.2f}s: PASS")

        print("\n=== TEST 2: Background Removal (birefnet_cutout.py) ===")
        cut_out = os.path.join(work, "cutout.png")
        r2 = subprocess.run([VISION_PY, BIREFNET, "--input", still_png, "--output", cut_out], capture_output=True, text=True)
        print(r2.stdout.strip())
        if r2.returncode != 0:
            print(r2.stderr)
            raise RuntimeError("birefnet_cutout.py failed")
        with Image.open(cut_out) as im:
            assert im.mode == "RGBA" and im.size == (1920, 1080)
        print("Cutout RGBA 1920x1080: PASS")

        print("\n=== TEST 3: Restormer Real_Denoising & Motion_Deblurring ===")
        small_still = os.path.join(work, "small.png")
        Image.open(still_png).resize((640, 360)).save(small_still)
        for task in ("Real_Denoising", "Motion_Deblurring"):
            out_r = os.path.join(work, f"restormer_{task}.png")
            r3 = subprocess.run([VISION_PY, RESTORMER, "--input", small_still, "--output", out_r, "--task", task], capture_output=True, text=True)
            print(f"{task}: {r3.stdout.strip()}")
            if r3.returncode != 0:
                print(r3.stderr)
                raise RuntimeError(f"Restormer {task} failed")
        print("Restormer both tasks: PASS")

        print("\n=== TEST 4: LaMa Inpaint & Spandrel Import ===")
        mask_png = os.path.join(work, "mask.png")
        m = np.zeros((360, 640), dtype=np.uint8)
        m[100:180, 200:320] = 255
        cv2.imwrite(mask_png, m)
        lama_out = os.path.join(work, "lama_out.png")
        r4 = subprocess.run([VISION_PY, LAMA, "--input", small_still, "--mask", mask_png, "--output", lama_out], capture_output=True, text=True)
        print(r4.stdout.strip())
        assert r4.returncode == 0 and os.path.exists(lama_out)
        r5 = subprocess.run([VISION_PY, "-c", "import spandrel; print('spandrel=PASS')"], capture_output=True, text=True, check=True)
        print(r5.stdout.strip())

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
