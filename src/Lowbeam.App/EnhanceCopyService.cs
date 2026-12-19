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
        new("sharper", "Bigger and sharper", "Twice the size with extra detail, not a stretch. Uses RealPLKSR on CUDA when installed.", "sharper", "realesrgan", "realesrgan-ncnn-vulkan.exe"),
        new("seedvr2", "Potato Video Rescue (SeedVR2 3B)", "ByteDance SeedVR2 3B diffusion restorer for rescuing blurry or compressed footage without ghosting (slow).", "seedvr2", "", "", "seedvr2_rescue.py"),
        new("smoother", "Smoother motion", "Doubles the frames so pans and fast action flow (RIFE v4.26).", "smoother", "rife", "rife-ncnn-vulkan.exe"),
        new("denoise", "Clean grain (FastDVDnet)", "Removes heavy film grain & noise across 5 frames cleanly without ghosting.", "clean grain", "", "", "fastdvdnet_denoise.py"),
        // Sound: strips hiss, hum and room noise from the voices, keeps the picture as it is.
        new("voices", "Save noise-free copy", "Takes hiss, hum, fans and room noise out of the sound so talking is clearer. The picture is kept as it is.", "clean voices", "deepfilter", "deep-filter.exe"),
        // Python tools: about 10 to 15 seconds per picture, so they work on the frame you are looking at.
        new("clean", "Clean this frame", "Removes noise and grain from the picture on screen. Saves a PNG.", "clean", "", "", "restormer.py"),
        new("deblur", "Fix motion blur", "Sharpens motion blur in the picture on screen using Restormer. Saves a PNG.", "deblurred", "", "", "restormer.py"),
        new("faces", "Fix faces in this frame", "Restores blurry or damaged faces in the picture on screen. Saves a PNG.", "faces", "", "", "pmrf_faces.py"),
        new("colour", "Colour this frame", "Adds colour to a black and white picture on screen. Saves a PNG.", "coloured", "", "", "ddcolor.py"),
        new("cutout", "Remove the background", "Cuts the person or object out of the picture on screen and saves a PNG with a see-through background.", "no background", "", "", "birefnet_cutout.py"),
        // Sound: splits voices + effects from music & singing, keeping both as separate sound tracks.
        new("stems", "Remove music & singing (keep voices)", "Takes music and singing out while keeping spoken dialogue and natural room sound, and saves a new copy.", "voice and music", "", "", "audio_separate.py"),
        new("resemble", "Studio voice restore (Resemble AI)", "Rebuilds muffled, noisy, or thin speech into studio-clear audio without re-encoding video.", "studio voice", "", "", "resemble_voice.py"),
        new("mossformer", "Archival / De-Reverb Rescue (MossFormer2)", "Removes heavy room echo and archival noise at 48 kHz without re-encoding video.", "archival clean", "", "", "mossformer_rescue.py")
    ];

    private static string ToolsRoot => LowbeamPaths.ToolsRoot;

    internal static double ResembleMix { get; set; } = 0.45;
    internal static bool ResembleChainMossFormer { get; set; }
    internal static string StemEngine { get; set; } = "bs_roformer";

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
        string dit = Path.Combine(modelsDir, "seedvr2_ema_3b-Q4_K_M.gguf");
        string vae = Path.Combine(modelsDir, "ema_vae_fp16.safetensors");
        return File.Exists(dit) && File.Exists(vae) ? dit : null;
    }

    internal static string? FindFastDvdNetModel()
    {
        string path = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "Denoise", "fastdvdnet.pth");
        return File.Exists(path) ? path : null;
    }
    private static string VenvPythonFor(EnhanceTool tool)
    {
        if (tool.Id is "sharper" or "smoother" or "denoise" or "clean" or "deblur" or "faces" or "colour" or "cutout" && File.Exists(LowbeamPaths.VisionPython))
        {
            return LowbeamPaths.VisionPython;
        }
        if (tool.Id is "stems" or "resemble" or "mossformer" && File.Exists(LowbeamPaths.AudioPython))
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

        if (tool.Script is not null)
        {
            string scriptPath = tool.Id switch
            {
                "stems" => LowbeamPaths.AudioSeparateScript,
                "cutout" => LowbeamPaths.BiRefNetScript,
                "resemble" => LowbeamPaths.ResembleScript,
                "mossformer" => LowbeamPaths.MossFormerScript,
                "faces" => LowbeamPaths.PmrfFacesScript,
                "denoise" => LowbeamPaths.FastDvdNetScript,
                "clean" or "deblur" when File.Exists(LowbeamPaths.RestormerScript) => LowbeamPaths.RestormerScript,
                "colour" when File.Exists(LowbeamPaths.DdColorScript) => LowbeamPaths.DdColorScript,
                _ => Path.Combine(ToolsRoot, "enhance_wrappers", tool.Script)
            };
            return File.Exists(VenvPythonFor(tool)) && File.Exists(scriptPath) ? ToolsRoot : null;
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
        if (tool.Id == "stems")
        {
            return await CreateStemsAsync(tool, media, startSeconds, seconds, ffmpeg, status, cancellation);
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

        if (tool.Script is not null && tool.Id != "denoise")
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
                    string inDir = Path.Combine(work, "in");
                    string outDir = Path.Combine(work, "out");
                    Directory.CreateDirectory(inDir);
                    Directory.CreateDirectory(outDir);
                    string ss = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    string len = seconds.ToString("0.###", CultureInfo.InvariantCulture);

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
                                string? upscaleModel = FindUpscaleModel();
                                if (upscaleModel is not null && File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.SpandrelUpscaleScript))
                                {
                                    await RunStreamingAsync(LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.SpandrelUpscaleScript), jobToken,
                                        line => ReportPythonProgress(ctx, status, tool.Label, line),
                                        LowbeamPaths.SpandrelUpscaleScript, "--input-dir", inDir, "--output-dir", outDir, "--model", upscaleModel);
                                }
                                else
                                {
                                    await RunAsync(exe, folder, jobToken, "-i", inDir, "-o", outDir, "-n", "realesrgan-x4plus", "-s", "2", "-f", "png",
                                        "-m", Path.Combine(folder, "models"));
                                }
                                break;
                            }
                        case "smoother":
                            {
                                string rifeV426Pkl = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "RIFE", "rife-v4.26", "train_log", "flownet.pkl");
                                if (File.Exists(rifeV426Pkl) && File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.RifeV426Script))
                                {
                                    await RunStreamingAsync(LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.RifeV426Script), jobToken,
                                        line => ReportPythonProgress(ctx, status, tool.Label, line),
                                        LowbeamPaths.RifeV426Script, "--input-dir", inDir, "--output-dir", outDir);
                                }
                                else
                                {
                                    await RunAsync(exe, folder, jobToken, "-i", inDir, "-o", outDir, "-m", Path.Combine(folder, "rife-v4.6"), "-f", "%08d.png");
                                }
                                outFps = fps * 2;
                                break;
                            }
                        case "denoise":
                            {
                                string denoiseModel = FindFastDvdNetModel() ?? throw new InvalidOperationException("FastDVDnet weights are not installed.");
                                await RunStreamingAsync(LowbeamPaths.VisionPython, Path.GetDirectoryName(LowbeamPaths.FastDvdNetScript), jobToken,
                                    line => ReportPythonProgress(ctx, status, tool.Label, line),
                                    LowbeamPaths.FastDvdNetScript, "--input-dir", inDir, "--output-dir", outDir, "--model", denoiseModel, "--sigma", "22");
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

    /// <summary>Longest film the subtitle writer will take the music out of first (separating a whole film is slow and large).</summary>
    internal const double SubtitleVoiceMaxSeconds = 40 * 60;

    /// <summary>Voices alone (music and effects removed) for the subtitle writer. Returns the voice file, or null when the
    /// tool is not installed, the graphics card is busy, the film is too long, or the separation fails.</summary>
    internal static async Task<string?> SeparateVoiceForSubtitlesAsync(
        string media, double seconds, string outDir, CancellationToken cancellation, bool forAsr = false)
    {
        EnhanceTool? tool = Tools.FirstOrDefault(t => t.Id == "stems");
        if (tool is null || WhyNot(tool) is not null || seconds < 1 || seconds > SubtitleVoiceMaxSeconds)
        {
            return null;
        }

        try
        {
            return await GpuJobCoordinator.Shared.EnqueueAsync(
                "Separate voices",
                Path.GetFileName(media),
                async (ctx, jobToken) =>
                {
                    ctx.ReportProgress(20, "Separating voices & effects from music & singing…");
                    string script = LowbeamPaths.AudioSeparateScript;
                    string work = Path.Combine(outDir, "voices");
                    Directory.CreateDirectory(work);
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
                        "--engine", StemEngine);
                    string asrVoice = Path.Combine(work, "asr_voice.wav");
                    string speechFx = Path.Combine(work, "speech_effects.wav");
                    string voice = Path.Combine(work, "voice.wav");
                    if (forAsr)
                    {
                        return File.Exists(asrVoice) && new FileInfo(asrVoice).Length > 4096 ? asrVoice : null;
                    }
                    if (File.Exists(speechFx) && new FileInfo(speechFx).Length > 4096)
                    {
                        return speechFx;
                    }
                    return File.Exists(voice) && new FileInfo(voice).Length > 4096 ? voice : null;
                },
                cancellation);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Where the whole-film voices-only file for this video is kept: one managed folder under the user's
    /// local app data (never beside the video), keyed by path, size and date so a changed file gets a fresh one.</summary>
    internal static string MusicOffCacheFolder(string media)
    {
        FileInfo info = new(media);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{StemEngine}")))[..16];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "cache", "music_off", key);
    }

    internal static string? MusicOffCachedAsrVoice(string media)
    {
        string asrVoice = Path.Combine(MusicOffCacheFolder(media), "voices", "asr_voice.wav");
        string music = MusicOffMusicPath(media);
        if (File.Exists(asrVoice) && new FileInfo(asrVoice).Length > 4096 && File.Exists(music))
        {
            return asrVoice;
        }
        return null;
    }

    internal static string? MusicOffCachedVoice(string media)
    {
        string speechFx = Path.Combine(MusicOffCacheFolder(media), "voices", "speech_effects.wav");
        string voice = Path.Combine(MusicOffCacheFolder(media), "voices", "voice.wav");
        string music = MusicOffMusicPath(media);
        if (File.Exists(speechFx) && new FileInfo(speechFx).Length > 4096 && File.Exists(music))
        {
            return speechFx;
        }
        return File.Exists(voice) && new FileInfo(voice).Length > 4096 && File.Exists(music) ? voice : null;
    }

    internal static string MusicOffMusicPath(string media) => Path.Combine(MusicOffCacheFolder(media), "voices", "music.wav");

    /// <summary>Whole-film voices only, kept in the cache. Returns the file, or a plain reason it could not be made.</summary>
    internal static async Task<(string? Voice, string? Reason)> SeparateWholeFilmAsync(
        string media, double seconds, CancellationToken cancellation)
    {
        if (MusicOffCachedVoice(media) is { } cached)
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
            return (null, $"Music off works on videos up to {(int)(SubtitleVoiceMaxSeconds / 60)} minutes for now. This one is {(int)(seconds / 60)} minutes.");
        }

        if (GpuJobCoordinator.Shared.IsBusy)
        {
            return (null, "Another tool is still working. One at a time keeps the graphics card free. Try again when the Jobs card is clear.");
        }

        string? voice = await SeparateVoiceForSubtitlesAsync(media, seconds, MusicOffCacheFolder(media), cancellation);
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
                string progressLabel = tool.Id == "mossformer" ? "Cleaning reverb & noise (MossFormer2)…" : "Restoring studio voice (Resemble)…";
                Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                while (await proc.StandardOutput.ReadLineAsync(jobToken).ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                        double.TryParse(line.AsSpan(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        ctx.ReportProgress(pct, progressLabel);
                    }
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
                Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                while (await proc.StandardOutput.ReadLineAsync(jobToken).ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                        double.TryParse(line.AsSpan(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        ctx.ReportProgress(pct, "SeedVR2 3B rescuing video…");
                    }
                }
                await proc.WaitForExitAsync(jobToken).ConfigureAwait(false);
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
                    await RunStreamingAsync(VenvPythonFor(tool), folder: Path.GetDirectoryName(script), jobToken,
                        line =>
                        {
                            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                                double.TryParse(line.AsSpan(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                            {
                                ctx.ReportProgress(pct * 0.75, "Separating voices & singing…");
                            }
                        },
                        script, "--input", media, "--start", ss, "--seconds", len, "--outdir", work, "--mode", "speech_effects", "--engine", StemEngine);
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
        try
        {
            foreach (string folder in Directory.GetDirectories(Path.GetTempPath(), "lowbeam_enh_*"))
            {
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > TimeSpan.FromMinutes(30))
                {
                    RemoveFolder(folder);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        SweepLongLived();
    }

    /// <summary>Tandem and SeedVR2 work folders legitimately run for hours, so only clear them after a full day.</summary>
    private static void SweepLongLived()
    {
        try
        {
            foreach (string pattern in new[] { "lowbeam_pipe_*", "lowbeam_seedvr2_*" })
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

    private static void ReportPythonProgress(GpuJobContext ctx, Action<string> status, string label, string line)
    {
        ReadOnlySpan<char> span = line.AsSpan().Trim();
        double pct = -1;
        if (span.StartsWith("PROGRESS=", StringComparison.Ordinal))
        {
            double.TryParse(span["PROGRESS=".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
        }
        else if (span.StartsWith("PROGRESS ", StringComparison.Ordinal))
        {
            double.TryParse(span["PROGRESS ".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out pct);
        }
        if (pct >= 0)
        {
            double mapped = 35 + Math.Clamp(pct, 0, 100) * 0.50;
            ctx.ReportProgress(mapped, $"{label} ({(int)Math.Round(pct)}%)");
            status($"{label}: {(int)Math.Round(pct)}%");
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
        RunStreamingAsync(file, folder, cancellation, onStdoutLine: null, arguments);

    private static async Task<string> RunStreamingAsync(
        string file, string? folder, CancellationToken cancellation, Action<string>? onStdoutLine, params string[] arguments)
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
        GpuJobCoordinator.Shared.RegisterProcess(process.Id);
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
            GpuJobCoordinator.Shared.UnregisterProcess(process.Id);
        }
        await output;
        string stdout = stdoutBuilder.ToString();
        string stderr = await errors;
        if (process.ExitCode != 0)
        {
            string tail = stderr.Trim();
            if (tail.Length > 160) { tail = tail[^160..]; }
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

    internal static readonly string[] CanonicalPipelineOrder =
        ["denoise", "darkir", "sharper", "seedvr2", "smoother", "voices", "mossformer"];

    internal static List<string> OrderPipelineTools(IEnumerable<string> selectedToolIds)
    {
        HashSet<string> set = new(selectedToolIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
        if (set.Contains("sharper") && set.Contains("seedvr2"))
        {
            set.Remove("sharper");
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

    internal static async Task<string> CreatePipelineAsync(
        IReadOnlyList<string> selectedToolIds,
        string media,
        double startSeconds,
        double durationSeconds,
        bool isWholeVideo,
        FfmpegRuntimeValidation ffmpeg,
        Action<string> status,
        CancellationToken cancellation,
        bool useCloudGpu = false)
    {
        List<string> ordered = OrderPipelineTools(selectedToolIds);
        if (ordered.Count == 0)
        {
            throw new ArgumentException("Pick 1 or more fixes first.");
        }

        // Silent videos cannot be voice-cleaned: drop those steps up front instead of failing at the very end.
        if (ordered.Any(id => id is "voices" or "mossformer") && !await HasAudioStreamAsync(ffmpeg.FfprobePath, media, cancellation).ConfigureAwait(false))
        {
            ordered.RemoveAll(id => id is "voices" or "mossformer");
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
            if (singleId == "darkir")
            {
                double darkSec = Math.Clamp(Math.Round(durationSeconds), 1, DarkIrCopyService.MaxSeconds);
                DarkIrResult dr = await new DarkIrCopyService().CreateAsync(
                    media, startSeconds, darkSec,
                    TimeSpan.FromSeconds(Math.Max(0, startSeconds)).ToString(startSeconds >= 3600 ? "h\\:mm\\:ss" : "m\\:ss", CultureInfo.InvariantCulture),
                    cancellation, useCloudGpu: useCloudGpu).ConfigureAwait(false);
                return dr.OutputPath;
            }
            EnhanceTool singleTool = Tools.First(t => t.Id == singleId);
            return await CreateAsync(singleTool, media, startSeconds, durationSeconds, ffmpeg, status, cancellation, useCloudGpu).ConfigureAwait(false);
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

            try
            {
                File.Move(currentPath, target, overwrite: false);
            }
            catch (IOException)
            {
                File.Copy(currentPath, target, overwrite: false);
                TryDelete(currentPath);
            }

            return target;
        }
        finally
        {
            RemoveFolder(pipeWork);
        }
    }
}
