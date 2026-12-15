# Lowbeam v2 — Project Overview & Roadmap

Lowbeam v2 is a clean rebuild of Lowbeam as a local-first Windows 11 daily-driver media station (`Watch · Pictures · Sound`) on `libmpv` + `.NET 10` WPF + on-demand CUDA Python workers (all core playback and AI tools run locally with zero idle VRAM; optional cloud transcription helper disabled by default).

## Target Hardware
- Windows 11 Pro (x64)
- Intel Core i7-14700KF (20 cores, no iGPU)
- NVIDIA GeForce RTX 4070 SUPER (12 GB VRAM)
- 64 GB RAM

## Non-Negotiables
1. **Strict Zero-Idle-VRAM / Zero-Idle-RAM:** Every AI tool and ephemeral `llama-server.exe` runs on demand and exits to `0 MB` idle VRAM/RAM.
2. **All Heavy Work Through `GpuJobCoordinator`:** Single serialized GPU queue with live `%` progress and process-tree cancellation.
3. **Plain-English UX:** No ML/audio jargon; `(i)` info tooltips; originals never overwritten.
4. **Master Design v3:** Espresso/Gold/Steel-Blue/Sage palette, strictly docked panels (no `HwndHost` airspace bugs), rectangular `6px`-radius GPU/Jobs card, moveable/resizable Zoom Box.

## Phases
- **Phase 0:** Clean repo bootstrap (`Lowbeam.App`) + consolidated CUDA Python 3.12 environments (`.venv-vision`, `.venv-audio`).
- **Phase 1:** Fullscreen `WM_GETMINMAXINFO` fix, remove `WH_MOUSE_LL` hook, unified 33-extension `MediaRegistry` + folder drop, `,`/`.` frame-step, `SM_REMOTESESSION` RDP auto-profile, JSON store mutexes, `GpuJobCoordinator`, and `ToolHealthService`.
- **Phase 2:** Singing-off audio (`Bandit+ DNR` + `Mel-Band RoFormer` + `DeepFilterNet3`) & 2-stage subtitles/translation (`whisper.cpp` / `Qwen3-ASR` + `CED` + ephemeral `llama-server.exe`).
- **Phase 3:** Optimized DarkIR, `BiRefNet`, `Restormer` deblur, `RTX VSR` + `ArtCNN`/`Anime4K` + `Spandrel`, `LaMa` + EXIF strip, Zoom Box + Before/After slider.
- **Phase 4:** Master Design v3 3-mode WPF shell (`Watch · Pictures · Sound`), `Ctrl+K` palette, unified Trim + transcript cut.
- **Phase 5:** `ProPainter`, `SigLIP 2`, `Resemble Enhance`, anime removal, 5 SOTA model hydrations, daily-driver gems (`RapidOCR`, `ECAPA` speakers, Skip Silence / Dead-Air trim, Transcript Export), and cutover.
- **Phase 6:** `ToolHealthService` v2 model audit, Start Menu shortcut & `Open With` integration, 100% green `68/68` `Lowbeam.AcceptanceTests`, and live deployed 3-mode verification.
