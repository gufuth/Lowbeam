# Lowbeam v2 — Operational Status

## Current Status (Deployed & Verified — `94/94`)
- **Current Deployed State:** Phase 6 Cutover + FFmpeg 9.1 / `BS-RoFormer 1297` / `Mel-Band RoFormer` / `Qwen3-ASR 1.7B` / GPU White Balance & `Hue` / `untrunc` Video Repair / `FastDVDnet` & `RealPLKSR` / Camera RAW (`rawpy`) (`main`, deployed to `%LOCALAPPDATA%\Programs\Lowbeam\Lowbeam.App.exe`).
- **Automated Checks:**
  - `dotnet build Lowbeam.slnx -c Release`: **0 warnings, 0 errors**.
  - `Lowbeam.AcceptanceTests.exe`: **`94/94` acceptance checks passed** (`0` failures), including live `libmpv-2.dll` `lb_whitebalance.glsl` shader load, cache-key isolation, 5-engine stem normalization, `untrunc` output guard, and full FFmpeg filter checks.
  - `scripts/verify_phase6_deployed.py`: **ALL PHASE 6 DEPLOYED CHECKS PASSED**, **`0 MB` idle GPU VRAM**.
- **Latest Shipped Upgrades:**
  - **FFmpeg 9.1 & Format Sweep:** Upgraded `C:\ffmpeg\bin` to BtbN FFmpeg 9.1 GPL Shared (with `FfmpegRuntimeValidator.cs` SHA-256 pins + `SilenceDetectionService.cs` `-/filter_complex` fix), expanded `MediaRegistry.cs` / `WindowsFileAssociationService.cs` across modern video/audio/RAW/subtitle formats, and synced `ffmpeg-skill` `v4.40.16` + 4 RTX 4070 SUPER patches across Claude Code & Antigravity.
  - **Purest Vocal Clarity & Subtitles (`BS-RoFormer 1297` + `Qwen3-ASR 1.7B`):** Added `BS-RoFormer Viperx 1297` (12.97 SDR, new default), `Bandit+ DnR` dialogue+FX separation, `Qwen3-ASR 1.7B` + `ForcedAligner-0.6B` in isolated `.venv-qwen`, 14 spoken languages, quiet-speech pre-VAD gain, balanced 5.1 downmix (`0.707*C + 0.5*L + 0.5*R`), 6s bilingual chunking, Gemma English-skip + bilingual preservation, and overhauled Watch Mode `Text` tab (engine/lang pill, inline progress bar, Cancel, scroll preservation).
  - **Color-Cast Auto-Fix, Video Repair, & No-Ghost Rescue:** Added live GPU white balance (`Shaders/lb_whitebalance.glsl`, `Temp` + `Tint`, bidirectional `Brightness`/`Colour`), 1-click `Auto Fix Color Cast` (`ColorCastAnalyzer.cs`) + FFmpeg export in Watch & Pictures modes, non-destructive `VideoRepairService` + `VideoRepairWindow` (`anthwlock/untrunc` + FFmpeg timestamp/speed/audio repair), `FastDVDnet` 5-frame temporal grain removal (`python/fastdvdnet_denoise.py`), and `2xPublic_realplksr_dysample_layernorm_real.safetensors` (`RealPLKSR`) preferred upscaling with `h264_nvenc` export.
- **Post-Phase-6 Shipped Upgrades:**
  - **Subtitles & Cloud/Local Transcription:** **Gemini Transcribe 1** (streaming chunked captions with DPAPI-encrypted key store), **Lock Subtitles** protection, persisted engine/stem selections, **Sound Mode** full subtitle/model/lock/transcript parity with Watch Mode, and expanded local **YAMNet SDH sound cues** (`0.45s` burst / `1.2s` sustained gating, `OverSpeech: true`, 5s cooldown, `%LOCALAPPDATA%\Lowbeam\Components\SoundTags`).
  - **Pictures Mode & Heavy AI Rescue:** **Kandinsky ImageSR 2.0 (Q8_0 GGUF)** local GPU super-resolution (`python/kandinsky_sr.py`) with 1×/2×/4× scales and `0–2 / 3–5 / 6–8` Creativity UI guidance, plus full Pictures Mode UI/UX overhaul (2-tab `Restore & AI` | `Edit & Color` inspector, zoom/pan, `Use as New Base` chaining, transparency checkerboard, `Copy Image`, upgraded Erase brush, preserved dropped photo batches, and full natural-sorted folder browsing).
  - **Daily-Driver Playback & Playlists:** Unlimited multi-instance support, styled Obsidian dropdowns (`PART_Popup`), fixed Translate to English, real COM OLE `IDropTarget` (`RegisterDragDrop`) + `WM_DROPFILES` drag-and-drop playlists directly over live `libmpv` video, Windows Explorer natural-sort (`StrCmpLogicalW`) folder-sibling Next/Previous navigation (`PageDown`/`PageUp` with list/overlay guards) across videos, audio, and photos.
  - **Repo Hygiene:** MIT license added, hardcoded user paths removed, docs reconciled (`0f4674e`, `dc5f096`).

## Historical Phase 6 Cutover (Baseline `68/68`)
- **Phase 6 (Complete, Verified 68/68 & Cutover Deployed):**
  - **`ToolHealthService.cs`:** Now inspects all hydrated 2026 weights (`BiRefNet ONNX`, `LaMa ONNX`, `2xNomosUni_span_multijpg`, `RIFE v4.26`, `Mel-Band RoFormer`, `Resemble`, `Parakeet v3`, `MossFormer2`, `RapidOCR`, `ECAPA`, `ProPainter`, `SigLIP 2`, `DarkIR`) and resolves `whisper-cli.exe` + `ggml-*.bin` across both `Lowbeam` / `PotPlayerStudio\Models` / `tools\whispercpp`.
  - **Windows Integration:** `scripts/deploy_cutover.ps1` creates `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Lowbeam.lnk` and verifies `HKCU Open With` (`Lowbeam.App.exe`) across all 35 extensions while preserving `%LOCALAPPDATA%\Programs\Lowbeam_v1_backup`.
  - **100% Green Acceptance Suite:** Added on-demand FFmpeg fixture generation (`artifacts\foundation-8s.mp4`, `foundation target ü space 8s.mp4`, `shot-boundaries-8s.mp4`) and v2 SOTA runtime admission checks in `tests/Lowbeam.AcceptanceTests/Program.cs`.

## Verified Checks (Phase 6)
- `dotnet build Lowbeam.slnx -c Release --nologo`: **0 warnings, 0 errors**.
- `Lowbeam.AcceptanceTests` (`-c Release`): **`68/68` acceptance checks passed** (`0` failures).
- **Live `scripts/verify_phase6_deployed.py` (exit `0`):**
  - Start Menu shortcut -> `%LOCALAPPDATA%\Programs\Lowbeam\Lowbeam.App.exe` PASS (`Lowbeam_v1_backup` preserved).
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
