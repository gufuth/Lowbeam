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

/// <summary>Honest runtime probe checking actual binaries, weights, and CUDA venvs on disk.</summary>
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
        ToolHealthEntry audio = new(
            "Audio CUDA Python",
            File.Exists(audioPy),
            File.Exists(audioPy) ? audioPy : "Missing .venv-audio");

        string whisperDir = LowbeamPaths.WhisperCppDirectory;
        string whisperExe = Path.Combine(whisperDir, "whisper-cli.exe");
        bool hasWhisperBin = File.Exists(whisperExe) &&
            Directory.Exists(whisperDir) &&
            Directory.EnumerateFiles(whisperDir, "ggml-*.bin").Any();
        ToolHealthEntry whisper = new(
            "Whisper CUDA",
            hasWhisperBin,
            hasWhisperBin ? whisperDir : "whisper-cli.exe or ggml-*.bin missing");

        string dfExe = Path.Combine(LowbeamPaths.ToolsRoot, "deepfilter", "deep-filter.exe");
        ToolHealthEntry deepFilter = new(
            "DeepFilterNet3",
            File.Exists(dfExe),
            File.Exists(dfExe) ? dfExe : "deep-filter.exe missing");

        bool hasEsrgan = File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "realesrgan", "realesrgan-ncnn-vulkan.exe"));
        bool hasRife = File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "rife", "rife-ncnn-vulkan.exe"));
        bool hasDarkIr = File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "DarkIR", "models", "DarkIR_384.pt"));
        bool hasProPainter = File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "propainter", "weights", "ProPainter.pth"));
        bool hasResemble = File.Exists(Path.Combine(LowbeamPaths.ToolsRoot, "resemble", "venv", "Scripts", "resemble-enhance.exe"));
        bool hasSiglip2 = File.Exists(LowbeamPaths.Siglip2Script);
        bool enhReady = hasEsrgan && hasRife && hasDarkIr;
        ToolHealthEntry enhance = new(
            "AI Vision & Voice Tools",
            enhReady,
            enhReady
                ? $"ESRGAN/RIFE/DarkIR Ready · ProPainter={hasProPainter} · Resemble={hasResemble} · SigLIP2={hasSiglip2}"
                : $"ESRGAN={hasEsrgan}, RIFE={hasRife}, DarkIR={hasDarkIr}, ProPainter={hasProPainter}, Resemble={hasResemble}");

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

    private static string FindLlamaServer()
    {
        string? env = Environment.GetEnvironmentVariable("LOWBEAM_LLAMA_SERVER");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        string backendsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".lmstudio",
            "extensions",
            "backends");
        if (!Directory.Exists(backendsRoot))
        {
            return string.Empty;
        }

        try
        {
            return Directory.EnumerateFiles(backendsRoot, "llama-server.exe", SearchOption.AllDirectories)
                .FirstOrDefault() ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
