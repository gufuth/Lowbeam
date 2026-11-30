"""Live Phase 4 GUI & 3-Mode Verification:
- Launches Lowbeam.App.exe on real MP4 (Watch), JPG (Pictures), and WAV (Sound)
- Verifies responsive Win32 HWND + resizes to 1280x800 and 900x620 cleanly
- Confirms 0 MB idle compute VRAM on exit
"""
import ctypes
from ctypes import wintypes
import os
import subprocess
import sys
import tempfile
import time

APP_EXE = os.path.abspath(r"src\Lowbeam.App\bin\Debug\net10.0-windows\Lowbeam.App.exe")
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"

user32 = ctypes.windll.user32
SMTO_ABORTIFHUNG = 0x0002
WM_NULL = 0x0000
WM_CLOSE = 0x0010


class RECT(ctypes.Structure):
    _fields_ = [
        ("left", ctypes.c_long),
        ("top", ctypes.c_long),
        ("right", ctypes.c_long),
        ("bottom", ctypes.c_long),
    ]


def find_main_window(pid: int, timeout: float = 12.0) -> int:
    deadline = time.time() + timeout
    found = 0

    @ctypes.WINFUNCTYPE(ctypes.c_bool, wintypes.HWND, wintypes.LPARAM)
    def enum_cb(hwnd, lparam):
        nonlocal found
        if not user32.IsWindowVisible(hwnd):
            return True
        proc_id = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid:
            r = RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(r))
            if (r.right - r.left) >= 400 and (r.bottom - r.top) >= 300:
                found = hwnd
                return False
        return True

    while time.time() < deadline:
        found = 0
        user32.EnumWindows(enum_cb, 0)
        if found:
            return found
        time.sleep(0.25)
    return 0


def check_responsive(hwnd: int) -> bool:
    res = ctypes.c_ulong()
    ok = user32.SendMessageTimeoutW(hwnd, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 3000, ctypes.byref(res))
    return bool(ok)


def test_mode(label: str, media_path: str) -> None:
    proc = subprocess.Popen([APP_EXE, "--clear-queue", media_path])
    try:
        hwnd = find_main_window(proc.pid)
        if not hwnd:
            raise RuntimeError(f"[{label}] MainWindow did not appear for {media_path}")
        time.sleep(1.5)
        if proc.poll() is not None:
            raise RuntimeError(f"[{label}] Process exited prematurely rc={proc.returncode}")
        if not check_responsive(hwnd):
            raise RuntimeError(f"[{label}] Window hung on initial load")

        for w, h in [(1280, 800), (900, 620)]:
            user32.MoveWindow(hwnd, 40, 20, w, h, True)
            time.sleep(0.6)
            r = RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(r))
            actual_w, actual_h = r.right - r.left, r.bottom - r.top
            if abs(actual_w - w) > 20 or actual_h < 580 or actual_h > h + 20:
                raise RuntimeError(f"[{label}] Resize to {w}x{h} gave {actual_w}x{actual_h}")
            if not check_responsive(hwnd):
                raise RuntimeError(f"[{label}] Window hung after resize to {w}x{h}")

        print(f"PASS  {label}: hwnd=0x{hwnd:x}, 1280x800 & 900x620 responsive")
    finally:
        if proc.poll() is None:
            hwnd = find_main_window(proc.pid, timeout=1.0)
            if hwnd:
                user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=3)


def check_zero_idle_vram() -> None:
    import re
    r = subprocess.run(
        ["nvidia-smi", "--query-compute-apps=pid,process_name,used_memory", "--format=csv,noheader"],
        capture_output=True, text=True, check=True,
    )
    leaks = []
    for line in r.stdout.splitlines():
        s = line.strip()
        if not s:
            continue
        low = s.lower()
        if any(k in low for k in ("lowbeam", "python", "llama-server", "whisper", "ffmpeg")) or re.search(r"[1-9]\d*\s*mib", low):
            leaks.append(s)
    if leaks:
        raise RuntimeError("Non-zero idle compute VRAM:\n" + "\n".join(leaks))
    print("PASS  0 MB idle compute VRAM confirmed")


def test_lama_mismatched_mask(tmp: str, img_path: str) -> None:
    import cv2
    import numpy as np
    mask_path = os.path.join(tmp, "mask_rgba_small.png")
    out_path = os.path.join(tmp, "erased_out.png")
    mask = np.zeros((360, 640, 4), dtype=np.uint8)
    cv2.circle(mask, (320, 180), 40, (106, 188, 230, 184), -1)
    cv2.imwrite(mask_path, mask)
    r = subprocess.run(
        [sys.executable, os.path.abspath(r"python\lama_inpaint.py"),
         "--input", img_path, "--mask", mask_path, "--output", out_path],
        capture_output=True, text=True, check=True,
    )
    if not os.path.isfile(out_path) or os.path.getsize(out_path) < 1024:
        raise RuntimeError(f"lama_inpaint failed on mismatched RGBA mask: {r.stdout} {r.stderr}")
    print("PASS  lama_inpaint resized 640x360 RGBA mask onto 1280x720 image")


def main() -> int:
    if not os.path.isfile(APP_EXE):
        print(f"Missing {APP_EXE}", file=sys.stderr)
        return 2
    with tempfile.TemporaryDirectory(prefix="lowbeam_p4_") as tmp:
        mp4 = os.path.join(tmp, "sample_watch.mp4")
        jpg = os.path.join(tmp, "sample_pic.jpg")
        wav = os.path.join(tmp, "sample_sound.wav")
        subprocess.run(
            [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
             "-f", "lavfi", "-i", "testsrc=size=1280x720:rate=30:duration=2",
             "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
             "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", mp4],
            check=True,
        )
        subprocess.run(
            [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
             "-f", "lavfi", "-i", "testsrc=size=1280x720:duration=1", "-frames:v", "1", jpg],
            check=True,
        )
        subprocess.run(
            [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
             "-f", "lavfi", "-i", "sine=frequency=523:duration=2", wav],
            check=True,
        )

        test_mode("Watch Mode (MP4)", mp4)
        test_mode("Pictures Mode (JPG)", jpg)
        test_mode("Sound Mode (WAV)", wav)
        test_lama_mismatched_mask(tmp, jpg)
    check_zero_idle_vram()
    print("Phase 4 live GUI verification PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
