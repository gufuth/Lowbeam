# Lowbeam v2

Personal, 100% local, zero-cloud-API Windows 11 media station combining **Watch** (video), **Pictures** (images), and **Sound** (audio), powered by `libmpv`, `.NET 10` WPF, FFmpeg, and on-demand CUDA AI workers.

## Build
```powershell
dotnet build Lowbeam.slnx
```

## Verify CUDA Environments
```powershell
.\.venv-vision\Scripts\python.exe scripts\verify_phase0.py --mode vision
.\.venv-audio\Scripts\python.exe scripts\verify_phase0.py --mode audio
```
