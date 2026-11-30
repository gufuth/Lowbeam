# Lowbeam v2 — Operational Status

## Current Phase
- **Phase 0 (Complete & Audited):** Clean `Lowbeam.App` repo + consolidated `.venv-vision` & `.venv-audio` (`torch 2.14.1+cu130`, `onnxruntime-gpu 1.32.0`, `numpy 1.26.4`).
- **Next:** Phase 1 — Playback smoothness, RDP auto-profile, store mutexes, and unified `GpuJobCoordinator`.

## Verified Checks (Phase 0)
- `dotnet build Lowbeam.slnx`: **0 warnings, 0 errors** (.NET SDK `10.0.404`).
- `Lowbeam.App.exe` + `libmpv-2.dll`: loads and initializes cleanly (`mpv_client_api_version 2.6`).
- `.venv-vision` (`scripts/verify_phase0.py --mode vision`): PASS (`cuda_available=True`, `RTX 4070 SUPER`, `CUDAExecutionProvider` verified on real ONNX model, `DarkIR`, `Restormer`, `DDColor`, `CodeFormer`, `ProPainter` smoke imports pass).
- `.venv-audio` (`scripts/verify_phase0.py --mode audio`): PASS (`cuda_available=True`, `RTX 4070 SUPER`, `CUDAExecutionProvider`, `msst` `mel_band_roformer` + `bandit` smoke imports pass).
- `nvidia-smi --query-compute-apps`: empty (`0 MB` idle compute VRAM).
