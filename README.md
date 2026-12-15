# Lowbeam v2

Local-first Windows 11 media station combining **Watch** (video), **Pictures** (images), and **Sound** (audio), powered by `libmpv`, `.NET 10` WPF, FFmpeg, and on-demand local CUDA AI workers (zero idle VRAM; an optional user-configured Gemini transcription helper is included but disabled by default).

## Build
```powershell
dotnet build Lowbeam.slnx
```

## Verify CUDA Environments
```powershell
.\.venv-vision\Scripts\python.exe scripts\verify_phase0.py --mode vision
.\.venv-audio\Scripts\python.exe scripts\verify_phase0.py --mode audio
```
