# Lowbeam v2 — Operational Status

## Current Status (Deployed & Verified — `102/102`)
- **Current Deployed State:** Elite Player & AI Hardening (Waves 1–3) + Unified Master Plan (Run 1 + Run 2, Phases 0–5) + `Bandit v2` (DnR v3, 48 kHz) & 2-Pass Unison Singing Removal + 3-Hour Live Cap + Global Wrapped Layman Tooltips (`main`, deployed to `%LOCALAPPDATA%\Programs\Lowbeam\Lowbeam.App.exe`).
- **Automated Checks:**
  - `dotnet build Lowbeam.slnx -c Release`: **0 warnings, 0 errors**.
  - `Lowbeam.AcceptanceTests.exe`: **`102/102` acceptance checks passed** (`0` failures), including live `libmpv-2.dll` `lb_whitebalance.glsl` shader load, Win32 `JobObject` process-tree cleanup, zero-PNG piped `SPAN-ldl` (`9.60s`), `LavaSR v2` 48 kHz (`5.90s`), live LosslessCut **Smart Cut**, `vidstab` 2-pass stabilization, streaming 48 kHz `Bandit v2`, feathered Spandrel tiling, and `SAM 2.1 Tiny` moving-object tracking (`400 MB` peak VRAM).
  - `scripts/verify_phase6_deployed.py`: **ALL PHASE 6 DEPLOYED CHECKS PASSED**, **`0 MB` idle GPU VRAM**.
