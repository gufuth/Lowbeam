# Lowbeam v2 — Operational Status

## Current Phase
- **Phase 1 (Complete — Pending Adversarial Review):** Butter-smooth playback, RDP auto-profile, store mutexes, `MediaRegistry`, and unified `GpuJobCoordinator`.
- **Next:** Phase 1 Adversarial Review → Phase 2 (Singing-off audio separation & 2-stage subtitles/translation).

## Verified Checks (Phase 1)
- `dotnet build Lowbeam.slnx`: **0 warnings, 0 errors** (.NET SDK `10.0.404`).
- `SetWindowsHookEx` / `WH_MOUSE_LL`: **0 occurrences** across `src/Lowbeam.App/` (replaced with scoped `VideoSurfaceHost.VideoWheel` + `WindowMessageHook` `WM_MOUSEWHEEL`).
- `Lowbeam.AcceptanceTests.exe`: `42/54` passed (all 4 new Phase 1 checks PASS: `MediaRegistryCoversAllFormatsAndExpandsFolders`, `DurableFileConcurrentWritesAndCorruptQuarantine`, `GpuJobCoordinatorSerializesAndCancelsProcessTree`, `ToolHealthServiceReportsHonestEnvironment`; remaining 12 failures are legacy missing `artifacts\*.mp4` fixtures & uncopied `PotPlayerStudio\Components\`).
- **RDP Benchmark (`LOWBEAM_RDP_MODE=1` on 1080p H.264):**
  - `hwdec=no`: `VO: [gpu-next] 1920x1080 yuv420p` at `0.485s`, `shaderc` 0 errors/0 warnings, 0 VRAM.
  - `hwdec=cuda-copy`: `Using hardware decoding (cuda-copy)`, `VO: [gpu-next] 1920x1080 nv12` at `0.527s`, `shaderc` 0 errors/0 warnings.
  - Default locked to `hwdec=no` in RDP (`LOWBEAM_HWDEC` env override supported).
- **3-Instance Live Playback:** 3 simultaneous `Lowbeam.App.exe` instances (`2× 1080p MP4` + `1× .opus`) stayed alive cleanly, initialized `gpu-next` + `wasapi`, and exited cleanly.
- `nvidia-smi --query-compute-apps`: empty (`0 MB` idle compute VRAM).

## Verified Checks (Phase 0)
- `Lowbeam.App.exe` + `libmpv-2.dll`: loads and initializes cleanly (`mpv_client_api_version 2.6`).
- `.venv-vision` (`scripts/verify_phase0.py --mode vision`): PASS (`torch 2.14.1+cu130`, `onnxruntime-gpu 1.32.0`, `numpy 1.26.4`).
- `.venv-audio` (`scripts/verify_phase0.py --mode audio`): PASS (`torch 2.14.1+cu130`, `onnxruntime-gpu 1.32.0`, `numpy 1.26.4`, `msst` `mel_band_roformer` + `bandit`).
