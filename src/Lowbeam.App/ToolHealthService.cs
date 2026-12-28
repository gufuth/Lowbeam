using System.IO;

namespace Lowbeam.App;

internal sealed record ToolHealthEntry(string Name, bool Ready, string Detail);

internal sealed record ToolHealthReport(
    ToolHealthEntry LibMpv,
    ToolHealthEntry Ffmpeg,
    ToolHealthEntry GpuSession,
    ToolHealthEntry VisionPython,
    ToolHealthEntry AudioPython,
    ToolHealthEntry WhisperCuda,
    ToolHealthEntry DeepFilterNet,
    ToolHealthEntry EnhanceBinaries,
    ToolHealthEntry LocalLlm);

/// <summary>Honest runtime probe checking actual binaries, hydrated 2026 weights, and CUDA venvs on disk.</summary>
internal static class ToolHealthService
{
    internal static ToolHealthReport Inspect()
    {
        string? mpvDir = MpvEngine.FindDirectory();
        ToolHealthEntry libMpv = new(
            "libmpv",
            mpvDir is not null,
            mpvDir is not null ? Path.Combine(mpvDir, "libmpv-2.dll") : "libmpv-2.dll not found");

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        ToolHealthEntry ffmpeg = new("FFmpeg", ff.Ready, ff.Ready ? ff.FfmpegPath : ff.Summary);

        string? gpuName = GpuPicker.PickName();
        bool hwVisible = GpuPicker.HardwareVisible;
        bool rdp = GpuPicker.IsRemoteSession;
        ToolHealthEntry gpuSession = new(
            "GPU & Session",
            hwVisible,
            $"{gpuName ?? "Software renderer"} · {(rdp ? "RDP (fast profile)" : "Local")}");

        string visionPy = LowbeamPaths.VisionPython;
        ToolHealthEntry vision = new(
            "Vision CUDA Python",
            File.Exists(visionPy),
            File.Exists(visionPy) ? visionPy : "Missing .venv-vision");

        string audioPy = LowbeamPaths.AudioPython;
        string qwenPy = LowbeamPaths.QwenPython;
        ToolHealthEntry audio = new(
            "Audio & Qwen CUDA Python",
            File.Exists(audioPy) && File.Exists(qwenPy),
            $"Audio={(File.Exists(audioPy) ? "OK" : "missing")} · Qwen={(File.Exists(qwenPy) ? "OK" : "missing")}");

        string whisperDir = LowbeamPaths.WhisperCppDirectory;
        string toolsWhisperDir = Path.Combine(LowbeamPaths.ToolsRoot, "whispercpp");
        string? whisperExe = new[]
        {
            Path.Combine(whisperDir, "v1.9.5", "build-community", "bin", "Release", "whisper-cli.exe"),
            Path.Combine(whisperDir, "whisper-cli.exe"),
            Path.Combine(toolsWhisperDir, "whisper-cli.exe")
        }.FirstOrDefault(File.Exists);
        string? whisperModel = new[]
        {
            whisperDir,
            Path.Combine(whisperDir, "Models"),
            Path.Combine(whisperDir, "models"),
            Path.Combine(toolsWhisperDir, "models")
        }.Where(Directory.Exists)
         .SelectMany(d => Directory.EnumerateFiles(d, "ggml-*.bin"))
         .FirstOrDefault(p => !Path.GetFileName(p).Contains("silero-vad", StringComparison.OrdinalIgnoreCase));
        bool hasWhisperBin = whisperExe is not null && whisperModel is not null;
        bool hasFasterWhisper = File.Exists(LowbeamPaths.WhisperBilingualScript);
        bool hasParakeet = File.Exists(LowbeamPaths.ParakeetAsrScript);
        ToolHealthEntry whisper = new(
            "Whisper & Parakeet ASR",
            hasWhisperBin || hasFasterWhisper,
            hasWhisperBin || hasFasterWhisper
                ? $"faster-whisper large-v3={hasFasterWhisper} · {(whisperModel is not null ? Path.GetFileName(whisperModel) : "ggml-missing")} · Parakeet v3={hasParakeet}"
                : "whisper-cli.exe / ggml-*.bin and whisper_bilingual.py missing");

        string componentsDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components");
        string dfExe = new[]
        {
            Path.Combine(componentsDir, "DeepFilter", "deep-filter.exe"),
            Path.Combine(LowbeamPaths.ToolsRoot, "deepfilter", "deep-filter.exe")
        }.FirstOrDefault(File.Exists) ?? Path.Combine(componentsDir, "DeepFilter", "deep-filter.exe");
        ToolHealthEntry deepFilter = new(
            "DeepFilterNet3",
            File.Exists(dfExe),
            File.Exists(dfExe) ? dfExe : "deep-filter.exe missing");

        string modelsDir = Path.Combine(componentsDir, "Models");
        string audioModelsDir = Path.Combine(componentsDir, "AudioModels");
        bool hasDarkIr = File.Exists(Path.Combine(componentsDir, "DarkIR", "models", "DarkIR_384.pt"))
            || File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "DarkIR", "models", "DarkIR_384.pt"));
        bool hasProPainter = File.Exists(Path.Combine(componentsDir, "ProPainter", "weights", "ProPainter.pth"))
            || File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "propainter", "weights", "ProPainter.pth"));
        bool hasResemble = File.Exists(LowbeamPaths.ResembleScript) &&
            (Directory.Exists(Path.Combine(audioModelsDir, "resemble_enhancer_stage2")) ||
             Directory.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "resemble", "venv", "Lib", "site-packages", "resemble_enhance", "model_repo", "enhancer_stage2")));
        bool hasBiRefNet = File.Exists(Path.Combine(modelsDir, "BiRefNet", "birefnet.onnx"));
        bool hasLaMa = File.Exists(Path.Combine(modelsDir, "LaMa", "lama.onnx"));
        bool hasUpscale = EnhanceCopyService.FindUpscaleModel() is not null;
        bool hasRife426 = File.Exists(Path.Combine(modelsDir, "RIFE", "rife-v4.26", "train_log", "flownet.pkl"));
        bool hasRoformer = File.Exists(Path.Combine(audioModelsDir, "model_mel_band_roformer_ep_3005_sdr_11.4360.ckpt"));
        bool hasSubRoformer = File.Exists(Path.Combine(audioModelsDir, "sub_roformer_base_4stem.ckpt"))
            && File.Exists(Path.Combine(audioModelsDir, "subroformer_base_4stem.yaml"));
        bool hasScFormer = File.Exists(Path.Combine(audioModelsDir, "scformer_fp16_musdb_moises_sdr_9.3759.ckpt"))
            && File.Exists(Path.Combine(audioModelsDir, "scformer_fp16_musdb_moises_sdr_9.3759.yaml"));
        bool hasPulse = File.Exists(Path.Combine(modelsDir, "PULSE", "4xLocalSRPhoto_PULSE-96x12.onnx"))
            || File.Exists(Path.Combine(modelsDir, "PULSE", "4xLocalSRPhoto_PULSE-64x8.onnx"));
        bool hasPmrf = Directory.Exists(Path.Combine(modelsDir, "PMRF", "repo"))
            && Directory.Exists(Path.Combine(modelsDir, "PMRF", "facexlib_weights"));
        bool hasMossFormer = File.Exists(LowbeamPaths.MossFormerScript);
        bool hasOcr = File.Exists(LowbeamPaths.OcrFrameScript);
        bool hasDiarize = File.Exists(LowbeamPaths.DiarizeScript);
        bool hasSiglip2 = File.Exists(LowbeamPaths.Siglip2Script);
        bool hasCodeFormer = EnhanceCopyService.FindCodeFormerModel() is not null && File.Exists(LowbeamPaths.CodeFormerVideoScript);
        bool hasSam2Fx = EnhanceCopyService.FindSam2ModelDir() is not null && File.Exists(LowbeamPaths.Sam2FxScript);
        bool hasMatAnyone2 = EnhanceCopyService.FindMatAnyone2Dir() is not null && File.Exists(LowbeamPaths.MatAnyoneCutoutScript);
        bool hasDepthV2 = EnhanceCopyService.FindDepthV2ModelDir() is not null && File.Exists(LowbeamPaths.DepthBokehScript);
        bool hasQwenTts = File.Exists(LowbeamPaths.QwenPython) && EnhanceCopyService.FindQwenTtsModelDir() is not null && File.Exists(LowbeamPaths.VoiceDubSwapScript);
        bool hasOmniGen = EnhanceCopyService.FindOmniGenModelDir() is not null && File.Exists(LowbeamPaths.PhotoPromptEditScript);

        bool enhReady = hasDarkIr && hasBiRefNet && hasLaMa && hasUpscale && hasRife426 && (hasSubRoformer || hasRoformer) && hasResemble
            && hasCodeFormer && hasSam2Fx && hasMatAnyone2 && hasDepthV2 && hasQwenTts && hasOmniGen;
        ToolHealthEntry enhance = new(
            "2026 Vision & Audio AI",
            enhReady,
            $"DarkIR={hasDarkIr}, BiRefNet={hasBiRefNet}, LaMa={hasLaMa}, Upscale={hasUpscale}, PULSE={hasPulse}, PMRF={hasPmrf}, CodeFormer={hasCodeFormer}, SAM2FX={hasSam2Fx}, MatAnyone2={hasMatAnyone2}, DepthV2={hasDepthV2}, Qwen3TTS={hasQwenTts}, OmniGen={hasOmniGen}, RIFE4.26={hasRife426}, SubRoformer={hasSubRoformer}, RoFormer={hasRoformer}, Resemble={hasResemble}, MossFormer2={hasMossFormer}, ProPainter={hasProPainter}, SigLIP2={hasSiglip2}, RapidOCR={hasOcr}, Speakers={hasDiarize}");

        string llamaServer = LocalLlmTranslationService.FindLlamaServer();
        string llamaModel = LocalLlmTranslationService.FindTranslationModel();
        bool hasLlm = !string.IsNullOrEmpty(llamaServer) && !string.IsNullOrEmpty(llamaModel);
        ToolHealthEntry llm = new(
            "Local LLM (llama-server)",
            hasLlm,
            hasLlm ? $"{Path.GetFileName(llamaServer)} + {Path.GetFileName(llamaModel)}" : "llama-server.exe or GGUF model not found");

        return new ToolHealthReport(
            libMpv,
            ffmpeg,
            gpuSession,
            vision,
            audio,
            whisper,
            deepFilter,
            enhance,
            llm);
    }
}