- **Latest Shipped Upgrades:**
  - **Waves 1–3 Elite Player UX, Hardening & Moving-Object Eraser:**
    - *Wave 1 (16 Cold-Start Audit Fixes):* Rewrote `python/audio_separate.py` to true streaming chunk-to-disk WAV processing (`<150 MB` RAM for 3-hour movies) + native `48 kHz` extraction for `Bandit v2`/`SubRoformer`; fixed `lavasr_rescue.py` `-t` placement and non-MP4 codec fallback; added feathered interior tile weights in `spandrel_upscale.py`; removed duplicate ETA & stale PID locks in `GpuJobCoordinator.cs`; added bounded `SeedVR2` safety timeout; switched `StepFrame` to non-blocking `CommandAsync` with seek-restart latch and Spacebar focus guard; refactored `ClipPanel` into a responsive 2-row strip with non-overlapping `[` / `]` brackets (`SeekFast` live scrub + grab offset); fixed `MainWindow.MusicOff.cs` Voice Rescue state & multi-track restoration; hardened `ConfirmGeminiCloudCallIfNeeded` per-parameter single-use confirmation; enabled `GenerateTranscriptButton` for local Python ASR engines; fixed `Qwen3-ASR` silent-clip handling and honest `Parakeet` fallback labels; removed `InfoButton` 15s tooltip cap.
    - *Wave 2 (0 MB VRAM Elite Video-Player Steals):* LosslessCut-style **Smart Cut** (re-encodes only the first GOP boundary with `+5 ms` keyframe tolerance & matched timescale, stream-copies the rest losslessly), **J / K / L** pro shuttle scrubbing & **R** repeat shortcut, **512 MiB** backward / **1024 MiB** forward `libmpv` scrub cache, **A–B Loop** toggle in Trim Studio, **Always-On-Top Mini-Player (PiP)** corner mode (`Esc` restores), **1-click Stabilize Shaky Video** (2-pass FFmpeg `vidstabdetect`/`vidstabtransform`, 0% GPU), **Trim → Looping GIF / WebP**, **Crisp Live** GPU shader (`Shaders/lb_crisp_live.glsl`, 0 MB extra VRAM, works on all GPUs), and **Draggable Split-Wipe Divider** slider.
    - *Wave 3 (Moving-Object Video Eraser):* Installed Apache-2.0 **Meta SAM 2.1 Hiera Tiny** (`facebook/sam2.1-hiera-tiny`, `python/sam2_track.py`, `400 MB` peak VRAM in `bfloat16`, `0 MB` idle) and wired **"Track moving object (SAM 2.1 AI)"** directly into `VideoMaskWindow` + `python/propainter_erase.py --track-moving` (up to `60s` clips). Checked Meta `SAM-Audio` read-only (`HF_TOKEN` absent, gated on Hugging Face — untouched).
  - **Music & Singing Removal Unification (`Bandit v2` 48 kHz + 2-Pass Unison + 3-Hour Cap):** Installed `Bandit v2` (DnR v3 multilingual, 48 kHz, `1,179 MB` peak VRAM) as the new default for `Remove music & singing` so both background music and singing are stripped cleanly; added `Unison (Bandit v2 + BS-RoFormer)` 2-pass beat scrub; raised the live length limit from `40 min` → `180 min` (3 hours); added ref-counted single-flight stem sharing (`InFlightSplits`) so Live Music Off and Subtitles never clash or run twice; enabled live stem-engine switching without closing the open video.
  - **Global Tooltip Wrapping & Plain-English Overhaul:** Replaced the clipped `MaxWidth="300"` tooltip style with a global `App.xaml` wrapping `ToolTip` template (`sys:String` `DataTemplate`, `TextWrapping="Wrap"`, `MaxWidth="344"`), raised global `ToolTipService.ShowDurationProperty` to `30s` in `App.xaml.cs`, and rewrote 89+ tooltips across `MainWindow.xaml` and `MainWindow.Embedded.cs` into plain English.
  - **Unified Master Plan (Run 1 & Run 2 — Phases 0–5):** Win32 `JobObject` per-job GPU cancellation (`GpuJobCoordinator.cs`); Windows 11 `libmpv` D3D11/HDR/VRR + unified audio filter builder + Night Mode (`speechnorm`) + `PLAYBACK_RESTART` seek latch + throttled BGRA hover thumbnails + Hold `\` / Split Wipe compare (`MpvEngine.cs`, `MainWindow.LiveUx.cs`); zero-PNG raw-RGB24 GPU pipes (`python/_video_pipe.py`, `SPAN-ldl`, `RealPLKSR`, `RIFE v4.26`, `FastDVDnet`); `LavaSR v2` 48 kHz live inside playing video & export (`python/lavasr_rescue.py`); 1-second Before/After `FramePreviewWindow`; `SeedVR2 3B` tuned to `512/64` VAE tiles (`7,420 MiB` total GPU, `127s` vs `384s`, FlashVSR cleanly rolled back after OOM gate); fast packet keyframe ticks + NVENC AV1/H.264 clip presets; fused Silero VAD + RMS dead-air & color-coded waveform; `6+2` sliding translation + hierarchical chunked Chapters/Summary; centralized Gemini pre-flight cost confirmation; Blue (`LIVE WHILE PLAYING`) vs. Gold (`SAVES A NEW COPY`) visual pass.
  - **FFmpeg 9.1 & Format Sweep:** Upgraded `C:\ffmpeg\bin` to BtbN FFmpeg 9.1 GPL Shared (with `FfmpegRuntimeValidator.cs` SHA-256 pins + `SilenceDetectionService.cs` `-/filter_complex` fix), expanded `MediaRegistry.cs` / `WindowsFileAssociationService.cs` across modern video/audio/RAW/subtitle formats, and synced `ffmpeg-skill` `v4.40.16` + 4 RTX 4070 SUPER patches across Claude Code & Antigravity.
  - **Vocal Clarity & Subtitles (`Qwen3-ASR 1.7B` + 14 Languages):** Added `Qwen3-ASR 1.7B` + `ForcedAligner-0.6B` in isolated `.venv-qwen`, 14 spoken languages, quiet-speech pre-VAD gain, balanced 5.1 downmix (`0.707*C + 0.5*L + 0.5*R`), 6s bilingual chunking, Gemma English-skip + bilingual preservation, and overhauled Watch Mode `Text` tab (engine/lang pill, inline progress bar, Cancel, scroll preservation).
  - **Color-Cast Auto-Fix, Video Repair, & No-Ghost Rescue:** Added live GPU white balance (`Shaders/lb_whitebalance.glsl`, `Temp` + `Tint`, bidirectional `Brightness`/`Colour`, `Hue`), 1-click `Auto Fix Color Cast` (`ColorCastAnalyzer.cs`) + FFmpeg export in Watch & Pictures modes, non-destructive `VideoRepairService` + `VideoRepairWindow` (`anthwlock/untrunc` + FFmpeg timestamp/speed/audio repair), `FastDVDnet` 5-frame temporal grain removal (`python/fastdvdnet_denoise.py`), and `2xPublic_realplksr_dysample_layernorm_real.safetensors` (`RealPLKSR`) preferred upscaling with `h264_nvenc` export.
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
