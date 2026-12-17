# Lowbeam v2

Local-first Windows 11 media station combining **Watch** (video), **Pictures** (images), and **Sound** (audio), powered by `libmpv`, `.NET 10` WPF, FFmpeg, and on-demand local CUDA AI workers (zero idle VRAM).

Local by default: every AI feature runs on your own GPU. Two optional cloud helpers ship off and do nothing until you configure them yourself: a Gemini transcription helper (needs your own API key) and a Colab cloud-GPU worker (`colab/lowbeam_cloud_worker.ipynb`, needs your own rclone remote and notebook). Proprietary PotPlayer binaries and skin assets are not part of this repository; see `DECISIONS.md` D-004 and D-008.

## Build
```powershell
dotnet build Lowbeam.slnx
```

## Verify CUDA Environments
```powershell
.\.venv-vision\Scripts\python.exe scripts\verify_phase0.py --mode vision
.\.venv-audio\Scripts\python.exe scripts\verify_phase0.py --mode audio
```
