# Lowbeam v2 Agent Instructions

## Startup
1. Read `STATUS.md` and `PROJECT.md`.
2. Run `git status --short --branch` and inspect recent commits.
3. Read only the files needed for the exact next task.

## Operating Rules
- **Playback Engine:** `libmpv` (`libmpv-2.dll`) is the sole playback engine. Do NOT reintroduce PotPlayer, LibVLC, or `DarkroomOverlay`.
- **Models:** Use **only Gemini models** for orchestration and subagents.
- **Zero-Idle-VRAM / Zero-Idle-RAM:** Never leave AI models, LLM servers, or background daemons resident in VRAM/RAM when idle.
- **Preservation:** Do NOT modify `%LOCALAPPDATA%\Programs\Lowbeam` or `C:\Users\ianrl\Documents\Codex\2026-11-05\first-x20\work\PotPlayerStudio` until Phase 5 cutover. Originals are never overwritten.
- **Verification:** Every phase ends with a live, real-media verification + adversarial review before moving to the next phase.

## Build & Checks
```powershell
dotnet build Lowbeam.slnx
```
Python CUDA environments (`.venv-vision` and `.venv-audio`) are verified with:
```powershell
.\.venv-vision\Scripts\python.exe scripts\verify_phase0.py --mode vision
.\.venv-audio\Scripts\python.exe scripts\verify_phase0.py --mode audio
```
