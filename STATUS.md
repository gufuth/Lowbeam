# Lowbeam v2 — Operational Status

## Current Phase
- **Phase 3 (Complete — Pending Adversarial Review):** Optimized `DarkIR` (raw `ffmpeg` pipes + BF16 + GPU `black_point` + `h264_nvenc`), `BiRefNet`/ONNX CUDA cutout, `Restormer` both tasks (`Real_Denoising` & `Motion_Deblurring`), `ArtCNN`/`Anime4K` GLSL shaders + `Spandrel`, `LaMa` inpaint, lossless binary EXIF/GPS strip, interactive `ZoomBoxOverlay` `Popup`, and `BeforeAfterSlider`.
- **Next:** Phase 3 Adversarial Review → Phase 4 (Master Design v3 3-Mode UI Shell: `Watch · Pictures · Sound`, `Ctrl+K` command palette, unified Trim + transcript cut, rectangular `6px`-radius GPU/Jobs card).

## Verified Checks (Phase 3)
- `dotnet build Lowbeam.slnx`: **0 warnings, 0 errors** (.NET SDK `10.0.404`).
- `Lowbeam.AcceptanceTests.exe`: `48/60` passed (all 10 Phase 1–3 tests PASS, including `ExifStripServiceStripsJpegAndPngMetadataLosslessly` and `ZoomBoxMathMapsRegionAndClampsBounds`).
- **Live `scripts/verify_phase3.py` (`.venv-vision`, exit `0`):**
  - `darkir_fast.py` (2s 1080p dark clip): `PRECISION=bf16`, `PEAK_VRAM_MB=3334`, `DARKIR_FPS=2.10`, `33.22s` total, `h264_nvenc` output PASS.
  - `birefnet_cutout.py` (1080p still): `ENGINE=isnet_onnx (CUDAExecutionProvider)`, `RGBA 1920x1080` PASS.
  - `restormer.py`: `Real_Denoising` (`PEAK_VRAM_MB=1812`) & `Motion_Deblurring` (`PEAK_VRAM_MB=1812`) PASS.
  - `lama_inpaint.py` + `spandrel` import: PASS.
- `nvidia-smi --query-compute-apps`: empty (`0 MB` idle compute VRAM).

## Verified Checks (Phases 0–2)
- `Lowbeam.App.exe` + `libmpv-2.dll`: 3 simultaneous instances verified; RDP `hwdec=no` (`0.485s`).
- `Bandit+ DNR` (`PEAK_VRAM_MB=853`), `DeepFilterNet3`, Whisper fixed-VAD (`0` hallucinations over 60s music-only), ephemeral CUDA `llama-server.exe` (`gemma-4-12B-it-QAT-Q4_0.gguf`, `--reasoning-budget 0`, `0 MB` idle VRAM).
