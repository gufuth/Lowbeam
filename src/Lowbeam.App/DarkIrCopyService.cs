using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Lowbeam.App;

internal sealed record DarkIrRuntime(bool Ready, string Summary, string PythonPath, string ScriptPath);

internal sealed record DarkIrResult(string OutputPath, double DurationSeconds, string Summary);

/// <summary>
/// "Brighter dark scenes": runs the local DarkIR low-light model on one saved range and writes a
/// brightened copy next to the original. The source file is never touched, an existing file is
/// never overwritten, and cancelling kills the whole worker process tree.
/// </summary>
internal sealed class DarkIrCopyService
{
    internal const double MaxSeconds = 600;
    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromMinutes(40);

    internal static DarkIrRuntime FindRuntime()
    {
        List<string> roots = new();
        string? fromEnvironment = Environment.GetEnvironmentVariable("LOWBEAM_DARKIR_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            roots.Add(fromEnvironment);
        }
        roots.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam", "Components", "DarkIR"));
        roots.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Desktop", "PROJECT ZERO", "tools", "DarkIR"));

        foreach (string root in roots)
        {
            bool useFast = File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.DarkIrFastScript);
            string python = useFast
                ? LowbeamPaths.VisionPython
                : Path.Combine(root, "venv312", "Scripts", "python.exe");
            string script = useFast
                ? LowbeamPaths.DarkIrFastScript
                : Path.Combine(root, "darkir_local.py");
            string weight = Path.Combine(root, "models", "DarkIR_384.pt");
            if (File.Exists(python) && File.Exists(script) && File.Exists(weight))
            {
                return new DarkIrRuntime(true, "Ready.", python, script);
            }
        }
        return new DarkIrRuntime(false, "The DarkIR model files were not found on this PC.", string.Empty, string.Empty);
    }

    internal async Task<DarkIrResult> CreateAsync(
        string sourcePath,
        double startSeconds,
        double durationSeconds,
        string rangeLabel,
        CancellationToken cancellationToken,
        bool useCloudGpu = false)
    {
        double maxSeconds = useCloudGpu ? 600 : MaxSeconds;
        if (durationSeconds < 1 || durationSeconds > maxSeconds)
        {
            throw new ArgumentException($"Brighter dark scenes works on saved ranges of 1 to {(int)maxSeconds} seconds.");
        }
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        if (!ffmpeg.Ready)
        {
            throw new InvalidOperationException(ffmpeg.Summary);
        }
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The original video is missing.", sourcePath);
        }

        if (useCloudGpu)
        {
            string cloudFolder = Path.GetDirectoryName(sourcePath) ?? LowbeamPaths.AppDataRoot;
            string cloudStem = Path.GetFileNameWithoutExtension(sourcePath);
            string cloudLabel = rangeLabel.Replace(':', '-').Replace('–', '-').Replace(" ", string.Empty);
            string cloudOutput = Path.Combine(cloudFolder, $"{cloudStem} brighter {cloudLabel}.mp4");
            for (int copy = 2; File.Exists(cloudOutput); copy++)
            {
                cloudOutput = Path.Combine(cloudFolder, $"{cloudStem} brighter {cloudLabel} ({copy}).mp4");
            }

            string finalPath = await CloudGpuService.RunCloudVideoJobAsync(
                "darkir",
                "Brighter dark scenes",
                sourcePath,
                startSeconds,
                durationSeconds,
                cloudOutput,
                maskPath: null,
                ffmpeg,
                statusCallback: null,
                cancellationToken).ConfigureAwait(false);
            double cloudSeconds = await ProbeSecondsAsync(ffmpeg.FfprobePath, finalPath, cancellationToken).ConfigureAwait(false);
            return new DarkIrResult(finalPath, cloudSeconds, "Brightened copy saved next to your video (Cloud GPU).");
        }

        DarkIrRuntime runtime = FindRuntime();
        if (!runtime.Ready)
        {
            throw new InvalidOperationException(runtime.Summary);
        }

        string jobRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam", "Jobs", "darkir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobRoot);
        string clip = Path.Combine(jobRoot, "range.mp4");
        string restored = Path.Combine(jobRoot, "brighter.mp4");

        using CancellationTokenSource timeout = new(SafetyTimeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Brighter dark scenes",
            Path.GetFileName(sourcePath),
            async (ctx, jobToken) =>
            {
                try
                {
                    ctx.ReportProgress(5, "Extracting clip…");
                    await RunAsync(ffmpeg.FfmpegPath, new[]
                    {
                        "-hide_banner", "-loglevel", "error", "-n",
                        "-ss", Seconds(startSeconds), "-i", sourcePath, "-t", Seconds(durationSeconds),
                        "-c:v", "libx264", "-preset", "veryfast", "-crf", "14", "-c:a", "aac", "-b:a", "192k", clip
                    }, ctx, jobToken).ConfigureAwait(false);

                    // The video may end before the stretch the user asked for, so judge the result against the real cut.
                    double expectedSeconds = await ProbeSecondsAsync(ffmpeg.FfprobePath, clip, jobToken).ConfigureAwait(false);
                    ctx.ReportProgress(25, "Running DarkIR on GPU…");
                    await RunAsync(runtime.PythonPath, new[] { "-I", runtime.ScriptPath, clip, restored }, ctx, jobToken)
                        .ConfigureAwait(false);

                    ctx.ReportProgress(95, "Verifying output…");
                    if (!File.Exists(restored) || new FileInfo(restored).Length < 50_000)
                    {
                        throw new InvalidDataException("DarkIR did not produce a usable video.");
                    }
                    double resultSeconds = await ProbeSecondsAsync(ffmpeg.FfprobePath, restored, jobToken).ConfigureAwait(false);
                    if (Math.Abs(resultSeconds - expectedSeconds) > 1.5)
                    {
                        throw new InvalidDataException("The brightened copy has the wrong length, so it was discarded.");
                    }

                    string folder = Path.GetDirectoryName(sourcePath) ?? jobRoot;
                    string stem = Path.GetFileNameWithoutExtension(sourcePath);
                    string label = rangeLabel.Replace(':', '-').Replace('–', '-').Replace(" ", string.Empty);
                    string output = Path.Combine(folder, $"{stem} brighter {label}.mp4");
                    for (int copy = 2; File.Exists(output); copy++)
                    {
                        output = Path.Combine(folder, $"{stem} brighter {label} ({copy}).mp4");
                    }
                    string partOut = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(output) + ".part.mp4");
                    try
                    {
                        File.Copy(restored, partOut, overwrite: true);
                        File.Move(partOut, output, overwrite: false);
                    }
                    finally
                    {
                        try { if (File.Exists(partOut)) File.Delete(partOut); } catch { }
                    }
                    return new DarkIrResult(output, resultSeconds, "Brightened copy saved next to your video.");
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("Brighter dark scenes took longer than 40 minutes and was stopped.");
                }
                finally
                {
                    TryDeleteFolder(jobRoot);
                }
            },
            linked.Token,
            r => r.OutputPath).ConfigureAwait(false);
    }

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task RunAsync(string file, IEnumerable<string> arguments, GpuJobContext ctx, CancellationToken token)
    {
        ProcessStartInfo info = new()
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using Process process = new() { StartInfo = info };
        if (!process.Start())
        {
            throw new InvalidOperationException($"{Path.GetFileName(file)} did not start.");
        }
        ctx.TrackProcess(process);
        // Keep the player smooth: the worker yields the processor to the video you are watching.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        Task<string> errors = process.StandardError.ReadToEndAsync();
        Task output = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) is not null)
            {
                if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                    double.TryParse(line.AsSpan(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                {
                    ctx.ReportProgress(25 + (pct * 0.70), "Running DarkIR on GPU…");
                }
            }
        }, CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ctx.KillOwnedProcesses();
            throw;
        }
        finally
        {
            ctx.UntrackProcess(process);
        }
        string errorText = await errors.ConfigureAwait(false);
        await output.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string tail = errorText.Length > 300 ? errorText[^300..] : errorText;
            throw new InvalidOperationException($"{Path.GetFileName(file)} stopped: {tail.Trim()}");
        }
    }

    private static async Task<double> ProbeSecondsAsync(string ffprobe, string path, CancellationToken token)
    {
        ProcessStartInfo info = new()
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        foreach (string argument in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", path })
        {
            info.ArgumentList.Add(argument);
        }
        using Process process = new() { StartInfo = info };
        process.Start();
        string text = await process.StandardOutput.ReadToEndAsync(token).ConfigureAwait(false);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Leftover temp files in LocalAppData are harmless.
        }
    }
}
