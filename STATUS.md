# Lowbeam v2 — Operational Status

## Current Phase
- **Phase 2 (Complete — Pending Adversarial Review):** Chunked `Bandit+ DNR` audio separation, lossless `DeepFilterNet3` mux (`-c:v copy`), fixed-VAD Whisper transcription + 4s chunk overlap, `CED` ONNX sound event tagger, and ephemeral CUDA `llama-server.exe` translation.
- **Next:** Phase 2 Adversarial Review → Phase 3 (Optimized Video & Image AI Tools: DarkIR pipes/BF16/NVENC, `BiRefNet`, `Restormer` deblur, `RTX VSR` + `ArtCNN`/`Anime4K` + `Spandrel`, `LaMa`, Zoom Box + Before/After slider).

## Verified Checks (Phase 2)
- `dotnet build Lowbeam.slnx`: **0 warnings, 0 errors** (.NET SDK `10.0.404`).
- `Lowbeam.AcceptanceTests.exe`: `46/58` passed (all 8 Phase 1 + Phase 2 checks PASS, including `LlmBatchTranslationParserValidatesExactCueMapping`, `TranscriptionCacheKeySeparatesMusicRemovalAndTranslation`, `JobRowAllowsCancelWhenQueued`, and `SubtitleCleanerDropsRepetitionLoops`).
- **Live `Bandit+ DNR` (`python/audio_separate.py --mode speech_effects`):** PASS (`PEAK_VRAM_MB=853`, 60s chunked streaming with 2s Hann overlap-add, live `PROGRESS` stdout).
- **Live `DeepFilterNet3`:** PASS (`deep-filter.exe -D`, lossless `-c:v copy` muxing).
- **Live Whisper Fixed-VAD (`faster-whisper large-v3-turbo` CUDA + `whisper-cli.exe`):** PASS (`0` hallucination segments over 60s music-only, 100% word accuracy on English speech with exact timestamps).
- **Live Ephemeral `llama-server.exe` (`gemma-4-12B-it-QAT-Q4_0.gguf` `-ngl 99 -c 8192 -ctk q8_0 -ctv q8_0 -fa on --reasoning-budget 0`):** PASS (natural ES/FR/PT-BR → EN `[1]..[3]` translations, exits to `0 MB` idle compute VRAM).
- `nvidia-smi --query-compute-apps`: empty (`0 MB` idle compute VRAM).

## Verified Checks (Phase 0 & Phase 1)
- `Lowbeam.App.exe` + `libmpv-2.dll`: loads and initializes cleanly (`mpv_client_api_version 2.6`); 3 simultaneous instances verified.
- `.venv-vision` & `.venv-audio`: CUDA verified (`torch 2.14.1+cu130`, `onnxruntime-gpu 1.32.0`, `numpy 1.26.4`).
