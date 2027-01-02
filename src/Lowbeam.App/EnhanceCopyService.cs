using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Lowbeam.App;

/// <summary>One "make a better copy" tool, in plain words.</summary>
internal sealed record EnhanceTool(string Id, string Label, string Plain, string Suffix, string FolderName, string ExeName, string? Script = null, string Venv = "enhance_venv");

/// <summary>
/// Makes a NEW improved copy of a stretch of the current video with a local AI tool
/// (RealPLKSR/Spandrel, Real-ESRGAN, RIFE, DarkIR). Frames go out to PNG, the tool runs on the graphics card, frames are
/// put back together with the original sound. The original is never touched, an existing file is never
/// overwritten (temp file, then rename), cancelling kills the whole worker tree, and only one job runs at a time.
/// </summary>
internal static class EnhanceCopyService
{
    internal const double MaxSeconds = 60;
    internal const double MaxVideoSeconds = 600;
    /// <summary>SeedVR2 3B renders at roughly 0.1 frames a second on a 12 GB card, so it is limited to short sections.</summary>
    internal const double MaxSeedVr2Seconds = 120;
    internal const double MaxAudioSeconds = 3600;

    // Leave half the processor free so the film keeps playing while a copy is made.
    private static readonly string HalfTheCores = Math.Max(2, Environment.ProcessorCount / 2).ToString(CultureInfo.InvariantCulture);
    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromMinutes(45);

    internal static readonly IReadOnlyList<EnhanceTool> Tools =
    [
        new("stabilize", "Stabilize shaky video", "Smooths handheld camera shake in 2 passes using FFmpeg vidstab (0% GPU).", "stabilized", "", ""),
        new("fast_sharper", "Quick Clean & Sharpen (SPAN-ldl)", "Ultra-fast 2× live-action cleaner & sharpener (SPAN-ldl + temporal denoise). Seconds, not minutes.", "quick sharp", "", "", "spandrel_upscale.py"),
        new("sharper", "Bigger and sharper", "Twice the size with extra detail, not a stretch. Uses RealPLKSR on CUDA when installed.", "sharper", "realesrgan", "realesrgan-ncnn-vulkan.exe"),
        new("seedvr2", "Potato Video Rescue (SeedVR2 3B)", "ByteDance SeedVR2 3B diffusion restorer for rescuing blurry or compressed footage without ghosting (slow).", "seedvr2", "", "", "seedvr2_rescue.py"),
        new("codeformer", "Fix blurry faces (CodeFormer)", "Refines blurry or splotchy faces across the video while keeping the real person's identity.", "faces fixed", "", "", "codeformer_video.py"),
        new("depth_bokeh", "Cinematic Portrait Blur (Depth)", "Adds smooth DSLR background blur while keeping foreground subjects sharp.", "portrait blur", "", "", "depth_bokeh.py"),
        new("smoother", "Smoother motion", "Doubles the frames so pans and fast action flow (RIFE v4.26).", "smoother", "rife", "rife-ncnn-vulkan.exe"),
        new("denoise", "Clean grain (FastDVDnet)", "Removes heavy film grain & noise across 5 frames cleanly without ghosting.", "clean grain", "", "", "fastdvdnet_denoise.py"),
        // Sound: strips hiss, hum and room noise from the voices, keeps the picture as it is.
        new("voices", "Save noise-free copy", "Takes hiss, hum, fans and room noise out of the sound so talking is clearer. The picture is kept as it is.", "clean voices", "deepfilter", "deep-filter.exe"),
        // Python tools: about 10 to 15 seconds per picture, so they work on the frame you are looking at.
        new("clean", "Clean this frame", "Removes noise and grain from the picture on screen. Saves a PNG.", "clean", "", "", "restormer.py"),
        new("deblur", "Fix motion blur", "Sharpens motion blur in the picture on screen using Restormer. Saves a PNG.", "deblurred", "", "", "restormer.py"),
        new("faces", "Fix faces in this frame", "Restores blurry or damaged faces in the picture on screen. Saves a PNG.", "faces", "", "", "pmrf_faces.py"),
        new("colour", "Colorize this frame", "Adds natural color to a black-and-white frame on screen. Saves a PNG.", "colorized", "", "", "ddcolor.py"),
        new("cutout", "Remove the background", "Cuts the person or object out of the picture on screen and saves a PNG with a see-through background.", "no background", "", "", "birefnet_cutout.py"),
        // Sound: splits voices + effects from music & singing, keeping both as separate sound tracks.
        new("stems", "Remove music & singing (keep voices)", "Takes music and singing out while keeping spoken dialogue and natural room sound, and saves a new copy.", "voice and music", "", "", "audio_separate.py"),
        new("lavasr", "Rescue Muffled Voice (LavaSR 48 kHz)", "Restores crisp clarity to muffled, distant, or phone-recorded voices at 48 kHz without inventing gibberish.", "clear voice 48k", "", "", "lavasr_rescue.py"),
        new("resemble", "Studio voice restore (Resemble AI)", "Rebuilds muffled, noisy, or thin speech into studio-clear audio without re-encoding video.", "studio voice", "", "", "resemble_voice.py"),
        new("mossformer", "Archival / De-Reverb Rescue (MossFormer2)", "Removes heavy room echo and archival noise at 48 kHz without re-encoding video.", "archival clean", "", "", "mossformer_rescue.py")
    ];

    private static string ToolsRoot => LowbeamPaths.ToolsRoot;

    internal static double ResembleMix { get; set; } = 0.45;
    internal static bool ResembleChainMossFormer { get; set; }
    internal static string StemEngine { get; set; } = "bandit_v2";
    internal static double CodeFormerFidelity { get; set; } = 0.65;
    internal static string DepthBokehStrength { get; set; } = "medium";

    // Single-flight deduplication with ref-counted cancellation so Live "Remove music & singing" and Subtitles
    // "Clean loud music first" share one GPU run; cancelling one caller never aborts another active waiter.
    private sealed class InFlightSplitEntry
    {
        public readonly CancellationTokenSource JobCts = new();
        public int ActiveWaiters;
        public Task<bool> Task = System.Threading.Tasks.Task.FromResult(false);
    }

    private static readonly object InFlightSplitLock = new();
    private static readonly Dictionary<string, InFlightSplitEntry> InFlightSplits = new(StringComparer.OrdinalIgnoreCase);

    internal static string? FindFastUpscaleModel()
    {
        string upscaleDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "Upscale");
        if (!Directory.Exists(upscaleDir))
        {
            return null;
        }
        List<string> files = Directory.EnumerateFiles(upscaleDir, "*.safetensors")
            .Concat(Directory.EnumerateFiles(upscaleDir, "*.pth"))
            .ToList();
        return files.FirstOrDefault(f => Path.GetFileName(f).Contains("span_multijpg_ldl", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(f => Path.GetFileName(f).Contains("span", StringComparison.OrdinalIgnoreCase))
            ?? FindUpscaleModel();
    }

    internal static string? FindUpscaleModel()
    {
        string upscaleDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "Upscale");
        if (!Directory.Exists(upscaleDir))
        {
            return null;
        }
        List<string> files = Directory.EnumerateFiles(upscaleDir, "*.safetensors")
            .Concat(Directory.EnumerateFiles(upscaleDir, "*.pth"))
            .ToList();
        return files.FirstOrDefault(f => Path.GetFileName(f).Contains("realplksr", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault();
    }
    internal static string? FindSeedVr2Repo()
    {
        string repo = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "SeedVR2", "repo");
        return File.Exists(Path.Combine(repo, "inference_cli.py")) ? repo : null;
    }

    internal static string? FindSeedVr2Model()
    {
        string modelsDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "SeedVR2", "models", "SEEDVR2");
        string fp8 = Path.Combine(modelsDir, "seedvr2_ema_3b_fp8_e4m3fn.safetensors");
        string q4 = Path.Combine(modelsDir, "seedvr2_ema_3b-Q4_K_M.gguf");
        string vae = Path.Combine(modelsDir, "ema_vae_fp16.safetensors");
        if (!File.Exists(vae)) return null;
        return File.Exists(fp8) ? fp8 : (File.Exists(q4) ? q4 : null);
    }

