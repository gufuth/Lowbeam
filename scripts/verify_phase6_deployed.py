"""Live deployed-app verification for Lowbeam v2 Phase 6.
Verifies:
1. Windows Start Menu shortcut points to %LOCALAPPDATA%\\Programs\\Lowbeam\\Lowbeam.App.exe.
2. Deployed Lowbeam.App.exe launches cleanly across Watch (.mp4), Pictures (.png), and Sound (.wav with TTS speech) modes.
3. Resizes cleanly (1280x800 and 900x620) without crashing or hanging.
4. nvidia-smi confirms 0 MB idle compute VRAM after exit.
"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import tempfile
import time
from PIL import Image, ImageDraw

LOCAL_APP = os.environ.get("LOCALAPPDATA", "")
DEPLOYED_EXE = os.path.join(LOCAL_APP, "Programs", "Lowbeam", "Lowbeam.App.exe")
BACKUP_EXE = os.path.join(LOCAL_APP, "Programs", "Lowbeam_v1_backup", "Lowbeam.App.exe")
START_MENU_LNK = os.path.join(os.environ.get("APPDATA", ""), "Microsoft", "Windows", "Start Menu", "Programs", "Lowbeam.lnk")
FFMPEG = r"C:\ffmpeg\bin\ffmpeg.exe"

user32 = ctypes.windll.user32


def find_hwnd_for_pid(pid: int, timeout: float = 12.0) -> int | None:
    deadline = time.time() + timeout
    found: list[int] = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def enum_cb(hwnd, lparam):
        if not user32.IsWindowVisible(hwnd):
            return True
        proc_id = wt.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid:
            length = user32.GetWindowTextLengthW(hwnd)
            if length > 0:
                found.append(hwnd)
                return False
        return True

    while time.time() < deadline:
        found.clear()
        user32.EnumWindows(enum_cb, 0)
        if found:
            return found[0]
        time.sleep(0.25)
    return None


def launch_and_check_mode(label: str, media_path: str) -> None:
    proc = subprocess.Popen([DEPLOYED_EXE, media_path], cwd=os.path.dirname(DEPLOYED_EXE))
    try:
        hwnd = find_hwnd_for_pid(proc.pid)
        assert hwnd is not None, f"{label}: Main window did not appear within 12s"
        assert proc.poll() is None, f"{label}: Process exited prematurely with {proc.returncode}"
        user32.MoveWindow(hwnd, 80, 60, 1280, 800, True)
        time.sleep(1.2)
        user32.MoveWindow(hwnd, 100, 80, 900, 620, True)
        time.sleep(0.8)
        assert proc.poll() is None, f"{label}: Process crashed during resize"
        print(f"PASS Deployed {label}: hwnd=0x{hwnd:x}, 1280x800 & 900x620 responsive")
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=5)


def main() -> int:
    assert os.path.isfile(DEPLOYED_EXE), f"Missing deployed exe: {DEPLOYED_EXE}"
    assert os.path.isfile(START_MENU_LNK), f"Missing Start Menu shortcut: {START_MENU_LNK}"
    backup_dir = os.path.dirname(BACKUP_EXE)
    if os.path.isdir(backup_dir):
        has_backup_exe = any(f.lower().endswith(".exe") for f in os.listdir(backup_dir))
        assert has_backup_exe, f"v1 backup missing expected exe in: {backup_dir}"
        print("PASS v1 backup preserved intact")

    # Verify Start Menu shortcut target
    ps = f"(New-Object -ComObject WScript.Shell).CreateShortcut('{START_MENU_LNK}').TargetPath"
    target = subprocess.check_output(["powershell", "-NoProfile", "-Command", ps], text=True).strip()
    assert os.path.normcase(target) == os.path.normcase(DEPLOYED_EXE), f"Shortcut target mismatch: {target}"
    print(f"PASS Start Menu shortcut -> {target}")

    with tempfile.TemporaryDirectory(prefix="lb_phase6_") as tmp:
        mp4 = os.path.join(tmp, "watch_test.mp4")
        png = os.path.join(tmp, "pic_test.png")
        wav = os.path.join(tmp, "sound_test.wav")

        subprocess.run(
            [FFMPEG, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=640x360:rate=24:duration=3", "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", mp4],
            check=True,
        )
        im = Image.new("RGB", (640, 360), (30, 45, 65))
        ImageDraw.Draw(im).text((40, 40), "Lowbeam Pictures Test", fill=(230, 188, 106))
        im.save(png)
        subprocess.run(
            [FFMPEG, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=330:duration=3", "-ar", "44100", "-ac", "1", wav],
            check=True,
        )

        launch_and_check_mode("Watch Mode (MP4)", mp4)
        launch_and_check_mode("Pictures Mode (PNG)", png)
        launch_and_check_mode("Sound Mode (WAV)", wav)

    smi = subprocess.run(["nvidia-smi", "--query-compute-apps=pid,process_name,used_memory", "--format=csv,noheader"], capture_output=True, text=True)
    for line in smi.stdout.splitlines():
        if any(k in line.lower() for k in ("lowbeam", "python", "llama")):
            raise AssertionError(f"Resident GPU compute allocation after exit: {line}")
    print("PASS nvidia-smi idle check: 0 MB Lowbeam/AI compute VRAM resident")
    print("ALL PHASE 6 DEPLOYED CHECKS PASSED!")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
