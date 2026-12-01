"""Live Phase 5 Verification:
1. ProPainter video object erasure (propainter_erase.py) on real synthesized MP4+audio+mask
2. SigLIP 2 local semantic scene search (siglip2_scene_search.py) on real 3-color MP4
3. Resemble Enhance studio voice restoration (resemble_voice.py) on real WAV
4. Deployed cutover check (%LOCALAPPDATA%/Programs/Lowbeam/Lowbeam.App.exe + Open With registry + v1 backup)
5. Zero idle compute VRAM confirmation via nvidia-smi
"""
import ctypes
from ctypes import wintypes
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import winreg
import cv2
import numpy as np

FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"
FFPROBE = r"C:\ffmpeg\bin\ffprobe.exe"
DEPLOYED_EXE = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "Lowbeam", "Lowbeam.App.exe")
BACKUP_EXE = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "Lowbeam_v1_backup", "PotPlayerStudio.App.exe")
VISION_PY = os.path.abspath(r".venv-vision\Scripts\python.exe")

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


def check_zero_idle_vram() -> None:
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
        if any(k in low for k in ("lowbeam", "python", "llama-server", "whisper", "ffmpeg", "resemble")) or re.search(r"[1-9]\d*\s*mib", low):
            leaks.append(s)
    if leaks:
        raise RuntimeError("Non-zero idle compute VRAM:\n" + "\n".join(leaks))
    print("PASS  0 MB idle compute VRAM confirmed")


def test_propainter(tmp: str) -> None:
    inp = os.path.join(tmp, "pp_in.mp4")
    mask = os.path.join(tmp, "pp_mask.png")
    out = os.path.join(tmp, "pp_out.mp4")

    subprocess.run(
        [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", "color=c=navy:s=640x360:r=15:d=1.2",
         "-f", "lavfi", "-i", "sine=frequency=440:duration=1.2",
         "-vf", "drawbox=x=260:y=120:w=120:h=120:color=white:t=fill",
         "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", inp],
        check=True,
    )
    m = np.zeros((360, 640), dtype=np.uint8)
    m[115:245, 255:385] = 255
    cv2.imwrite(mask, m)

    r = subprocess.run(
        [VISION_PY, os.path.abspath(r"python\propainter_erase.py"),
         "--input", inp, "--mask", mask, "--output", out, "--start", "0", "--duration", "1.2"],
        capture_output=True, text=True, check=True,
    )
    if not os.path.isfile(out) or os.path.getsize(out) < 2048:
        raise RuntimeError(f"ProPainter output missing/small: {r.stdout} {r.stderr}")
    print("PASS  ProPainter video object erase (MP4+audio)")


def test_siglip2(tmp: str) -> None:
    vid = os.path.join(tmp, "siglip_3scene.mp4")
    cdir = os.path.join(tmp, "siglip_cache")
    subprocess.run(
        [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", "color=c=blue:s=384x384:r=10:d=2",
         "-f", "lavfi", "-i", "color=c=red:s=384x384:r=10:d=2",
         "-f", "lavfi", "-i", "color=c=green:s=384x384:r=10:d=2",
         "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]",
         "-map", "[v]", "-c:v", "libx264", "-pix_fmt", "yuv420p", vid],
        check=True,
    )
    r = subprocess.run(
        [VISION_PY, os.path.abspath(r"python\siglip2_scene_search.py"),
         "--video", vid, "--query", "bright solid red color screen", "--top-k", "3", "--interval", "1.0", "--cache-dir", cdir],
        capture_output=True, text=True, check=True,
    )
    results = None
    for line in r.stdout.splitlines():
        if line.startswith("RESULTS_JSON="):
            results = json.loads(line[len("RESULTS_JSON="):])
    if not results or not isinstance(results, list):
        raise RuntimeError(f"SigLIP 2 did not emit RESULTS_JSON: {r.stdout} {r.stderr}")
    top_ms = results[0]["time_ms"]
    if not (1500 <= top_ms <= 4500):
        raise RuntimeError(f"Expected red segment (~2000-3000ms) top-ranked, got {results}")
    print(f"PASS  SigLIP 2 local semantic search (top={top_ms}ms score={results[0]['score']})")


def test_resemble(tmp: str) -> None:
    wav_in = os.path.join(tmp, "speech_noisy.wav")
    wav_out = os.path.join(tmp, "speech_restored.wav")
    subprocess.run(
        [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", "sine=frequency=280:duration=1.5", wav_in],
        check=True,
    )
    r = subprocess.run(
        [VISION_PY, os.path.abspath(r"python\resemble_voice.py"),
         "--input", wav_in, "--output", wav_out],
        capture_output=True, text=True, check=True,
    )
    if not os.path.isfile(wav_out) or os.path.getsize(wav_out) < 4096:
        raise RuntimeError(f"Resemble Enhance output missing: {r.stdout} {r.stderr}")
    print("PASS  Resemble Enhance studio voice restore")


def test_deployed_cutover(tmp: str) -> None:
    if not os.path.isfile(DEPLOYED_EXE):
        raise RuntimeError(f"Deployed Lowbeam.App.exe missing at {DEPLOYED_EXE}")
    if not os.path.isfile(BACKUP_EXE):
        raise RuntimeError(f"v1 backup missing at {BACKUP_EXE}")

    sample_mp4 = os.path.join(tmp, "deployed_check.mp4")
    subprocess.run(
        [FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", "testsrc=size=640x360:rate=15:duration=1.5",
         "-c:v", "libx264", "-pix_fmt", "yuv420p", sample_mp4],
        check=True,
    )

    proc = subprocess.Popen([DEPLOYED_EXE, "--clear-queue", sample_mp4])
    try:
        hwnd = find_main_window(proc.pid)
        if not hwnd:
            raise RuntimeError("Deployed Lowbeam.App.exe window did not appear")
        time.sleep(1.5)
        res = ctypes.c_ulong()
        ok = user32.SendMessageTimeoutW(hwnd, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 3000, ctypes.byref(res))
        if not ok:
            raise RuntimeError("Deployed Lowbeam.App.exe window hung")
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

    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Classes\Lowbeam.Media\shell\open\command") as k:
        cmd_val, _ = winreg.QueryValueEx(k, "")
    if DEPLOYED_EXE.lower() not in cmd_val.lower():
        raise RuntimeError(f"Registry Open With command did not point to deployed Lowbeam: {cmd_val}")
    print(f"PASS  Deployed cutover verified ({DEPLOYED_EXE}), Open With registered, v1 backup intact")


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="lowbeam_p5_") as tmp:
        test_propainter(tmp)
        test_siglip2(tmp)
        test_resemble(tmp)
        test_deployed_cutover(tmp)
    check_zero_idle_vram()
    print("Phase 5 live verification PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