    internal static string? FindFastDvdNetModel()
    {
        string path = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "Denoise", "fastdvdnet.pth");
        return File.Exists(path) ? path : null;
    }

    internal static string? FindCodeFormerModel()
    {
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "EnhanceWeights");
        string cf = Path.Combine(dir, "codeformer.pth");
        string det = Path.Combine(dir, "detection_Resnet50_Final.pth");
        string parse = Path.Combine(dir, "parsing_parsenet.pth");
        return File.Exists(cf) && File.Exists(det) && File.Exists(parse) ? cf : null;
    }

    internal static string? FindSam2ModelDir()
    {
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "SAM2", "sam2.1-hiera-tiny");
        return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "config.json")) ? dir : null;
    }

    internal static string? FindDepthV2ModelDir()
    {
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "DepthV2", "small");
        return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "config.json")) ? dir : null;
    }

    internal static string? FindMatAnyone2Dir()
    {
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "MatAnyone2");
        return Directory.Exists(Path.Combine(dir, "weights")) && Directory.Exists(Path.Combine(dir, "repo")) ? dir : null;
    }

    internal static string? FindQwenTtsModelDir()
    {
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "Qwen3TTS", "0.6B-Base");
        return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "config.json")) ? dir : null;
    }

    internal static string? FindOmniGenModelDir()
    {
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "OmniGen");
        return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "model_index.json")) ? dir : null;
    }

    private static string VenvPythonFor(EnhanceTool tool)
    {
        if (tool.Id is "fast_sharper" or "sharper" or "codeformer" or "depth_bokeh" or "smoother" or "denoise" or "clean" or "deblur" or "faces" or "colour" or "cutout" && File.Exists(LowbeamPaths.VisionPython))
        {
            return LowbeamPaths.VisionPython;
        }
        if (tool.Id is "stems" or "lavasr" or "resemble" or "mossformer" && File.Exists(LowbeamPaths.AudioPython))
        {
            return LowbeamPaths.AudioPython;
        }
        return Path.Combine(ToolsRoot, tool.Venv, "Scripts", "python.exe");
    }

    internal static async Task<string> CreateStillAsync(
        EnhanceTool tool, string media, double atSeconds, FfmpegRuntimeValidation ffmpeg,
        Action<string> status, CancellationToken cancellation)
    {
        string script = tool.Id switch
        {
            "cutout" => LowbeamPaths.BiRefNetScript,
            "faces" => LowbeamPaths.PmrfFacesScript,
            "clean" or "deblur" when File.Exists(LowbeamPaths.RestormerScript) => LowbeamPaths.RestormerScript,
            "colour" when File.Exists(LowbeamPaths.DdColorScript) => LowbeamPaths.DdColorScript,
            _ => Path.Combine(ToolsRoot, "enhance_wrappers", tool.Script!)
        };
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                SweepStale();
                string work = Path.Combine(Path.GetTempPath(), "lowbeam_enh_" + Guid.NewGuid().ToString("N"));
                string dir = Path.GetDirectoryName(media)!;
                string baseName = $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix} {TimeSpan.FromSeconds(atSeconds):m\\-ss})";
                string target = Path.Combine(dir, baseName + ".png");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{baseName} {n}.png");
                }

                try
                {
                    Directory.CreateDirectory(work);
                    string frame = Path.Combine(work, "frame.png");
                    string result = Path.Combine(work, "result.png");
                    ctx.ReportProgress(15, "Grabbing frame…");
                    status("Grabbing the frame…");
                    await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken, "-hide_banner", "-loglevel", "error", "-y",
                        "-ss", atSeconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", media, "-frames:v", "1", frame);
                    if (!File.Exists(frame))
                    {
                        throw new InvalidDataException("Could not grab the frame.");
                    }

                    ctx.ReportProgress(35, "Running AI model…");
                    status($"{tool.Label}: working on one picture. About 15 seconds.");
                    List<string> scriptArgs = [script, "--input", frame, "--output", result];
                    if (tool.Id == "clean")
                    {
                        scriptArgs.AddRange(["--task", "Real_Denoising"]);
                    }
                    else if (tool.Id == "deblur")
                    {
                        scriptArgs.AddRange(["--task", "Motion_Deblurring"]);
                    }

                    try
                    {
                        await RunAsync(VenvPythonFor(tool), folder: Path.GetDirectoryName(script), jobToken, scriptArgs.ToArray());
                    }
                    catch (InvalidOperationException) when (tool.Id == "faces")
                    {
                        throw new InvalidDataException("No faces were detected in this frame.");
                    }
                    if (!File.Exists(result) || new FileInfo(result).Length < 1024)
                    {
                        throw new InvalidDataException(tool.Id == "faces"
                            ? "No faces were detected in this frame."
                            : $"{tool.Label} produced no picture.");
                    }

                    File.Move(result, target, overwrite: false);
                    return target;
                }
                finally
                {
                    RemoveFolder(work);
                }
            },
            cancellation,
            p => p);
    }

    internal static bool IsBusy => GpuJobCoordinator.Shared.IsBusy;

    internal static void KillAll() => GpuJobCoordinator.Shared.KillAllTrackedProcesses();

    private static IEnumerable<string> Roots()
    {
        string? fromEnvironment = Environment.GetEnvironmentVariable("LOWBEAM_TOOLS_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            yield return fromEnvironment;
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "Components");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "PROJECT ZERO", "tools");
    }

    internal static string? FindToolFolder(EnhanceTool tool)
    {
        if (tool.Id == "stabilize")
        {
            FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
            return ff.Ready ? Path.GetDirectoryName(ff.FfmpegPath) : null;
        }

        if (tool.Id == "fast_sharper" &&
            FindFastUpscaleModel() is not null &&
            File.Exists(LowbeamPaths.VisionPython) &&
            File.Exists(LowbeamPaths.SpandrelUpscaleScript))
        {
            return LowbeamPaths.PythonScriptsDir;
        }

        if (tool.Id == "sharper" &&
            FindUpscaleModel() is not null &&
            File.Exists(LowbeamPaths.VisionPython) &&
            File.Exists(LowbeamPaths.SpandrelUpscaleScript))
        {
            return LowbeamPaths.PythonScriptsDir;
        }

        if (tool.Id == "smoother")
        {
            string rifeV426Pkl = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "RIFE", "rife-v4.26", "train_log", "flownet.pkl");
            if (File.Exists(rifeV426Pkl) && File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.RifeV426Script))
            {
                return LowbeamPaths.PythonScriptsDir;
            }
        }

        if (tool.Id == "denoise")
        {
            return FindFastDvdNetModel() is not null && File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.FastDvdNetScript)
                ? LowbeamPaths.PythonScriptsDir
                : null;
        }

        if (tool.Id == "seedvr2")
        {
            return FindSeedVr2Repo() is not null && FindSeedVr2Model() is not null &&
                   File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.SeedVr2Script)
                ? LowbeamPaths.PythonScriptsDir
                : null;
        }

        if (tool.Id == "codeformer")
        {
            return FindCodeFormerModel() is not null &&
                   File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.CodeFormerVideoScript)
                ? LowbeamPaths.PythonScriptsDir
                : null;
        }

        if (tool.Id == "depth_bokeh")
        {
            return FindDepthV2ModelDir() is not null &&
                   File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.DepthBokehScript)
                ? LowbeamPaths.PythonScriptsDir
                : null;
        }

        if (tool.Script is not null)
        {
            string scriptPath = tool.Id switch
            {
                "stems" => LowbeamPaths.AudioSeparateScript,
                "lavasr" => LowbeamPaths.LavaSrScript,
                "cutout" => LowbeamPaths.BiRefNetScript,
                "resemble" => LowbeamPaths.ResembleScript,
                "mossformer" => LowbeamPaths.MossFormerScript,
                "faces" => LowbeamPaths.PmrfFacesScript,
                "denoise" => LowbeamPaths.FastDvdNetScript,
                "clean" or "deblur" when File.Exists(LowbeamPaths.RestormerScript) => LowbeamPaths.RestormerScript,
                "colour" when File.Exists(LowbeamPaths.DdColorScript) => LowbeamPaths.DdColorScript,
                _ => Path.Combine(ToolsRoot, "enhance_wrappers", tool.Script)
            };
            return File.Exists(VenvPythonFor(tool)) && File.Exists(scriptPath) ? LowbeamPaths.PythonScriptsDir : null;
        }

        foreach (string root in Roots())
        {
            string folder = Path.Combine(root, tool.FolderName);
            if (File.Exists(Path.Combine(folder, tool.ExeName)))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>Plain-words reason a tool cannot run right now, or null when it can.</summary>
    internal static string? WhyNot(EnhanceTool tool)
    {
        if (FindToolFolder(tool) is null)
        {
            return $"{tool.Label} is not installed on this PC.";
        }

        return null;
    }

    internal static async Task<string> CreateAsync(
        EnhanceTool tool, string media, double startSeconds, double seconds,
        FfmpegRuntimeValidation ffmpeg, Action<string> status, CancellationToken cancellation,
        bool useCloudGpu = false)
    {
        if (useCloudGpu && tool.Id is "sharper" or "smoother")
        {
            string dir = Path.GetDirectoryName(media)!;
            string target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix}).mp4");
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix} {n}).mp4");
            }

            return await CloudGpuService.RunCloudVideoJobAsync(
                tool.Id,
                tool.Label,
                media,
                startSeconds,
                Math.Clamp(seconds, 1, 600),
                target,
                maskPath: null,
                ffmpeg,
                status,
                cancellation).ConfigureAwait(false);
        }

        string? folder = FindToolFolder(tool) ?? throw new InvalidOperationException(WhyNot(tool));
        if (tool.Id == "stabilize")
        {
            return await CreateStabilizeAsync(tool, media, startSeconds, seconds, ffmpeg, status, cancellation);
        }

        if (tool.Id == "stems")
        {
            return await CreateStemsAsync(tool, media, startSeconds, seconds, ffmpeg, status, cancellation);
        }

        if (tool.Id == "lavasr")
        {
            return await CreateAudioPythonToolAsync(tool, LowbeamPaths.LavaSrScript, "Rescuing muffled voice (LavaSR v2 48 kHz)…", media, startSeconds, seconds, status, cancellation);
        }

        if (tool.Id == "resemble")
        {
            return await CreateAudioPythonToolAsync(tool, LowbeamPaths.ResembleScript, "Restoring studio voice clarity (Resemble AI)…", media, startSeconds, seconds, status, cancellation);
        }

        if (tool.Id == "mossformer")
        {
            return await CreateAudioPythonToolAsync(tool, LowbeamPaths.MossFormerScript, "Rescuing archival speech (MossFormer2 48 kHz)…", media, startSeconds, seconds, status, cancellation);
        }

        if (tool.Id == "seedvr2")
        {
            return await CreateSeedVr2Async(tool, media, startSeconds, seconds, status, cancellation);
        }

        if (tool.Script is not null && tool.Id is not ("denoise" or "fast_sharper" or "codeformer" or "depth_bokeh"))
        {
            return await CreateStillAsync(tool, media, startSeconds, ffmpeg, status, cancellation);
        }

        if (tool.Id == "voices")
        {
            return await CreateCleanVoicesAsync(tool, folder, media, startSeconds, seconds, ffmpeg, status, cancellation);
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                SweepStale();
                string work = Path.Combine(Path.GetTempPath(), "lowbeam_enh_" + Guid.NewGuid().ToString("N"));
                string dir = Path.GetDirectoryName(media)!;
                string target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix}).mp4");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix} {n}).mp4");
                }

                string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");
                try
                {
                    seconds = Math.Clamp(seconds, 1, MaxVideoSeconds);
                    string ss = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    string len = seconds.ToString("0.###", CultureInfo.InvariantCulture);

                    string? pipeScript = null;
                    List<string> pipeArgs = [];
                    if (tool.Id == "fast_sharper" && FindFastUpscaleModel() is { } fastModel &&
                        File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.SpandrelUpscaleScript))
                    {
                        pipeScript = LowbeamPaths.SpandrelUpscaleScript;
                        pipeArgs =
                        [
                            pipeScript,
                            "--video-in", media, "--video-out", target,
                            "--start", ss, "--seconds", len,
                            "--prepass", "atadenoise",
                            "--ffmpeg", ffmpeg.FfmpegPath, "--ffprobe", ffmpeg.FfprobePath,
                            "--model", fastModel
                        ];
                    }
                    else if (tool.Id == "sharper" && FindUpscaleModel() is { } upscaleModel &&
                        File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.SpandrelUpscaleScript))
                    {
                        pipeScript = LowbeamPaths.SpandrelUpscaleScript;
                        pipeArgs =
                        [
                            pipeScript,
                            "--video-in", media, "--video-out", target,
                            "--start", ss, "--seconds", len,
                            "--prepass", "hqdn3d",
                            "--ffmpeg", ffmpeg.FfmpegPath, "--ffprobe", ffmpeg.FfprobePath,
                            "--model", upscaleModel
                        ];
                    }
                    else if (tool.Id == "smoother")
                    {
                        string rifeV426Pkl = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "RIFE", "rife-v4.26", "train_log", "flownet.pkl");
                        if (File.Exists(rifeV426Pkl) && File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.RifeV426Script))
                        {
                            pipeScript = LowbeamPaths.RifeV426Script;
                            pipeArgs =
                            [
                                pipeScript,
                                "--video-in", media, "--video-out", target,
                                "--start", ss, "--seconds", len,
                                "--ffmpeg", ffmpeg.FfmpegPath, "--ffprobe", ffmpeg.FfprobePath
                            ];
                        }
                    }
                    else if (tool.Id == "denoise" && FindFastDvdNetModel() is { } denoiseModel &&
                        File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.FastDvdNetScript))
                    {
                        pipeScript = LowbeamPaths.FastDvdNetScript;
                        pipeArgs =
                        [
                            pipeScript,
                            "--video-in", media, "--video-out", target,
                            "--start", ss, "--seconds", len,
                            "--ffmpeg", ffmpeg.FfmpegPath, "--ffprobe", ffmpeg.FfprobePath,
                            "--model", denoiseModel, "--sigma", "22"
                        ];
                    }
                    else if (tool.Id == "codeformer" && FindCodeFormerModel() is not null &&
                        File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.CodeFormerVideoScript))
                    {
                        pipeScript = LowbeamPaths.CodeFormerVideoScript;
                        pipeArgs =
                        [
                            pipeScript,
                            "--input", media, "--output", target,
                            "--start", ss, "--seconds", len,
                            "--fidelity", Math.Clamp(CodeFormerFidelity, 0.25, 0.90).ToString("0.00", CultureInfo.InvariantCulture),
                            "--ffmpeg", ffmpeg.FfmpegPath, "--ffprobe", ffmpeg.FfprobePath
                        ];
                    }
                    else if (tool.Id == "depth_bokeh" && FindDepthV2ModelDir() is { } depthDir &&
                        File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.DepthBokehScript))
                    {
                        pipeScript = LowbeamPaths.DepthBokehScript;
                        pipeArgs =
                        [
                            pipeScript,
                            "--video-in", media, "--video-out", target,
                            "--start", ss, "--seconds", len,
                            "--strength", string.IsNullOrWhiteSpace(DepthBokehStrength) ? "medium" : DepthBokehStrength,
                            "--model-dir", depthDir,
                            "--ffmpeg", ffmpeg.FfmpegPath, "--ffprobe", ffmpeg.FfprobePath
                        ];
                    }

                    if (pipeScript is not null)
                    {
                        ctx.ReportProgress(5, $"Streaming {tool.Label} on GPU…");
                        status($"{tool.Label}: streaming straight through GPU (no temp PNG dump)…");
                        await RunStreamingAsync(
                            LowbeamPaths.VisionPython,
                            Path.GetDirectoryName(pipeScript),
                            jobToken,
                            line => ReportDirectPipeProgress(ctx, status, tool.Label, line),
                            ctx,
                            pipeArgs.ToArray());
                        if (!File.Exists(target) || new FileInfo(target).Length < 1024)
                        {
                            throw new InvalidDataException("The finished copy was empty.");
                        }
                        ctx.ReportProgress(100, "Done");
                        return target;
                    }

                    string inDir = Path.Combine(work, "in");
                    string outDir = Path.Combine(work, "out");
                    Directory.CreateDirectory(inDir);
                    Directory.CreateDirectory(outDir);

                    ctx.ReportProgress(5, "Reading video…");
                    status("Reading the video…");
                    (double fps, int width, int height) = await ProbeAsync(ffmpeg.FfprobePath, media, jobToken);

                    ctx.ReportProgress(15, "Splitting frames…");
                    status("Splitting into pictures…");
                    await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken,
                        "-hide_banner", "-loglevel", "error", "-y", "-ss", ss, "-t", len, "-i", media, "-map", "0:v:0",
                        "-threads", HalfTheCores, "-fps_mode", "cfr", "-vf", $"fps={fps.ToString("0.####", CultureInfo.InvariantCulture)}",
                        "-compression_level", "1", Path.Combine(inDir, "%08d.png"));
                    int frames = Directory.GetFiles(inDir, "*.png").Length;
                    if (frames == 0)
                    {
                        throw new InvalidDataException("No pictures could be read from this stretch.");
                    }

                    ctx.ReportProgress(35, $"Running {tool.Label}…");
                    status($"{tool.Label}: working on {frames} pictures. The graphics card is busy; keep watching meanwhile.");
                    string exe = Path.Combine(folder, tool.ExeName);
                    double outFps = fps;
                    string scale = "scale=trunc(iw/2)*2:trunc(ih/2)*2";
                    switch (tool.Id)
                    {
                        case "sharper":
                            {
                                await RunAsync(exe, folder, jobToken, "-i", inDir, "-o", outDir, "-n", "realesrgan-x4plus", "-s", "2", "-f", "png",
                                    "-m", Path.Combine(folder, "models"));
                                break;
                            }
                        case "smoother":
                            {
                                await RunAsync(exe, folder, jobToken, "-i", inDir, "-o", outDir, "-m", Path.Combine(folder, "rife-v4.6"), "-f", "%08d.png");
                                outFps = fps * 2;
                                break;
                            }
                        default:
                            throw new InvalidOperationException($"Unsupported video enhancement tool: {tool.Id}");
                    }

                    int made = Directory.GetFiles(outDir, "*.png").Length;
                    if (made == 0)
                    {
                        throw new InvalidDataException($"{tool.Label} produced no pictures.");
                    }

                    ctx.ReportProgress(85, "Encoding video…");
                    status("Putting the video back together with its sound…");
                    List<string> args =
                    [
                        "-hide_banner", "-loglevel", "error", "-n",
                        "-framerate", outFps.ToString("0.####", CultureInfo.InvariantCulture), "-i", Path.Combine(outDir, "%08d.png"),
                        "-ss", ss, "-t", len, "-i", media,
                        "-map", "0:v:0", "-map", "1:a:0?"
                    ];
                    if (scale.Length > 0)
                    {
                        args.AddRange(["-vf", scale]);
                    }

                    List<string> nvencArgs =
                    [
                        ..args,
                        "-threads", HalfTheCores, "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "17", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", temp
                    ];
                    try
                    {
                        await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken, nvencArgs.ToArray());
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        TryDelete(temp);
                        List<string> cpuArgs =
                        [
                            ..args,
                            "-threads", HalfTheCores, "-c:v", "libx264", "-crf", "16", "-preset", "medium", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", temp
                        ];
                        await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken, cpuArgs.ToArray());
                    }
                    if (!File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("The finished copy was empty.");
                    }

                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                finally
                {
                    TryDelete(temp);
                    TryDelete(target + ".part.mp4");
                    RemoveFolder(work);
                }
            },
            cancellation,
            p => p);
    }

    /// <summary>DeepFilterNet3 voice clean-up: the sound of the stretch goes out as 48 kHz wav, the model
    /// removes the noise, and the stretch is put back together with its picture.</summary>
    private static async Task<string> CreateCleanVoicesAsync(
        EnhanceTool tool, string folder, string media, double startSeconds, double seconds,
        FfmpegRuntimeValidation ffmpeg, Action<string> status, CancellationToken cancellation)
    {
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                SweepStale();
                string work = Path.Combine(Path.GetTempPath(), "lowbeam_enh_" + Guid.NewGuid().ToString("N"));
                bool hasRealVideo = await HasRealVideoAsync(ffmpeg.FfprobePath, media, jobToken);
                string ext = hasRealVideo ? ".mp4" : ".wav";
                string dir = Path.GetDirectoryName(media)!;
                string baseName = Path.GetFileNameWithoutExtension(media);
                string target = Path.Combine(dir, $"{baseName} ({tool.Suffix}){ext}");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{baseName} ({tool.Suffix} {n}){ext}");
                }

                string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part" + ext);
                try
                {
                    seconds = Math.Clamp(seconds, 1, MaxAudioSeconds);
                    string ss = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    string len = seconds.ToString("0.###", CultureInfo.InvariantCulture);
                    string inDir = Path.Combine(work, "in");
                    string outDir = Path.Combine(work, "out");
                    Directory.CreateDirectory(inDir);
                    Directory.CreateDirectory(outDir);
                    string wav = Path.Combine(inDir, "voice.wav");

                    ctx.ReportProgress(15, "Extracting audio…");
                    status("Pulling out the sound…");
                    await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken, "-hide_banner", "-loglevel", "error", "-y",
                        "-ss", ss, "-t", len, "-i", media, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", wav);
                    if (!File.Exists(wav) || new FileInfo(wav).Length < 4096)
                    {
                        throw new InvalidDataException("This video has no sound in that stretch.");
                    }

                    ctx.ReportProgress(45, "Cleaning background noise…");
                    status($"{tool.Label}: removing the noise. A few seconds.");
                    await RunAsync(Path.Combine(folder, tool.ExeName), folder, jobToken, "-D", "-o", outDir, wav);
                    string cleaned = Path.Combine(outDir, "voice.wav");
                    if (!File.Exists(cleaned) || new FileInfo(cleaned).Length < 4096)
                    {
                        throw new InvalidDataException($"{tool.Label} produced no sound.");
                    }

                    ctx.ReportProgress(80, "Muxing video and cleaned audio…");
                    status("Putting the video back together with the cleaned sound…");
                    if (hasRealVideo)
                    {
                        await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken,
                            "-hide_banner", "-loglevel", "error", "-n", "-ss", ss, "-t", len, "-i", media, "-i", cleaned,
                            "-map", "0:v:0?", "-map", "1:a:0", "-c:v", "copy", "-avoid_negative_ts", "make_zero",
                            "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", temp);
                    }
                    else
                    {
                        File.Copy(cleaned, temp, overwrite: true);
                    }
                    if (!File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("The finished copy was empty.");
                    }

                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                finally
                {
                    TryDelete(temp);
                    TryDelete(target + ".part.mp4");
                    RemoveFolder(work);
                }
            },
            cancellation,
            p => p);
    }

    /// <summary>True when the file has a real picture (not just album art on a song).</summary>
    private static async Task<bool> HasRealVideoAsync(string ffprobe, string media, CancellationToken cancellation)
    {
        string text = await RunAsync(ffprobe, folder: null, cancellation, "-v", "error", "-select_streams", "v",
            "-show_entries", "stream=codec_name", "-of", "csv=p=0", media);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(codec => codec is not ("mjpeg" or "png" or "bmp" or "gif" or "jpeg" or "webp"));
    }

    /// <summary>Longest film for live "Remove music &amp; singing" and subtitle music removal (audio_separate.py chunks every 60s).</summary>
    internal const double SubtitleVoiceMaxSeconds = 180 * 60;

    private static string ResolveSeparatedOutput(string workDir, bool forAsr)
    {
        string asrVoice = Path.Combine(workDir, "asr_voice.wav");
        string speechFx = Path.Combine(workDir, "speech_effects.wav");
        string voice = Path.Combine(workDir, "voice.wav");
        if (forAsr)
        {
            return File.Exists(asrVoice) && new FileInfo(asrVoice).Length > 4096 ? asrVoice : string.Empty;
        }
        if (File.Exists(speechFx) && new FileInfo(speechFx).Length > 4096)
        {
            return speechFx;
        }
        return File.Exists(voice) && new FileInfo(voice).Length > 4096 ? voice : string.Empty;
    }

    internal static bool IsSplitInFlight(string outDir)
    {
        lock (InFlightSplitLock)
        {
            return InFlightSplits.ContainsKey(outDir);
        }
    }

    /// <summary>Voices alone (music and singing removed) for live playback and the subtitle writer.
    /// Shares any in-flight split for the same cache folder + engine so live Music Off and Subtitles work in unison.</summary>
    internal static async Task<string?> SeparateVoiceForSubtitlesAsync(
        string media, double seconds, string outDir, CancellationToken cancellation, bool forAsr = false, string? engine = null)
    {
        EnhanceTool? tool = Tools.FirstOrDefault(t => t.Id == "stems");
        if (tool is null || WhyNot(tool) is not null || seconds < 1 || seconds > SubtitleVoiceMaxSeconds)
        {
            return null;
        }

        string effectiveEngine = string.IsNullOrWhiteSpace(engine) ? StemEngine : engine;
        string work = Path.Combine(outDir, "voices");

        InFlightSplitEntry entry;
        lock (InFlightSplitLock)
        {
            if (!InFlightSplits.TryGetValue(outDir, out entry!))
            {
                entry = new InFlightSplitEntry();
                InFlightSplits[outDir] = entry;
                entry.Task = RunSingleFlightSplitAsync(tool, media, seconds, work, effectiveEngine, outDir, entry);
            }
            entry.ActiveWaiters++;
        }

        int released = 0;
        void ReleaseWaiter()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }
            bool shouldCancel = false;
            lock (InFlightSplitLock)
            {
                entry.ActiveWaiters--;
                if (entry.ActiveWaiters <= 0)
                {
                    shouldCancel = true;
                }
            }
            if (shouldCancel)
            {
                try { entry.JobCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        using CancellationTokenRegistration cancelReg = cancellation.Register(ReleaseWaiter);
        try
        {
            bool ok = await entry.Task.WaitAsync(cancellation);
            if (!ok)
            {
                return null;
            }
            string resolved = ResolveSeparatedOutput(work, forAsr);
            return string.IsNullOrEmpty(resolved) ? null : resolved;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            ReleaseWaiter();
        }
    }

    private static async Task<bool> RunSingleFlightSplitAsync(
        EnhanceTool tool, string media, double seconds, string work, string effectiveEngine, string outDir, InFlightSplitEntry entry)
    {
        try
        {
            return await GpuJobCoordinator.Shared.EnqueueAsync(
                "Separate voices",
                Path.GetFileName(media),
                async (ctx, jobToken) =>
                {
                    Directory.CreateDirectory(work);
                    if (effectiveEngine is "stem_fission_small" or "stem_fission_large")
                    {
                        string sfModel = effectiveEngine == "stem_fission_large" ? "v1-Large" : "v1-Small";
                        ctx.ReportProgress(15, $"Running Meta Stem-Fission ({sfModel})…");
                        string vPath = Path.Combine(work, "voice.wav");
                        string mPath = Path.Combine(work, "music.wav");
                        await AudioPipelineService.RunStemFissionAsync(
                            media, sfModel, vPath, mPath, muxVideo: false, 0.0, seconds,
                            (pct, msg) => ctx.ReportProgress(pct, msg), jobToken).ConfigureAwait(false);
                        return File.Exists(vPath) && new FileInfo(vPath).Length > 4096;
                    }
                    ctx.ReportProgress(20, "Separating voices & effects from music & singing…");
                    string script = LowbeamPaths.AudioSeparateScript;
                    await RunStreamingAsync(VenvPythonFor(tool), folder: Path.GetDirectoryName(script), jobToken,
                        line =>
                        {
                            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                                double.TryParse(line.AsSpan(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                            {
                                ctx.ReportProgress(pct, "Separating voices & effects…");
                            }
                        },
                        script, "--input", media, "--start", "0", "--seconds",
                        seconds.ToString("0.###", CultureInfo.InvariantCulture), "--outdir", work, "--mode", "speech_effects",
                        "--engine", effectiveEngine);
                    return !string.IsNullOrEmpty(ResolveSeparatedOutput(work, forAsr: false))
                        || !string.IsNullOrEmpty(ResolveSeparatedOutput(work, forAsr: true));
                },
                entry.JobCts.Token);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            lock (InFlightSplitLock)
            {
                if (InFlightSplits.TryGetValue(outDir, out InFlightSplitEntry? current) && ReferenceEquals(current, entry))
                {
                    InFlightSplits.Remove(outDir);
                }
            }
            entry.JobCts.Dispose();
        }
    }

    /// <summary>Where the whole-film voices-only file for this video is kept: one managed folder under the user's
    /// local app data (never beside the video), keyed by path, size, date and stem engine so each engine caches cleanly.</summary>
    internal static string MusicOffCacheFolder(string media, string? engine = null)
    {
        FileInfo info = new(media);
        string effectiveEngine = string.IsNullOrWhiteSpace(engine) ? StemEngine : engine;
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{effectiveEngine}")))[..16];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "cache", "music_off", key);
    }

    internal static string? MusicOffCachedAsrVoice(string media, string? engine = null)
    {
        string asrVoice = Path.Combine(MusicOffCacheFolder(media, engine), "voices", "asr_voice.wav");
        string music = MusicOffMusicPath(media, engine);
        if (File.Exists(asrVoice) && new FileInfo(asrVoice).Length > 4096 && File.Exists(music))
        {
            return asrVoice;
        }
        return null;
    }

    internal static string? MusicOffCachedVoice(string media, string? engine = null)
    {
        string speechFx = Path.Combine(MusicOffCacheFolder(media, engine), "voices", "speech_effects.wav");
        string voice = Path.Combine(MusicOffCacheFolder(media, engine), "voices", "voice.wav");
        string music = MusicOffMusicPath(media, engine);
        if (File.Exists(speechFx) && new FileInfo(speechFx).Length > 4096 && File.Exists(music))
        {
            return speechFx;
        }
        return File.Exists(voice) && new FileInfo(voice).Length > 4096 && File.Exists(music) ? voice : null;
    }

    internal static string MusicOffMusicPath(string media, string? engine = null) => Path.Combine(MusicOffCacheFolder(media, engine), "voices", "music.wav");

    internal static string VoiceRescueCachePath(string media, bool fromVocalStem)
    {
        FileInfo info = new(media);
        string tag = fromVocalStem ? $"stem|{StemEngine}" : "raw";
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|lavasr_v2|{tag}")))[..16];
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam", "cache", "voice_rescue", key, "rescued_48k.wav");
    }

    internal static async Task<(string? WavPath, string? Reason)> PrepareLiveVoiceRescueAsync(
        string media, string? vocalStemPath, FfmpegRuntimeValidation ffmpeg, CancellationToken cancellation)
    {
        bool useStem = !string.IsNullOrWhiteSpace(vocalStemPath) && File.Exists(vocalStemPath);
        string cached = VoiceRescueCachePath(media, useStem);
        if (File.Exists(cached) && new FileInfo(cached).Length > 4096)
        {
            return (cached, null);
        }

        EnhanceTool? tool = Tools.FirstOrDefault(t => t.Id == "lavasr");
        if (tool is null || WhyNot(tool) is not null)
        {
            return (null, "LavaSR v2 voice rescue is not installed on this PC.");
        }
        if (GpuJobCoordinator.Shared.IsBusy)
        {
            return (null, "Another GPU tool is still working. Try again when the Jobs card is clear.");
        }

        string sourceAudio = useStem ? vocalStemPath! : media;
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        string part = cached + ".part.wav";
        try
        {
            string outPath = await GpuJobCoordinator.Shared.EnqueueAsync(
                useStem ? "Live Voice Rescue (+ Music Off)" : "Live Voice Rescue (48 kHz)",
                Path.GetFileName(media),
                async (ctx, jobToken) =>
                {
                    ctx.ReportProgress(10, "Rescuing muffled voice (LavaSR 48 kHz)…");
                    await RunStreamingAsync(
                        LowbeamPaths.AudioPython,
                        LowbeamPaths.PythonScriptsDir,
                        jobToken,
                        line => ReportDirectPipeProgress(ctx, _ => { }, "Live Voice Rescue (48 kHz)", line),
                        ctx,
                        LowbeamPaths.LavaSrScript,
                        "--input", sourceAudio,
                        "--output", part,
                        "--ffmpeg", ffmpeg.FfmpegPath);
                    if (!File.Exists(part) || new FileInfo(part).Length < 4096)
                    {
                        throw new InvalidDataException("LavaSR produced no audio.");
                    }
                    File.Move(part, cached, overwrite: true);
                    ctx.ReportProgress(100, "Live Voice Rescue ready");
                    return cached;
                },
                cancellation,
                p => p).ConfigureAwait(false);
            return (outPath, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(part);
            return (null, ex.Message);
        }
    }

    /// <summary>Whole-film voices only, kept in the cache. Returns the file, or a plain reason it could not be made.</summary>
    internal static async Task<(string? Voice, string? Reason)> SeparateWholeFilmAsync(
        string media, double seconds, CancellationToken cancellation, string? engine = null)
    {
        string effectiveEngine = string.IsNullOrWhiteSpace(engine) ? StemEngine : engine;
        if (MusicOffCachedVoice(media, effectiveEngine) is { } cached)
        {
            return (cached, null);
        }

        EnhanceTool? tool = Tools.FirstOrDefault(t => t.Id == "stems");
        if (tool is null)
        {
            return (null, "The music remover is not set up on this PC yet.");
        }

        if (WhyNot(tool) is { } why)
        {
            return (null, why);
        }

        if (seconds < 1)
        {
            return (null, "Could not tell how long this video is.");
        }

        if (seconds > SubtitleVoiceMaxSeconds)
        {
            return (null, $"Music off works on videos up to {(int)(SubtitleVoiceMaxSeconds / 60)} minutes (3 hours). This one is {(int)(seconds / 60)} minutes.");
        }

        string cacheFolder = MusicOffCacheFolder(media, effectiveEngine);
        if (GpuJobCoordinator.Shared.IsBusy && !IsSplitInFlight(cacheFolder))
        {
            return (null, "Another tool is still working. One at a time keeps the graphics card free. Try again when the Jobs card is clear.");
        }

        string? voice = await SeparateVoiceForSubtitlesAsync(media, seconds, cacheFolder, cancellation, forAsr: false, engine: effectiveEngine);
        return voice is null ? (null, "The music could not be separated. The original sound is unchanged.") : (voice, null);
    }

    private static async Task<string> CreateAudioPythonToolAsync(
        EnhanceTool tool, string scriptPath, string statusText, string media, double startSeconds, double seconds,
        Action<string> status, CancellationToken cancellation)
    {
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string dir = Path.GetDirectoryName(media)!;
                string ext = MediaRegistry.IsAudio(media) ? ".wav" : ".mp4";
                string target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix}){ext}");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix} {n}){ext}");
                }

                double clipSec = seconds > 0 ? Math.Clamp(seconds, 1, MaxAudioSeconds) : 0;
                List<string> args =
                [
                    scriptPath,
                    "--input", media,
                    "--output", target
                ];
                if (tool.Id == "resemble")
                {
                    args.AddRange(["--mix", Math.Clamp(ResembleMix, 0.0, 1.0).ToString("0.##", CultureInfo.InvariantCulture)]);
                    if (ResembleChainMossFormer)
                    {
                        args.Add("--chain-mossformer");
                    }
                }
                if (clipSec > 0)
                {
                    args.AddRange([
                        "--start", startSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                        "--duration", clipSec.ToString("0.###", CultureInfo.InvariantCulture)
                    ]);
                }

                status(statusText);
                ctx.ReportProgress(15, "Extracting & restoring speech…");
                ProcessStartInfo psi = new()
                {
                    FileName = VenvPythonFor(tool),
                    WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (string a in args)
                {
                    psi.ArgumentList.Add(a);
                }

                using Process proc = new() { StartInfo = psi };
                if (!proc.Start())
                {
                    throw new InvalidOperationException($"Could not start {tool.Label} worker.");
                }
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                ctx.TrackProcess(proc);
                string progressLabel = tool.Id switch
                {
                    "mossformer" => "Cleaning reverb & noise (MossFormer2)…",
                    "lavasr" => "Rescuing muffled voice (LavaSR 48 kHz)…",
                    _ => "Restoring studio voice (Resemble)…"
                };
                Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                while (await proc.StandardOutput.ReadLineAsync(jobToken).ConfigureAwait(false) is { } line)
                {
                    ReportDirectPipeProgress(ctx, status, progressLabel, line);
                }
                await proc.WaitForExitAsync(jobToken).ConfigureAwait(false);
                string err = await errTask.ConfigureAwait(false);
                ctx.UntrackProcess(proc);
                if (proc.ExitCode != 0 || !File.Exists(target))
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"{tool.Label} failed." : err.Trim());
                }
                ctx.ReportProgress(100, "Done");
                return target;
            },
            cancellation,
            p => p).ConfigureAwait(false);
    }

    private static async Task<string> CreateSeedVr2Async(
        EnhanceTool tool, string media, double startSeconds, double seconds,
        Action<string> status, CancellationToken cancellation)
    {
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string dir = Path.GetDirectoryName(media)!;
                string target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix}).mp4");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix} {n}).mp4");
                }

                double clipSec = Math.Clamp(seconds > 0 ? seconds : MaxSeedVr2Seconds, 1, MaxSeedVr2Seconds);
                if (seconds > MaxSeedVr2Seconds)
                {
                    status($"SeedVR2 3B is very slow, so only the first {MaxSeedVr2Seconds / 60:0} minutes are processed.");
                }
                List<string> args =
                [
                    LowbeamPaths.SeedVr2Script,
                    "--input", media,
                    "--output", target,
                    "--start", Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture),
                    "--seconds", clipSec.ToString("0.###", CultureInfo.InvariantCulture)
                ];

                status("SeedVR2 3B rescuing video frames (this takes a few minutes)…");
                ctx.ReportProgress(10, "Starting SeedVR2 3B…");
                ProcessStartInfo psi = new()
                {
                    FileName = LowbeamPaths.VisionPython,
                    WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (string a in args) psi.ArgumentList.Add(a);

                using Process proc = new() { StartInfo = psi };
                if (!proc.Start()) throw new InvalidOperationException("Could not start SeedVR2 3B worker.");
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                ctx.TrackProcess(proc);
                TimeSpan safetyTimeout = TimeSpan.FromMinutes(Math.Clamp(clipSec * 2.0, 35.0, 180.0));
                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(jobToken);
                timeoutCts.CancelAfter(safetyTimeout);
                CancellationToken runToken = timeoutCts.Token;
                Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    while (await proc.StandardOutput.ReadLineAsync(runToken).ConfigureAwait(false) is { } line)
                    {
                        ReportDirectPipeProgress(ctx, status, "SeedVR2 3B rescuing video…", line);
                    }
                    await proc.WaitForExitAsync(runToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!jobToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    ctx.KillOwnedProcesses();
                    throw new TimeoutException($"SeedVR2 3B timed out after {(int)safetyTimeout.TotalMinutes} minutes.");
                }
                string err = await errTask.ConfigureAwait(false);
                ctx.UntrackProcess(proc);
                if (proc.ExitCode != 0 || !File.Exists(target))
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "SeedVR2 3B failed." : err.Trim());
                }
                ctx.ReportProgress(100, "Done");
                return target;
            },
            cancellation,
            p => p).ConfigureAwait(false);
    }

    private static async Task<string> CreateStemsAsync(
        EnhanceTool tool, string media, double startSeconds, double seconds,
        FfmpegRuntimeValidation ffmpeg, Action<string> status, CancellationToken cancellation)
    {
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                SweepStale();
                string work = Path.Combine(Path.GetTempPath(), "lowbeam_enh_" + Guid.NewGuid().ToString("N"));
                string dir = Path.GetDirectoryName(media)!;
                string baseName = Path.GetFileNameWithoutExtension(media);
                bool picture = false;
                string temp = string.Empty;
                try
                {
                    seconds = Math.Clamp(seconds, 1, MaxAudioSeconds);
                    string ss = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    string len = seconds.ToString("0.###", CultureInfo.InvariantCulture);
                    Directory.CreateDirectory(work);
                    picture = await HasRealVideoAsync(ffmpeg.FfprobePath, media, jobToken);
                    string extension = picture ? ".mp4" : ".mka";
                    string target = Path.Combine(dir, $"{baseName} ({tool.Suffix}){extension}");
                    for (int n = 2; File.Exists(target); n++)
                    {
                        target = Path.Combine(dir, $"{baseName} ({tool.Suffix} {n}){extension}");
                    }

                    temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part" + extension);

                    ctx.ReportProgress(25, "Separating voices & effects from music & singing…");
                    status($"{tool.Label}: separating voices from music and singing…");
                    string script = LowbeamPaths.AudioSeparateScript;
                    string snapshotEngine = StemEngine;
                    await RunStreamingAsync(VenvPythonFor(tool), folder: Path.GetDirectoryName(script), jobToken,
                        line =>
                        {
                            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                                double.TryParse(line.AsSpan(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                            {
                                ctx.ReportProgress(pct * 0.75, "Separating voices & singing…");
                            }
                        },
                        script, "--input", media, "--start", ss, "--seconds", len, "--outdir", work, "--mode", "speech_effects", "--engine", snapshotEngine);
                    string speechFx = Path.Combine(work, "speech_effects.wav");
                    string voice = File.Exists(speechFx) && new FileInfo(speechFx).Length > 4096
                        ? speechFx
                        : Path.Combine(work, "voice.wav");
                    string music = Path.Combine(work, "music.wav");
                    if (!File.Exists(voice) || !File.Exists(music) || new FileInfo(voice).Length < 4096 || new FileInfo(music).Length < 4096)
                    {
                        throw new InvalidDataException($"{tool.Label} produced no sound.");
                    }

                    ctx.ReportProgress(80, "Muxing tracks…");
                    status("Putting the voices back with the picture…");
                    List<string> args =
                    [
                        "-hide_banner", "-loglevel", "error", "-n", "-ss", ss, "-t", len, "-i", media, "-i", voice, "-i", music
                    ];
                    if (picture)
                    {
                        args.AddRange(["-map", "0:v:0", "-c:v", "copy", "-avoid_negative_ts", "make_zero"]);
                    }

                    args.AddRange(["-map", "1:a:0", "-map", "0:a:0", "-map", "2:a:0", "-c:a", "aac", "-b:a", "192k",
                        "-metadata:s:a:0", "title=Voice only (music removed)", "-metadata:s:a:1", "title=Original sound", "-metadata:s:a:2", "title=Music and effects only",
                        "-disposition:a:0", "default", "-disposition:a:1", "0", "-disposition:a:2", "0",
                        "-shortest"]);
                    if (picture)
                    {
                        args.AddRange(["-movflags", "+faststart"]);
                    }

                    args.Add(temp);
                    await RunAsync(ffmpeg.FfmpegPath, folder: null, jobToken, args.ToArray());
                    if (!File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("The finished copy was empty.");
                    }

                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                finally
                {
                    if (temp.Length > 0)
                    {
                        TryDelete(temp);
                    }

                    RemoveFolder(work);
                }
            },
            cancellation,
            p => p);
    }

    /// <summary>Saves a stretch of the video as its own file. Fast mode copies the pictures and sound as they are
    /// (no quality loss, but it may start a moment early at the nearest clean frame); exact mode re-encodes.</summary>
    internal static async Task<string> CutAsync(
        string media, double startSeconds, double endSeconds, bool exact,
        FfmpegRuntimeValidation ffmpeg, Action<string> status, CancellationToken cancellation)
    {
        if (endSeconds <= startSeconds)
        {
            throw new InvalidOperationException("The end has to come after the start.");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Cut clip",
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string dir = Path.GetDirectoryName(media)!;
                string extension = Path.GetExtension(media);
                string baseName = $"{Path.GetFileNameWithoutExtension(media)} (cut {TimeSpan.FromSeconds(startSeconds):h\\-mm\\-ss} to {TimeSpan.FromSeconds(endSeconds):h\\-mm\\-ss})";
                string target = Path.Combine(dir, baseName + extension);
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{baseName} {n}{extension}");
                }

                string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part" + extension);
                try
                {
                    double lenSeconds = endSeconds - startSeconds;
                    string ss = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    string len = lenSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    status(exact ? "Cutting exactly. This re-saves the pictures, so it takes a while…" : "Cutting. This copies the part without re-saving it, so it is quick…");
                    List<string> args =
                    [
                        "-hide_banner", "-loglevel", "error", "-stats", "-n", "-ss", ss, "-i", media, "-t", len,
                        "-map", "0:v:0?", "-map", "0:a?", "-sn"
                    ];
                    if (exact)
                    {
                        args.AddRange(["-c:v", "libx264", "-crf", "16", "-preset", "fast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k"]);
                    }
                    else
                    {
                        args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
                    }

                    args.Add(temp);
                    int exitCode = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, args, lenSeconds, "Cutting…", jobToken);
                    if (exitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("The cut file came out empty.");
                    }

                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                finally
                {
                    TryDelete(temp);
                }
            },
            cancellation,
            p => p);
    }

    private static void RemoveFolder(string folder)
    {
        for (int attempt = 0; attempt < 5 && Directory.Exists(folder); attempt++)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { Thread.Sleep(400); }
            catch (UnauthorizedAccessException) { Thread.Sleep(400); }
        }
    }

    /// <summary>Removes work folders this feature left behind (crash, forced close), only its own, only old ones.</summary>
    private static void SweepStale()
    {
        string[] shortLivedPrefixes =
        [
            "lowbeam_enh_*", "lowbeam_prev_*", "lowbeam_samaudio_*", "lowbeam_sam2fx_*",
            "lowbeam_mat2_*", "lowbeam_vdub_*", "lowbeam_fw_*", "lb_gemini_asr_*",
            "lowbeam_diar_*", "lowbeam_darkir_*", "lowbeam_darkir_img_*", "lowbeam_lavasr_*",
            "lowbeam_moss_*", "lowbeam_propainter_*", "lowbeam_resemble_*", "lowbeam_prep_*",
            "lowbeam_df_*", "lowbeam_sr_*"
        ];
        try
        {
            foreach (string pattern in shortLivedPrefixes)
            {
                foreach (string folder in Directory.GetDirectories(Path.GetTempPath(), pattern))
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > TimeSpan.FromMinutes(30))
                    {
                        RemoveFolder(folder);
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        SweepLongLived();
    }

    /// <summary>Tandem, long stem separation, and SeedVR2 work folders legitimately run for hours, so only clear them after a full day.</summary>
    private static void SweepLongLived()
    {
        try
        {
            foreach (string pattern in new[] { "lowbeam_pipe_*", "lowbeam_seedvr2_*", "lowbeam_sep_*", "lowbeam_stream_*" })
            {
                foreach (string folder in Directory.GetDirectories(Path.GetTempPath(), pattern))
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > TimeSpan.FromHours(24))
                    {
                        RemoveFolder(folder);
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryParseProgressLine(string line, out double pct, out string? detail)
    {
        pct = -1;
        detail = null;
        ReadOnlySpan<char> span = line.AsSpan().Trim();
        if (span.StartsWith("PROGRESS=", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> rest = span["PROGRESS=".Length..];
            int bar = rest.IndexOf('|');
            if (bar >= 0)
            {
                string d = rest[(bar + 1)..].Trim().ToString();
                if (!string.IsNullOrEmpty(d)) detail = d;
                return double.TryParse(rest[..bar].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
            }
            int stageIdx = rest.IndexOf("STAGE=", StringComparison.Ordinal);
            if (stageIdx >= 0)
            {
                string d = rest[(stageIdx + "STAGE=".Length)..].Trim().ToString();
                if (!string.IsNullOrEmpty(d)) detail = d;
                return double.TryParse(rest[..stageIdx].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
            }
            return double.TryParse(rest.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
        }
        if (span.StartsWith("PROGRESS ", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> rest = span["PROGRESS ".Length..].Trim();
            int bar = rest.IndexOf('|');
            if (bar >= 0)
            {
                string d = rest[(bar + 1)..].Trim().ToString();
                if (!string.IsNullOrEmpty(d)) detail = d;
                return double.TryParse(rest[..bar].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
            }
            return double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
        }
        return false;
    }

    private static void ReportDirectPipeProgress(GpuJobContext ctx, Action<string> status, string label, string line)
    {
        if (!TryParseProgressLine(line, out double pct, out string? detail))
        {
            return;
        }
        double clamped = Math.Clamp(pct, 0, 100);
        string msg = string.IsNullOrWhiteSpace(detail)
            ? $"{label} ({(int)Math.Round(clamped)}%)"
            : $"{label} — {detail}";
        ctx.ReportProgress(clamped, msg);
        status(msg);
    }

    private static void ReportPythonProgress(GpuJobContext ctx, Action<string> status, string label, string line)
    {
        if (TryParseProgressLine(line, out double pct, out string? detail))
        {
            double mapped = 35 + Math.Clamp(pct, 0, 100) * 0.50;
            string msg = string.IsNullOrWhiteSpace(detail)
                ? $"{label} ({(int)Math.Round(pct)}%)"
                : $"{label} — {detail}";
            ctx.ReportProgress(mapped, msg);
            status(msg);
        }
    }

    private static int Even(double value) => Math.Max(2, ((int)Math.Round(value) / 2) * 2);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task<(double Fps, int Width, int Height)> ProbeAsync(string ffprobe, string media, CancellationToken cancellation)
    {
        string text = await RunAsync(ffprobe, folder: null, cancellation, "-v", "error", "-select_streams", "v:0",
            "-show_entries", "stream=r_frame_rate,width,height", "-of", "csv=p=0", media);
        string[] parts = text.Trim().Split(',');
        if (parts.Length < 3 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h))
        {
            throw new InvalidDataException("Could not read the video's size.");
        }

        string[] rate = parts[2].Split('/');
        double fps = 25;
        if (rate.Length == 2 && double.TryParse(rate[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            && double.TryParse(rate[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double b) && b > 0)
        {
            fps = a / b;
        }

        return (Math.Clamp(fps, 1, 120), w, h);
    }

    private static Task<string> RunAsync(string file, string? folder, CancellationToken cancellation, params string[] arguments) =>
        RunStreamingAsync(file, folder, cancellation, onStdoutLine: null, ctx: null, arguments);

    private static Task<string> RunStreamingAsync(
        string file, string? folder, CancellationToken cancellation, Action<string>? onStdoutLine, params string[] arguments) =>
        RunStreamingAsync(file, folder, cancellation, onStdoutLine, ctx: null, arguments);

    private static async Task<string> RunStreamingAsync(
        string file, string? folder, CancellationToken cancellation, Action<string>? onStdoutLine, GpuJobContext? ctx, params string[] arguments)
    {
        ProcessStartInfo info = new()
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (folder is not null)
        {
            info.WorkingDirectory = folder;
        }

        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = info };
        process.Start();
        // Keep the player smooth: the worker yields the processor to the video you are watching.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        if (ctx is not null)
        {
            ctx.TrackProcess(process);
        }
        else
        {
            GpuJobCoordinator.Shared.RegisterProcess(process.Id);
        }
        System.Text.StringBuilder stdoutBuilder = new();
        Task output = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) is not null)
            {
                stdoutBuilder.AppendLine(line);
                onStdoutLine?.Invoke(line);
            }
        }, CancellationToken.None);
        Task<string> errors = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(SafetyTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            GpuJobCoordinator.Shared.KillAndUnregister(process.Id);
            if (cancellation.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException("The tool took too long and was stopped.");
        }
        finally
        {
            if (ctx is not null)
            {
                ctx.UntrackProcess(process);
            }
            else
            {
                GpuJobCoordinator.Shared.UnregisterProcess(process.Id);
            }
        }
        await output;
        string stdout = stdoutBuilder.ToString();
        string stderr = await errors;
        if (process.ExitCode != 0)
        {
            string fullErr = stderr.Trim();
            string logErr = fullErr.Length > 4000 ? fullErr[^4000..] : fullErr;
            LowbeamLog.JobFailure(Path.GetFileNameWithoutExtension(file), $"Process exited with code {process.ExitCode}", logErr);
            string tail = fullErr.Length > 220 ? fullErr[^220..] : fullErr;
            throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(file)} stopped with an error. {tail}");
        }

        return stdout;
    }

    private static async Task<bool> HasAudioStreamAsync(string ffprobe, string media, CancellationToken cancellation)
    {
        string text = await RunAsync(ffprobe, folder: null, cancellation, "-v", "error", "-select_streams", "a",
            "-show_entries", "stream=codec_name", "-of", "csv=p=0", media).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(text);
    }

    /// <summary>2-pass FFmpeg vidstab video stabilization (0% AI GPU VRAM): analyzes camera shake then smooths it.</summary>
    internal static string SamAudioLiveCachePath(string mediaPath, string prompt, bool isolate, string modelSize)
    {
        FileInfo fi = new(mediaPath);
        string stamp = fi.Exists ? $"{fi.Length}_{fi.LastWriteTimeUtc.Ticks}" : "0";
        string key = $"{mediaPath}|{stamp}|{prompt.Trim().ToLowerInvariant()}|{(isolate ? "iso" : "rem")}|{modelSize}";
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        string hex = Convert.ToHexString(hash)[..14].ToLowerInvariant();
        string dir = Path.Combine(LowbeamPaths.AppDataRoot, "SamAudioCache");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"samaudio_{hex}.wav");
    }

    internal static async Task<string> RunSamAudioAsync(
        string media, string prompt, bool isolate, string modelSize,
        double startSeconds, double durationSeconds, bool liveWav,
        Action<string> status, CancellationToken cancellation)
    {
        string cleanPrompt = (prompt ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(cleanPrompt))
        {
            throw new ArgumentException("Type the sound to erase or isolate (for example: rapping, singing, sirens).");
        }
        if (!File.Exists(LowbeamPaths.AudioPython) || !File.Exists(LowbeamPaths.SamAudioEraseScript))
        {
            throw new InvalidOperationException("Meta SAM-Audio runtime is not installed in .venv-audio.");
        }

        string hfToken = HuggingFaceTokenStore.Load();
        string modelDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "SAM-Audio", $"facebook__sam-audio-{modelSize}");
        bool alreadyCached = File.Exists(Path.Combine(modelDir, "checkpoint.pt"));
        if (string.IsNullOrWhiteSpace(hfToken) && !alreadyCached)
        {
            throw new InvalidOperationException("Meta SAM-Audio needs a free Hugging Face license acceptance and token in Settings (takes 30 seconds).");
        }

        if (liveWav)
        {
            string cachedWav = SamAudioLiveCachePath(media, cleanPrompt, isolate, modelSize);
            if (File.Exists(cachedWav) && new FileInfo(cachedWav).Length > 4096)
            {
                return cachedWav;
            }
        }

        string action = isolate ? "isolate" : "remove";
        string verb = isolate ? "Isolating" : "Erasing";
        string safeSlug = new string(cleanPrompt.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Trim();
        if (safeSlug.Length > 28) safeSlug = safeSlug[..28].Trim();
        if (string.IsNullOrWhiteSpace(safeSlug)) safeSlug = "sound";
        string suffix = isolate ? $"only {safeSlug}" : $"no {safeSlug}";

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            $"SAM-Audio ({(isolate ? "Keep" : "Erase")} {cleanPrompt})",
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string target;
                if (liveWav)
                {
                    target = SamAudioLiveCachePath(media, cleanPrompt, isolate, modelSize);
                }
                else
                {
                    bool audioOnly = MediaRegistry.IsAudio(media);
                    string ext = audioOnly ? ".wav" : ".mp4";
                    string dir = Path.GetDirectoryName(media)!;
                    string baseName = Path.GetFileNameWithoutExtension(media);
                    target = Path.Combine(dir, $"{baseName} ({suffix}){ext}");
                    for (int n = 2; File.Exists(target); n++)
                    {
                        target = Path.Combine(dir, $"{baseName} ({suffix} {n}){ext}");
                    }
                }

                List<string> args =
                [
                    LowbeamPaths.SamAudioEraseScript,
                    "--input", media,
                    "--output", target,
                    "--prompt", cleanPrompt,
                    "--action", action,
                    "--model-size", modelSize
                ];
                if (liveWav)
                {
                    args.Add("--live-wav");
                }
                else
                {
                    if (startSeconds > 0.01)
                    {
                        args.AddRange(["--start", startSeconds.ToString("0.###", CultureInfo.InvariantCulture)]);
                    }
                    double capped = Math.Clamp(durationSeconds, 1, MaxAudioSeconds);
                    args.AddRange(["--duration", capped.ToString("0.###", CultureInfo.InvariantCulture)]);
                }

                ctx.ReportProgress(5, $"{verb} \"{cleanPrompt}\" (Meta SAM-Audio)…");
                status($"{verb} \"{cleanPrompt}\" with Meta SAM-Audio…");

                ProcessStartInfo psi = new()
                {
                    FileName = LowbeamPaths.AudioPython,
                    WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (!string.IsNullOrWhiteSpace(hfToken))
                {
                    psi.Environment["HF_TOKEN"] = hfToken;
                }
                foreach (string a in args) psi.ArgumentList.Add(a);

                using Process proc = new() { StartInfo = psi };
                if (!proc.Start())
                {
                    throw new InvalidOperationException("Could not start Meta SAM-Audio worker.");
                }
                ctx.TrackProcess(proc);
                using CancellationTokenRegistration reg = jobToken.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                });
                Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                while (await proc.StandardOutput.ReadLineAsync(jobToken).ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
                    {
                        string payload = line[9..].Trim();
                        int bar = payload.IndexOf('|');
                        string pctStr = bar >= 0 ? payload[..bar].Trim() : payload;
                        string msg = bar >= 0 ? payload[(bar + 1)..].Trim() : $"{verb} \"{cleanPrompt}\"…";
                        if (double.TryParse(pctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                        {
                            ctx.ReportProgress(pct, msg);
                            status(msg);
                        }
                    }
                }
                await proc.WaitForExitAsync(jobToken).ConfigureAwait(false);
                string err = await errTask.ConfigureAwait(false);
                ctx.UntrackProcess(proc);
                if (proc.ExitCode != 0 || !File.Exists(target) || new FileInfo(target).Length < 1024)
                {
                    string cleanErr = ExtractFriendlyWorkerError(err, "Meta SAM-Audio could not finish.");
                    throw new InvalidOperationException(cleanErr);
                }
                ctx.ReportProgress(100, "Done");
                return target;
            },
            cancellation,
            p => p);
    }

    private static string ExtractFriendlyWorkerError(string stderr, string fallback)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return fallback;
        string[] lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith("RuntimeError:", StringComparison.Ordinal))
            {
                return trimmed["RuntimeError:".Length..].Trim();
            }
            if (trimmed.StartsWith("ValueError:", StringComparison.Ordinal))
            {
                return trimmed["ValueError:".Length..].Trim();
            }
            if (trimmed.Contains("Meta SAM-Audio", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }
        string tail = lines.Length > 0 ? lines[^1].Trim() : fallback;
        return tail.Length > 200 ? tail[^200..] : tail;
    }

    internal static async Task<string> CreateStabilizeAsync(
        EnhanceTool tool, string media, double startSeconds, double seconds,
        FfmpegRuntimeValidation ffmpeg, Action<string> status, CancellationToken cancellation)
    {
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            tool.Label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                SweepStale();
                string work = Path.Combine(Path.GetTempPath(), "lowbeam_stab_" + Guid.NewGuid().ToString("N"));
                string dir = Path.GetDirectoryName(media)!;
                string target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix}).mp4");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(media)} ({tool.Suffix} {n}).mp4");
                }
                string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");
                try
                {
                    Directory.CreateDirectory(work);
                    double clipSec = Math.Clamp(seconds, 1, MaxVideoSeconds);
                    string ss = Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                    string len = clipSec.ToString("0.###", CultureInfo.InvariantCulture);
                    string trfPath = Path.Combine(work, "transforms.trf");
                    string trfEscaped = trfPath.Replace("\\", "/", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal);

                    ctx.ReportProgress(10, "Pass 1/2: Measuring camera shake…");
                    status("Pass 1/2: Measuring handheld camera shake…");
                    string[] pass1 =
                    [
                        "-hide_banner", "-loglevel", "error", "-stats", "-y",
                        "-ss", ss, "-i", media, "-t", len,
                        "-vf", $"vidstabdetect=shakiness=6:accuracy=15:result='{trfEscaped}'",
                        "-f", "null", "-"
                    ];
                    int rc1 = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, pass1, clipSec, "Pass 1/2: Analyzing shake…", jobToken);
                    if (rc1 != 0 || !File.Exists(trfPath))
                    {
                        throw new InvalidOperationException("Could not analyze camera shake (vidstabdetect failed).");
                    }

                    ctx.ReportProgress(55, "Pass 2/2: Smoothing shaky motion…");
                    status("Pass 2/2: Smoothing shaky motion into new copy…");
                    string vfPass2 = $"vidstabtransform=input='{trfEscaped}':smoothing=15:zoom=0:optzoom=1:interpol=bicubic,unsharp=5:5:0.45:3:3:0.0,scale=trunc(iw/2)*2:trunc(ih/2)*2";
                    string[] nvencArgs =
                    [
                        "-hide_banner", "-loglevel", "error", "-stats", "-y",
                        "-ss", ss, "-i", media, "-t", len,
                        "-vf", vfPass2,
                        "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                    ];
                    int rc2 = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, nvencArgs, clipSec, "Pass 2/2: Encoding stabilized video…", jobToken);
                    if (rc2 != 0 && !jobToken.IsCancellationRequested)
                    {
                        TryDelete(temp);
                        string[] cpuArgs =
                        [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-ss", ss, "-i", media, "-t", len,
                            "-vf", vfPass2,
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                        ];
                        rc2 = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                            ctx, ffmpeg.FfmpegPath, cpuArgs, clipSec, "Pass 2/2: Encoding stabilized video (CPU)…", jobToken);
                    }
                    if (rc2 != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("Stabilized video export failed or was empty.");
                    }

                    File.Move(temp, target, overwrite: false);
                    ctx.ReportProgress(100, "Done");
                    return target;
                }
                finally
                {
                    TryDelete(temp);
                    RemoveFolder(work);
                }
            },
            cancellation,
            p => p);
    }

    internal static readonly string[] CanonicalPipelineOrder =
        ["stabilize", "denoise", "darkir", "fast_sharper", "sharper", "seedvr2", "codeformer", "depth_bokeh", "smoother", "voices", "lavasr", "mossformer"];

    internal const string HdrToSdrFilter =
        "zscale=pin=bt2020:min=bt2020nc:tin=smpte2084:p=bt709:m=bt709:t=linear:npl=100,format=gbrpf32le,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p";

    internal static async Task<string> ExportHdrToSdrAsync(
        string media, double totalSeconds, FfmpegRuntimeValidation ffmpeg, Action<string> status, CancellationToken cancellation)
    {
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "HDR → SDR Tone-Map",
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string dir = Path.GetDirectoryName(media)!;
                string stem = Path.GetFileNameWithoutExtension(media);
                string target = Path.Combine(dir, $"{stem} (SDR tone-mapped).mp4");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{stem} (SDR tone-mapped {n}).mp4");
                }
                string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");
                try
                {
                    double dur = totalSeconds > 0.5 ? totalSeconds : 60;
                    string vf = HdrToSdrFilter + ",scale=trunc(iw/2)*2:trunc(ih/2)*2";
                    status("Tone-mapping HDR video to natural SDR colors…");
                    string[] nvencArgs =
                    [
                        "-hide_banner", "-loglevel", "error", "-stats", "-y",
                        "-i", media, "-map", "0:v:0", "-map", "0:a:0?",
                        "-vf", vf,
                        "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "17", "-pix_fmt", "yuv420p",
                        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                    ];
                    int rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, nvencArgs, dur, "Tone-mapping HDR → SDR (NVENC)…", jobToken);
                    if (rc != 0 && !jobToken.IsCancellationRequested)
                    {
                        TryDelete(temp);
                        string[] cpuArgs =
                        [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-i", media, "-map", "0:v:0", "-map", "0:a:0?",
                            "-vf", vf,
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                        ];
                        rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                            ctx, ffmpeg.FfmpegPath, cpuArgs, dur, "Tone-mapping HDR → SDR (CPU)…", jobToken);
                    }
                    if (rc != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("HDR → SDR tone-map export failed or was empty.");
                    }
                    File.Move(temp, target, overwrite: false);
                    ctx.ReportProgress(100, "Done");
                    return target;
                }
                finally
                {
                    TryDelete(temp);
                }
            },
            cancellation,
            p => p);
    }

    internal static async Task<string> RunSam2FxAsync(
        string media, string maskPng, string mode, int strength,
        double startSeconds, double durationSeconds, Action<string> status, CancellationToken cancellation)
    {
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.Sam2FxScript) || FindSam2ModelDir() is null)
        {
            throw new InvalidOperationException("SAM 2.1 FX runtime/model is not installed in .venv-vision.");
        }
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        string suffix = mode switch
        {
            "pixelate" => "pixelated",
            "reframe" => "vertical 9x16",
            _ => "blurred"
        };
        string label = mode switch
        {
            "pixelate" => "Pixelate Moving Object (SAM 2.1)",
            "reframe" => "Smart 9:16 Vertical Auto-Reframe",
            _ => "Blur Moving Face / Object (SAM 2.1)"
        };
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string dir = Path.GetDirectoryName(media)!;
                string stem = Path.GetFileNameWithoutExtension(media);
                string target = Path.Combine(dir, $"{stem} ({suffix}).mp4");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{stem} ({suffix} {n}).mp4");
                }
                double clipSec = Math.Clamp(durationSeconds, 1, 120);
                if (durationSeconds > 120)
                {
                    status($"{label} processes up to 2 minutes per clip — using the first 2m.");
                }
                List<string> args =
                [
                    LowbeamPaths.Sam2FxScript,
                    "--input", media,
                    "--mask", maskPng,
                    "--output", target,
                    "--mode", mode,
                    "--strength", Math.Clamp(strength, 8, 64).ToString(CultureInfo.InvariantCulture),
                    "--start", Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture),
                    "--duration", clipSec.ToString("0.###", CultureInfo.InvariantCulture),
                    "--ffmpeg", ff.FfmpegPath, "--ffprobe", ff.FfprobePath
                ];
                ctx.ReportProgress(5, $"{label}…");
                status($"{label}: tracking subject on GPU…");
                try
                {
                    await RunStreamingAsync(
                        LowbeamPaths.VisionPython,
                        LowbeamPaths.PythonScriptsDir,
                        jobToken,
                        line => ReportDirectPipeProgress(ctx, status, label, line),
                        ctx,
                        args.ToArray());
                    if (!File.Exists(target) || new FileInfo(target).Length < 1024)
                    {
                        throw new InvalidDataException($"{label} produced no output video.");
                    }
                    ctx.ReportProgress(100, "Done");
                    return target;
                }
                finally
                {
                    TryDelete(target + ".part.mp4");
                }
            },
            cancellation,
            p => p);
    }

    internal static async Task<string> RunMatAnyoneCutoutAsync(
        string media, string maskPng, string bgMode,
        double startSeconds, double durationSeconds, Action<string> status, CancellationToken cancellation)
    {
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.MatAnyoneCutoutScript) || FindMatAnyone2Dir() is null || FindSam2ModelDir() is null)
        {
            throw new InvalidOperationException("MatAnyone 2 or SAM 2.1 cutout model is not installed in .venv-vision.");
        }
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        bool isAlpha = string.Equals(bgMode, "alpha", StringComparison.OrdinalIgnoreCase);
        string ext = isAlpha ? ".webm" : ".mp4";
        string suffix = bgMode switch
        {
            "blur" => "blurred bg",
            "alpha" => "transparent cutout",
            _ => "green screen"
        };
        string label = $"MatAnyone 2 Cutout ({suffix})";
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string dir = Path.GetDirectoryName(media)!;
                string stem = Path.GetFileNameWithoutExtension(media);
                string target = Path.Combine(dir, $"{stem} ({suffix}){ext}");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{stem} ({suffix} {n}){ext}");
                }
                double clipSec = Math.Clamp(durationSeconds, 1, 60);
                if (durationSeconds > 60)
                {
                    status("MatAnyone 2 cutout processes up to 60 seconds per clip — using the first 60s.");
                }
                List<string> args =
                [
                    LowbeamPaths.MatAnyoneCutoutScript,
                    "--input", media,
                    "--mask", maskPng,
                    "--output", target,
                    "--bg-mode", bgMode,
                    "--start", Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture),
                    "--duration", clipSec.ToString("0.###", CultureInfo.InvariantCulture),
                    "--ffmpeg", ff.FfmpegPath, "--ffprobe", ff.FfprobePath
                ];
                ctx.ReportProgress(5, "Starting hair-accurate cutout (MatAnyone 2)…");
                status("Running hair-accurate person cutout (MatAnyone 2)…");
                try
                {
                    await RunStreamingAsync(
                        LowbeamPaths.VisionPython,
                        LowbeamPaths.PythonScriptsDir,
                        jobToken,
                        line => ReportDirectPipeProgress(ctx, status, "MatAnyone 2 Cutout", line),
                        ctx,
                        args.ToArray());
                    if (!File.Exists(target) || new FileInfo(target).Length < 1024)
                    {
                        throw new InvalidDataException("MatAnyone 2 cutout produced no output video.");
                    }
                    ctx.ReportProgress(100, "Done");
                    return target;
                }
                finally
                {
                    TryDelete(target + ".part.mp4");
                    TryDelete(target + ".part.webm");
                }
            },
            cancellation,
            p => p);
    }

    internal static async Task<string> RunVoiceDubOrSwapAsync(
        string media,
        string srtPath,
        string? uploadedVoiceRefPath,
        string targetLanguage,
        bool keepOriginalBackgroundFx,
        double startSeconds,
        double durationSeconds,
        double fullMediaSeconds,
        Action<string> status,
        CancellationToken cancellation,
        string? preCleanedVoicePath = null)
    {
        if (!File.Exists(LowbeamPaths.QwenPython) || !File.Exists(LowbeamPaths.VoiceDubSwapScript) || FindQwenTtsModelDir() is null)
        {
            throw new InvalidOperationException("Qwen3-TTS voice cloner is not installed in .venv-qwen.");
        }
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        if (string.IsNullOrWhiteSpace(srtPath) || !File.Exists(srtPath))
        {
            throw new InvalidOperationException("Subtitles are required before dubbing or swapping voices.");
        }

        // Step 1 (OUTSIDE the Qwen3-TTS GPU slot so single-GPU queue never deadlocks):
        // Honor active pre-cleaned audio and user's chosen stem engine (fallback to bandit_v2).
        string? autoRefStem = !string.IsNullOrWhiteSpace(preCleanedVoicePath) && File.Exists(preCleanedVoicePath)
            ? preCleanedVoicePath
            : null;
        string? bgAudioPath = null;
        string dubEngine = string.IsNullOrWhiteSpace(StemEngine) ? "bandit_v2" : StemEngine;
        bool needSplit = keepOriginalBackgroundFx || (string.IsNullOrWhiteSpace(uploadedVoiceRefPath) && autoRefStem is null);
        if (needSplit && fullMediaSeconds >= 1 && fullMediaSeconds <= SubtitleVoiceMaxSeconds)
        {
            status($"Separating speech from background music & effects ({dubEngine})…");
            string cacheFolder = MusicOffCacheFolder(media, dubEngine);
            string? voiceStem = MusicOffCachedVoice(media, dubEngine)
                ?? await SeparateVoiceForSubtitlesAsync(media, fullMediaSeconds, cacheFolder, cancellation, forAsr: false, engine: dubEngine).ConfigureAwait(false);
            string musicStem = MusicOffMusicPath(media, dubEngine);
            if (autoRefStem is null && !string.IsNullOrWhiteSpace(voiceStem) && File.Exists(voiceStem))
            {
                autoRefStem = voiceStem;
            }
            if (keepOriginalBackgroundFx && File.Exists(musicStem) && new FileInfo(musicStem).Length > 4096)
            {
                bgAudioPath = musicStem;
            }
        }

        bool isCustomSwap = !string.IsNullOrWhiteSpace(uploadedVoiceRefPath) && File.Exists(uploadedVoiceRefPath);
        string lang = string.IsNullOrWhiteSpace(targetLanguage) ? "English" : targetLanguage;
        string label = isCustomSwap
            ? $"Swap Voice ({Path.GetFileNameWithoutExtension(uploadedVoiceRefPath)})"
            : $"Auto-Dub to {lang} (Original Voice)";
        string suffix = isCustomSwap
            ? $"voice swapped {Path.GetFileNameWithoutExtension(uploadedVoiceRefPath)}"
            : $"dubbed {lang}";

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            label,
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                bool audioOnly = MediaRegistry.IsAudio(media);
                string ext = audioOnly ? ".wav" : ".mp4";
                string dir = Path.GetDirectoryName(media)!;
                string stem = Path.GetFileNameWithoutExtension(media);
                string target = Path.Combine(dir, $"{stem} ({suffix}){ext}");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{stem} ({suffix} {n}){ext}");
                }

                List<string> args =
                [
                    LowbeamPaths.VoiceDubSwapScript,
                    "--input", media,
                    "--srt", srtPath,
                    "--output", target,
                    "--language", lang,
                    "--ffmpeg", ff.FfmpegPath,
                    "--ffprobe", ff.FfprobePath
                ];
                if (isCustomSwap)
                {
                    args.AddRange(["--voice-ref", uploadedVoiceRefPath!]);
                }
                else if (!string.IsNullOrWhiteSpace(autoRefStem))
                {
                    args.AddRange(["--auto-ref-from", autoRefStem]);
                }
                if (!string.IsNullOrWhiteSpace(bgAudioPath))
                {
                    args.AddRange(["--bg-audio", bgAudioPath]);
                }
                if (startSeconds > 0.01)
                {
                    args.AddRange(["--start", startSeconds.ToString("0.###", CultureInfo.InvariantCulture)]);
                }
                if (durationSeconds > 0.5)
                {
                    double capped = Math.Clamp(durationSeconds, 1, MaxAudioSeconds);
                    args.AddRange(["--duration", capped.ToString("0.###", CultureInfo.InvariantCulture)]);
                }

                ctx.ReportProgress(8, $"{label} (Qwen3-TTS)…");
                status($"{label}: cloning & synthesizing speech locally…");
                try
                {
                    await RunStreamingAsync(
                        LowbeamPaths.QwenPython,
                        LowbeamPaths.PythonScriptsDir,
                        jobToken,
                        line => ReportDirectPipeProgress(ctx, status, label, line),
                        ctx,
                        args.ToArray());
                    if (!File.Exists(target) || new FileInfo(target).Length < 1024)
                    {
                        throw new InvalidDataException($"{label} produced no output file.");
                    }
                    ctx.ReportProgress(100, "Done");
                    return target;
                }
                finally
                {
                    TryDelete(target + ".part.mp4");
                    TryDelete(target + ".part.wav");
                }
            },
            cancellation,
            p => p);
    }

    internal static List<string> OrderPipelineTools(IEnumerable<string> selectedToolIds)
    {
        HashSet<string> set = new(selectedToolIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
        if (set.Contains("seedvr2"))
        {
            set.Remove("sharper");
            set.Remove("fast_sharper");
            // Never pre-blur faces with FastDVDnet before SeedVR2 diffusion — SeedVR2 denoises natively from raw frames.
            set.Remove("denoise");
        }
        else if (set.Contains("sharper") && set.Contains("fast_sharper"))
        {
            set.Remove("fast_sharper");
        }
        List<string> ordered = [];
        foreach (string id in CanonicalPipelineOrder)
        {
            if (set.Contains(id))
            {
                ordered.Add(id);
            }
        }
        return ordered;
    }

    internal static async Task<(string BeforePng, string AfterPng, string Summary)> CreateFramePreviewAsync(
        IReadOnlyList<string> selectedToolIds,
        string media,
        double atSeconds,
        FfmpegRuntimeValidation ffmpeg,
        Action<string> status,
        CancellationToken cancellation)
    {
        List<string> ordered = OrderPipelineTools(selectedToolIds)
            .Where(id => id is "denoise" or "darkir" or "fast_sharper" or "sharper" or "codeformer")
            .ToList();
        if (ordered.Count == 0)
        {
            throw new InvalidOperationException("1-frame preview works with Grain Clean, DarkIR, Quick Clean & Sharpen, Bigger & Sharper, or CodeFormer Faces.");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Preview 1 Frame",
            Path.GetFileName(media),
            async (ctx, jobToken) =>
            {
                string work = Path.Combine(Path.GetTempPath(), "lowbeam_prev_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                try
                {
                    string beforePng = Path.Combine(work, "before.png");
                    string curPng = beforePng;
                    double ss = Math.Max(0, atSeconds);

                    ctx.ReportProgress(15, "Grabbing frame…");
                    status("Grabbing frame…");
                    await RunStreamingAsync(
                        ffmpeg.FfmpegPath, null, jobToken, null, ctx,
                        "-hide_banner", "-loglevel", "error", "-y",
                        "-ss", ss.ToString("0.###", CultureInfo.InvariantCulture), "-i", media,
                        "-frames:v", "1", beforePng);
                    if (!File.Exists(beforePng))
                    {
                        throw new InvalidDataException("Could not grab the current frame.");
                    }

                    List<string> applied = [];
                    int step = 0;
                    foreach (string id in ordered)
                    {
                        step++;
                        string nextPng = Path.Combine(work, $"step_{step}_{id}.png");
                        double pct = 20 + (step / (double)ordered.Count) * 70;
                        if (id == "denoise" && FindFastDvdNetModel() is { } denoiseModel && File.Exists(LowbeamPaths.FastDvdNetScript))
                        {
                            ctx.ReportProgress(pct, "Preview: FastDVDnet 5-frame denoise…");
                            status("Preview: cleaning grain across 5 frames…");
                            string burstDir = Path.Combine(work, "burst");
                            Directory.CreateDirectory(burstDir);
                            double burstStart = Math.Max(0, ss - 0.12);
                            await RunStreamingAsync(
                                ffmpeg.FfmpegPath, null, jobToken, null, ctx,
                                "-hide_banner", "-loglevel", "error", "-y",
                                "-ss", burstStart.ToString("0.###", CultureInfo.InvariantCulture), "-i", media,
                                "-frames:v", "5", Path.Combine(burstDir, "%04d.png"));
                            await RunStreamingAsync(
                                LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.FastDvdNetScript), jobToken, null, ctx,
                                LowbeamPaths.FastDvdNetScript, "--preview-burst", burstDir, "--output", nextPng, "--model", denoiseModel, "--sigma", "22");
                            applied.Add("Grain Clean");
                        }
                        else if (id == "darkir" && File.Exists(LowbeamPaths.DarkIrFastScript))
                        {
                            ctx.ReportProgress(pct, "Preview: DarkIR brighten…");
                            status("Preview: brightening frame (DarkIR)…");
                            await RunStreamingAsync(
                                LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.DarkIrFastScript), jobToken, null, ctx,
                                LowbeamPaths.DarkIrFastScript, "--image", curPng, nextPng);
                            applied.Add("DarkIR");
                        }
                        else if (id is "fast_sharper" or "sharper" && File.Exists(LowbeamPaths.SpandrelUpscaleScript))
                        {
                            string? modelPath = id == "fast_sharper" ? FindFastUpscaleModel() : FindUpscaleModel();
                            if (modelPath is null) continue;
                            string label = id == "fast_sharper" ? "SPAN-ldl 2×" : "RealPLKSR 2×";
                            ctx.ReportProgress(pct, $"Preview: {label}…");
                            status($"Preview: sharpening frame ({label})…");
                            await RunStreamingAsync(
                                LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.SpandrelUpscaleScript), jobToken, null, ctx,
                                LowbeamPaths.SpandrelUpscaleScript, "--input", curPng, "--output", nextPng, "--model", modelPath);
                            applied.Add(label);
                        }
                        else if (id == "codeformer" && FindCodeFormerModel() is not null && File.Exists(LowbeamPaths.CodeFormerVideoScript))
                        {
                            ctx.ReportProgress(pct, "Preview: CodeFormer face refiner…");
                            status("Preview: refining faces (CodeFormer)…");
                            await RunStreamingAsync(
                                LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.CodeFormerVideoScript), jobToken, null, ctx,
                                LowbeamPaths.CodeFormerVideoScript, "--image-in", curPng, "--image-out", nextPng,
                                "--fidelity", Math.Clamp(CodeFormerFidelity, 0.25, 0.90).ToString("0.00", CultureInfo.InvariantCulture));
                            applied.Add("CodeFormer Faces");
                        }
                        if (File.Exists(nextPng))
                        {
                            curPng = nextPng;
                        }
                    }

                    if (string.Equals(curPng, beforePng, StringComparison.OrdinalIgnoreCase) || !File.Exists(curPng))
                    {
                        throw new InvalidDataException("Preview produced no enhanced frame.");
                    }
                    ctx.ReportProgress(100, "Preview ready");
                    return (BeforePng: beforePng, AfterPng: curPng, Summary: string.Join(" → ", applied));
                }
                catch
                {
                    RemoveFolder(work);
                    throw;
                }
            },
            cancellation,
            p => p.AfterPng);
    }

    internal static async Task<string> CreatePipelineAsync(
        IReadOnlyList<string> selectedToolIds,
        string media,
        double startSeconds,
        double durationSeconds,
        bool isWholeVideo,
        FfmpegRuntimeValidation ffmpeg,
        Action<string> status,
        CancellationToken cancellation,
        bool useCloudGpu = false,
        string? lookFilter = null)
    {
        List<string> ordered = OrderPipelineTools(selectedToolIds);
        if (ordered.Count == 0)
        {
            throw new ArgumentException("Pick 1 or more fixes first.");
        }

        // Silent videos cannot be voice-cleaned: drop those steps up front instead of failing at the very end.
        if (ordered.Any(id => id is "voices" or "lavasr" or "mossformer") && !await HasAudioStreamAsync(ffmpeg.FfprobePath, media, cancellation).ConfigureAwait(false))
        {
            ordered.RemoveAll(id => id is "voices" or "lavasr" or "mossformer");
            status("This video has no sound, so the voice-cleaning step was skipped.");
            if (ordered.Count == 0)
            {
                throw new InvalidDataException("This video has no sound to clean.");
            }
        }

        double cap = ordered.Contains("seedvr2") ? MaxSeedVr2Seconds : MaxVideoSeconds;
        if (durationSeconds > cap)
        {
            status($"Long section: processing the first {cap / 60:0.#} minutes (the limit for these tools).");
            durationSeconds = cap;
            isWholeVideo = false;
        }

        if (ordered.Count == 1)
        {
            string singleId = ordered[0];
            string singleResult;
            if (singleId == "darkir")
            {
                double darkSec = Math.Clamp(Math.Round(durationSeconds), 1, DarkIrCopyService.MaxSeconds);
                DarkIrResult dr = await new DarkIrCopyService().CreateAsync(
                    media, startSeconds, darkSec,
                    TimeSpan.FromSeconds(Math.Max(0, startSeconds)).ToString(startSeconds >= 3600 ? "h\\:mm\\:ss" : "m\\:ss", CultureInfo.InvariantCulture),
                    cancellation, useCloudGpu: useCloudGpu).ConfigureAwait(false);
                singleResult = dr.OutputPath;
            }
            else
            {
                EnhanceTool singleTool = Tools.First(t => t.Id == singleId);
                singleResult = await CreateAsync(singleTool, media, startSeconds, durationSeconds, ffmpeg, status, cancellation, useCloudGpu).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(lookFilter) && lookFilter != "null" && File.Exists(singleResult))
            {
                await ApplyLookFilterInPlaceAsync(ffmpeg.FfmpegPath, singleResult, lookFilter, durationSeconds, status, cancellation).ConfigureAwait(false);
            }
            return singleResult;
        }

        if (useCloudGpu && ordered.Count > 1 && ordered.All(CloudGpuService.IsSupportedTool))
        {
            string origDir = Path.GetDirectoryName(media)!;
            string origStem = Path.GetFileNameWithoutExtension(media);
            string tag = string.Join('+', ordered) + " cloud";
            string target = Path.Combine(origDir, $"{origStem} ({tag}).mp4");
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(origDir, $"{origStem} ({tag} {n}).mp4");
            }
            CloudToolSpec[] specs = ordered.Select(id => new CloudToolSpec(id)).ToArray();
            string cloudOut = await CloudGpuService.RunCloudBatchedVideoJobAsync(
                specs,
                $"{ordered.Count}× Tandem Cloud AI",
                media,
                startSeconds,
                durationSeconds,
                target,
                maskPath: null,
                ffmpeg,
                status,
                cancellation).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(lookFilter) && lookFilter != "null" && File.Exists(cloudOut))
            {
                await ApplyLookFilterInPlaceAsync(ffmpeg.FfmpegPath, cloudOut, lookFilter, durationSeconds, status, cancellation).ConfigureAwait(false);
            }
            return cloudOut;
        }

        string pipeWork = Path.Combine(Path.GetTempPath(), "lowbeam_pipe_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pipeWork);
        try
        {
            string stage0 = Path.Combine(pipeWork, "stage_0.mp4");
            status($"Preparing section for {ordered.Count} tandem fixes…");
            if (isWholeVideo && startSeconds <= 0.05)
            {
                try
                {
                    await RunAsync(ffmpeg.FfmpegPath, folder: null, cancellation,
                        "-hide_banner", "-loglevel", "error", "-y",
                        "-i", media, "-t", durationSeconds.ToString("0.###", CultureInfo.InvariantCulture), "-map", "0:v:0", "-map", "0:a:0?",
                        "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", stage0).ConfigureAwait(false);
                }
                catch when (!cancellation.IsCancellationRequested)
                {
                    await RunAsync(ffmpeg.FfmpegPath, folder: null, cancellation,
                        "-hide_banner", "-loglevel", "error", "-y",
                        "-i", media, "-t", durationSeconds.ToString("0.###", CultureInfo.InvariantCulture), "-map", "0:v:0", "-map", "0:a:0?",
                        "-c:v", "libx264", "-crf", "15", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", stage0).ConfigureAwait(false);
                }
            }
            else
            {
                string ss = Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                string len = Math.Clamp(durationSeconds, 1, MaxVideoSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                await RunAsync(ffmpeg.FfmpegPath, folder: null, cancellation,
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-ss", ss, "-i", media, "-t", len,
                    "-map", "0:v:0", "-map", "0:a:0?",
                    "-c:v", "libx264", "-crf", "15", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", stage0).ConfigureAwait(false);
            }

            string currentPath = stage0;
            List<string> suffixes = [];
            for (int i = 0; i < ordered.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                string stepId = ordered[i];
                string nextPath;
                if (stepId == "darkir")
                {
                    suffixes.Add("Brighter AI");
                    int stepIdx = i + 1;
                    status($"Step {stepIdx}/{ordered.Count}: Brightening dark scenes (DarkIR)…");
                    double darkSec = Math.Clamp(Math.Round(durationSeconds), 1, DarkIrCopyService.MaxSeconds);
                    DarkIrResult dr = await new DarkIrCopyService().CreateAsync(
                        currentPath, 0, darkSec, "pipeline", cancellation, useCloudGpu: useCloudGpu).ConfigureAwait(false);
                    nextPath = dr.OutputPath;
                }
                else
                {
                    EnhanceTool stepTool = Tools.First(t => t.Id == stepId);
                    suffixes.Add(stepTool.Suffix);
                    int stepIdx = i + 1;
                    nextPath = await CreateAsync(
                        stepTool, currentPath, 0, durationSeconds, ffmpeg,
                        msg => status($"Step {stepIdx}/{ordered.Count}: {stepTool.Label} — {msg}"),
                        cancellation, useCloudGpu: useCloudGpu).ConfigureAwait(false);
                }

                if (!File.Exists(nextPath))
                {
                    throw new InvalidDataException($"Pipeline step {stepId} produced no output file.");
                }

                if (!string.Equals(currentPath, nextPath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(currentPath);
                }
                currentPath = nextPath;
            }

            string origDir = Path.GetDirectoryName(media)!;
            string origStem = Path.GetFileNameWithoutExtension(media);
            string tag = string.Join('+', suffixes);
            string target = Path.Combine(origDir, $"{origStem} ({tag}).mp4");
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(origDir, $"{origStem} ({tag} {n}).mp4");
            }

            string partTarget = Path.Combine(origDir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");
            try
            {
                if (File.Exists(partTarget)) File.Delete(partTarget);
                try
                {
                    File.Move(currentPath, partTarget, overwrite: true);
                }
                catch (IOException)
                {
                    File.Copy(currentPath, partTarget, overwrite: true);
                    TryDelete(currentPath);
                }
                File.Move(partTarget, target, overwrite: false);
            }
            finally
            {
                try { if (File.Exists(partTarget)) File.Delete(partTarget); } catch { }
            }

            if (!string.IsNullOrWhiteSpace(lookFilter) && lookFilter != "null" && File.Exists(target))
            {
                await ApplyLookFilterInPlaceAsync(ffmpeg.FfmpegPath, target, lookFilter, durationSeconds, status, cancellation).ConfigureAwait(false);
            }

            return target;
        }
        finally
        {
            RemoveFolder(pipeWork);
        }
    }

    private static async Task ApplyLookFilterInPlaceAsync(
        string ffmpegPath,
        string videoPath,
        string lookFilter,
        double durationSeconds,
        Action<string> status,
        CancellationToken cancellation)
    {
        string ext = Path.GetExtension(videoPath);
        if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mka", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".flac", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
        string tmpOut = Path.Combine(Path.GetDirectoryName(videoPath)!, "." + Path.GetFileNameWithoutExtension(videoPath) + ".look.part" + ext);
        string vf = $"{lookFilter},scale=trunc(iw/2)*2:trunc(ih/2)*2";
        status("Applying your Look color fixes…");
        try
        {
            int rc = await GpuJobCoordinator.Shared.EnqueueAsync(
                "Apply Look color fixes",
                Path.GetFileName(videoPath),
                async (ctx, ct) =>
                {
                    string[] nvenc =
                    [
                        "-hide_banner", "-loglevel", "error", "-stats", "-y",
                        "-i", videoPath, "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "0", "-vf", vf,
                        "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                        "-c:a", "copy", "-movflags", "+faststart", tmpOut
                    ];
                    int code = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpegPath, nvenc, Math.Max(1.0, durationSeconds), "Applying Look color fixes (NVENC)…", ct).ConfigureAwait(false);
                    if (code != 0 && !ct.IsCancellationRequested)
                    {
                        TryDelete(tmpOut);
                        string[] cpu =
                        [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-i", videoPath, "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "0", "-vf", vf,
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                            "-c:a", "copy", "-movflags", "+faststart", tmpOut
                        ];
                        code = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                            ctx, ffmpegPath, cpu, Math.Max(1.0, durationSeconds), "Applying Look color fixes (CPU)…", ct).ConfigureAwait(false);
                    }
                    return code;
                },
                cancellation).ConfigureAwait(false);

            if (rc == 0 && File.Exists(tmpOut) && new FileInfo(tmpOut).Length > 1024)
            {
                File.Move(tmpOut, videoPath, overwrite: true);
            }
        }
        finally
        {
            TryDelete(tmpOut);
        }
    }
}
