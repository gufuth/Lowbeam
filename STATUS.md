# Lowbeam v2 — Operational Status

## Current Phase
- **Phase 4 (Complete & Adversarially Reviewed):** Master Design v3 3-Mode UI Shell (`Watch · Pictures · Sound`), Espresso/Gold/Steel-Blue/Sage functional tokens (zero pink, zero neon cyan), single-row TitleBar with Low-Beam Headlight vector logo + `Ctrl+K` Command Palette, `72px` Left Mode Rail, strictly docked `332px` Right Inspector (`Look | Audio & Subs | Cut & AI | Frame`, `PicturesInspectorPanel`, `SoundInspectorPanel`, `JobsDrawer`, rectangular `6px`-radius `GpuStatusBarButton` — zero `HwndHost` airspace bugs), unified Trim + highlight-text clip cut, real Pictures Mode (`BeforeAfterSlider`, filmstrip, 7 AI tools + `LaMa` brush erase + EXIF strip), real Sound Mode (`WaveformControl`, Voices/Music/Singing/Noise toggles, synced transcript + local Gemma translation + AI Summary), and Calm Docked Controls.
- **Next:** **Phase 5 — Hidden Gems (`ProPainter`, `SigLIP 2`, `Resemble Enhance`) & Default Player Cutover**.

## Verified Checks (Phase 4 & Phase 3 Audit Fixes)
- **Phase 3 Audit Fixes (`e77095d`):** `ZoomBoxOverlay` owner window `LocationChanged` tracking, `SyncZoomUi` -> `ZoomBoxOverlay` sync, `UpdateVideoStageVisibility` hiding `ZoomBoxOverlay` on overlay/mode switch, `darkir_fast.py` background stderr drain threads, and WebP RIFF `EXIF`/`XMP ` stripping test.
- `dotnet build Lowbeam.slnx`: **0 warnings, 0 errors** (.NET SDK `10.0.404`).
- `Lowbeam.AcceptanceTests.exe`: `51/63` passed (all 13 Phase 1–4 tests + `workbench accessibility metadata` PASS, including `MasterDesignV3XamlTokensAndLayoutContract`, `LocalTranscriptionOptionsSupportsIndependentLanguageAndTranslate`, and `WaveformServiceExtractsNormalizedPeaks`).
- **Live `scripts/verify_phase4.py` (`.venv-vision`, exit `0`):**
  - `Watch Mode (MP4)`: `hwnd=0x1411812`, `1280x800` & `900x620` responsive PASS.
  - `Pictures Mode (JPG)`: `hwnd=0x2df1010`, `1280x800` & `900x620` responsive PASS.
  - `Sound Mode (WAV)`: `hwnd=0x61754`, `1280x800` & `900x620` responsive PASS.
  - `lama_inpaint.py` resized `640x360` RGBA mask onto `1280x720` image PASS.
  - `nvidia-smi --query-compute-apps`: `0 MB` idle compute VRAM confirmed.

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
