# Lowbeam v2 — Operational Status

## Current Phase
- **Phase 6 (Complete, Verified 68/68 & Cutover Deployed):**
  - **`ToolHealthService.cs`:** Now inspects all hydrated 2026 weights (`BiRefNet ONNX`, `LaMa ONNX`, `2xNomosUni_span_multijpg`, `RIFE v4.26`, `Mel-Band RoFormer`, `Resemble`, `Parakeet v3`, `MossFormer2`, `RapidOCR`, `ECAPA`, `ProPainter`, `SigLIP 2`, `DarkIR`) and resolves `whisper-cli.exe` + `ggml-*.bin` across both `Lowbeam` / `PotPlayerStudio\Models` / `tools\whispercpp`.
  - **Windows Integration:** `scripts/deploy_cutover.ps1` creates `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Lowbeam.lnk` and verifies `HKCU Open With` (`Lowbeam.App.exe`) across all 35 extensions while preserving `%LOCALAPPDATA%\Programs\Lowbeam_v1_backup`.
  - **100% Green Acceptance Suite:** Added on-demand FFmpeg fixture generation (`artifacts\foundation-8s.mp4`, `foundation target ü space 8s.mp4`, `shot-boundaries-8s.mp4`) and v2 SOTA runtime admission checks in `tests/Lowbeam.AcceptanceTests/Program.cs`.

## Verified Checks (Phase 6)
- `dotnet build Lowbeam.slnx -c Release --nologo`: **0 warnings, 0 errors**.
- `Lowbeam.AcceptanceTests` (`-c Release`): **`68/68` acceptance checks passed** (`0` failures).
- **Live `scripts/verify_phase6_deployed.py` (exit `0`):**
  - Start Menu shortcut -> `C:\Users\ianrl\AppData\Local\Programs\Lowbeam\Lowbeam.App.exe` PASS (`Lowbeam_v1_backup` preserved).
  - Deployed **Watch Mode (MP4)**: `1280x800` & `900x620` responsive PASS.
  - Deployed **Pictures Mode (PNG)**: `1280x800` & `900x620` responsive PASS.
  - Deployed **Sound Mode (WAV)**: `1280x800` & `900x620` responsive PASS.
  - `nvidia-smi` idle check: **`0 MB` idle compute VRAM** confirmed.

## Verified Checks (Phase 5)
- `dotnet build Lowbeam.slnx -c Release --nologo`: **0 warnings, 0 errors**.
- `Lowbeam.AcceptanceTests` (`-c Release`): `56/68` pass (all 19 Phase 1–5 tests pass including `workbench accessibility metadata`, `AnimeFeaturesAndShadersAreCompletelyRemoved`, `TranscriptExportServiceFormatsAllFourWithSpeakers`, `SilenceDetectionServiceParsesAndRemovesDeadAir`, and `LowbeamPathsResolvesPhase5HiddenGemScripts`; the 12 failures are solely missing v1 `artifacts\foundation-8s.mp4` / v1 NVEncC / v1 similarity assets).
- **Live `scripts/verify_phase5_real.py` (exit `0`):** Verified `BiRefNet ONNX (CUDAExecutionProvider)`, `LaMa ONNX (CUDAExecutionProvider)`, `Spandrel (2xNomosUni_span_multijpg CUDA)`, `RIFE v4.26 (cuda)`, `RapidOCR`, `Parakeet v3 (CUDAExecutionProvider)`, `Bandit+ DnR`, `Mel-Band RoFormer (zero fallback)`, `Resemble Enhance (cuda)`, `MossFormer2 (cuda)`, `ECAPA Speaker Diarization (2 speakers)`, deployed `Lowbeam.App.exe` launch/exit, and `nvidia-smi` **`0 MB` idle compute VRAM**.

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
