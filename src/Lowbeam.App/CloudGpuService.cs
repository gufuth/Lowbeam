using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal sealed record CloudGpuSettings(
    bool Enabled = false,
    string RcloneRemote = "gdrive",
    string RemoteFolder = "LowbeamCloud",
    string NotebookUrl = "",
    int PollIntervalSeconds = 5,
    int TimeoutMinutes = 45)
{
    internal CloudGpuSettings Normalize()
    {
        string remote = (RcloneRemote ?? string.Empty).Trim().TrimEnd(':');
        if (string.IsNullOrWhiteSpace(remote))
        {
            remote = "gdrive";
        }

        string folder = (RemoteFolder ?? string.Empty).Trim().Trim('/', '\\');
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = "LowbeamCloud";
        }

        string url = (NotebookUrl ?? string.Empty).Trim();
        int poll = Math.Clamp(PollIntervalSeconds, 3, 30);
        int timeout = Math.Clamp(TimeoutMinutes, 5, 180);

        return this with
        {
            RcloneRemote = remote,
            RemoteFolder = folder,
            NotebookUrl = url,
            PollIntervalSeconds = poll,
            TimeoutMinutes = timeout
        };
    }
}

internal static class CloudGpuSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    internal static string DefaultPath => Path.Combine(LowbeamPaths.AppDataRoot, "cloud-gpu.json");

    internal static CloudGpuSettings Load() => Load(DefaultPath);

    internal static CloudGpuSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new CloudGpuSettings();
            }

            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new CloudGpuSettings();
            }

            CloudGpuSettings? parsed = JsonSerializer.Deserialize<CloudGpuSettings>(json, JsonOptions);
            return (parsed ?? new CloudGpuSettings()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CloudGpuSettings();
        }
    }

    internal static void Save(CloudGpuSettings settings) => Save(DefaultPath, settings);

    internal static void Save(string path, CloudGpuSettings settings)
    {
        CloudGpuSettings normalized = settings.Normalize();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(normalized, JsonOptions);
        DurableFile.WriteAllTextAtomic(path, json);
    }
}

internal sealed record CloudGpuHealth(bool Ready, string RclonePath, string Summary);

internal sealed record CloudGpuStatusPayload(
    string State,
    double? Percent,
    string? Detail,
    string? Gpu,
    string? Error);

internal static partial class CloudGpuService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"\b(\d{1,3})%", RegexOptions.Compiled)]
    private static partial Regex PercentRegex();

    /// <summary>True only when the user opted into Cloud GPU AND rclone + a Colab notebook URL are actually present.</summary>
    internal static bool IsCloudEnabledAndReady() => IsCloudEnabledAndReady(CloudGpuSettingsStore.Load());

    internal static bool IsCloudEnabledAndReady(CloudGpuSettings s) =>
        s.Enabled && FindRcloneExe() is not null && !string.IsNullOrWhiteSpace(s.NotebookUrl);

    internal static string? FindRcloneExe()
    {
        string? envOverride = Environment.GetEnvironmentVariable("LOWBEAM_RCLONE_EXE");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride))
        {
            return envOverride;
        }

        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), "rclone.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException) { }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetLink = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "rclone.exe");
        if (File.Exists(wingetLink))
        {
            return wingetLink;
        }

        string wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetPackages))
        {
            try
            {
                foreach (string pkgDir in Directory.EnumerateDirectories(wingetPackages, "Rclone.Rclone_*"))
                {
                    string? found = FindFileTopLevels(pkgDir, "rclone.exe", maxDepth: 3);
                    if (found is not null)
                    {
                        return found;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return null;
    }

    private static string? FindFileTopLevels(string root, string fileName, int maxDepth)
    {
        string direct = Path.Combine(root, fileName);
        if (File.Exists(direct))
        {
            return direct;
        }

        if (maxDepth <= 0)
        {
            return null;
        }

        try
        {
            foreach (string sub in Directory.EnumerateDirectories(root))
            {
                string? nested = FindFileTopLevels(sub, fileName, maxDepth - 1);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return null;
    }

    internal static async Task<CloudGpuHealth> InspectAsync(CloudGpuSettings settings, CancellationToken ct = default)
    {
        CloudGpuSettings normalized = settings.Normalize();
        string? rclonePath = FindRcloneExe();
        if (rclonePath is null)
        {
            return new CloudGpuHealth(false, string.Empty, "rclone.exe not found. Install Rclone.Rclone via winget first.");
        }

        (int exitCode, string stdout, string stderr) = await RunSimpleProcessAsync(
            rclonePath, ["listremotes"], ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            string msg = string.IsNullOrWhiteSpace(stderr) ? "rclone listremotes failed." : stderr.Trim();
            return new CloudGpuHealth(false, rclonePath, msg);
        }

        string expected = normalized.RcloneRemote + ":";
        bool hasRemote = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(line => string.Equals(line.Trim(), expected, StringComparison.OrdinalIgnoreCase));

        if (!hasRemote)
        {
            return new CloudGpuHealth(
                false,
                rclonePath,
                $"rclone remote '{expected}' not configured. Run 'rclone config create {normalized.RcloneRemote} drive' first.");
        }

        return new CloudGpuHealth(
            true,
            rclonePath,
            $"Ready — rclone remote '{expected}{normalized.RemoteFolder}' detected (0 MB idle RAM).");
    }

    internal static async Task EnsureRemoteFoldersAsync(CloudGpuSettings settings, CancellationToken ct = default)
    {
        CloudGpuSettings normalized = settings.Normalize();
        string rclonePath = FindRcloneExe() ?? throw new InvalidOperationException("rclone.exe not found.");
        string baseRemote = $"{normalized.RcloneRemote}:{normalized.RemoteFolder}";
        foreach (string sub in new[] { "inbox", "outbox", "status" })
        {
            (int code, _, string err) = await RunSimpleProcessAsync(rclonePath, ["mkdir", $"{baseRemote}/{sub}"], ct).ConfigureAwait(false);
            if (code != 0)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? $"Failed to create remote folder {baseRemote}/{sub}."
                    : err.Trim());
            }
        }
    }

    internal static bool TryParseRcloneProgress(string line, out double percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(line) || (!line.Contains('%') && !line.Contains('/')))
        {
            return false;
        }

        Match match = PercentRegex().Match(line);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            return false;
        }

        percent = Math.Clamp(parsed, 0, 100);
        return true;
    }

    internal static string BuildJobManifestJson(
        string jobId,
        string toolId,
        string sourceFileName,
        bool hasMask,
        double durationSeconds)
    {
        if (toolId is not ("darkir" or "propainter" or "sharper" or "smoother"))
        {
            throw new ArgumentException($"Unsupported Cloud GPU tool ID: '{toolId}'.", nameof(toolId));
        }

        var manifest = new
        {
            job_id = jobId,
            tool = toolId,
            created_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            input_file = "input.mp4",
            mask_file = hasMask ? "mask.png" : null,
            source_name = sourceFileName,
            duration_seconds = Math.Round(durationSeconds, 3),
            @params = new
            {
                scale = 2,
                rife_multiplier = 2
            }
        };

        return JsonSerializer.Serialize(manifest, ManifestJsonOptions);
    }

    internal static async Task<string> RunCloudVideoJobAsync(
        string toolId,
        string jobLabel,
        string sourceMediaPath,
        double startSeconds,
        double durationSeconds,
        string outputPath,
        string? maskPath,
        FfmpegRuntimeValidation ffmpeg,
        Action<string>? statusCallback,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(sourceMediaPath))
        {
            throw new FileNotFoundException("The original video is missing.", sourceMediaPath);
        }

        if (!ffmpeg.Ready)
        {
            throw new InvalidOperationException(ffmpeg.Summary);
        }

        if (maskPath is not null && !File.Exists(maskPath))
        {
            throw new FileNotFoundException("The mask image is missing.", maskPath);
        }

        CloudGpuSettings settings = CloudGpuSettingsStore.Load().Normalize();
        CloudGpuHealth health = await InspectAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!health.Ready)
        {
            throw new InvalidOperationException(health.Summary);
        }

        string rclonePath = health.RclonePath;
        string baseRemote = $"{settings.RcloneRemote}:{settings.RemoteFolder}";
        string jobId = $"{toolId}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32];
        string remoteInboxJob = $"{baseRemote}/inbox/{jobId}";
        string remoteOutboxFile = $"{baseRemote}/outbox/{jobId}/output.mp4";
        string remoteStatusFile = $"{baseRemote}/status/{jobId}.json";

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(settings.TimeoutMinutes));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            $"{jobLabel} (Cloud GPU)",
            Path.GetFileName(sourceMediaPath),
            async (ctx, ct) =>
            {
                string workDir = Path.Combine(LowbeamPaths.AppDataRoot, "Jobs", $"cloud-{toolId}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(workDir);
                string localInput = Path.Combine(workDir, "input.mp4");
                string localManifest = Path.Combine(workDir, "job.json");
                string localResultTemp = Path.Combine(workDir, "output.mp4");

                void UpdateUi(double pct, string detail)
                {
                    ctx.ReportProgress(pct, detail);
                    statusCallback?.Invoke(detail);
                }

                try
                {
                    UpdateUi(5, "Preparing clip for cloud upload…");
                    string ss = Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                    string len = Math.Max(1, durationSeconds).ToString("0.###", CultureInfo.InvariantCulture);

                    await RunTrackedProcessAsync(
                        ffmpeg.FfmpegPath,
                        [
                            "-hide_banner", "-loglevel", "error", "-y",
                            "-ss", ss, "-i", sourceMediaPath, "-t", len,
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "14",
                            "-c:a", "aac", "-b:a", "192k", localInput
                        ],
                        ctx,
                        onLine: null,
                        ct).ConfigureAwait(false);

                    if (!File.Exists(localInput) || new FileInfo(localInput).Length < 1024)
                    {
                        throw new InvalidDataException("Could not extract video clip for Cloud GPU upload.");
                    }

                    double actualDuration = await ProbeDurationAsync(ffmpeg.FfprobePath, localInput, ct).ConfigureAwait(false);
                    bool hasMask = maskPath is not null;
                    if (hasMask)
                    {
                        File.Copy(maskPath!, Path.Combine(workDir, "mask.png"), overwrite: true);
                    }

                    string manifestJson = BuildJobManifestJson(
                        jobId,
                        toolId,
                        Path.GetFileName(sourceMediaPath),
                        hasMask,
                        actualDuration > 0 ? actualDuration : durationSeconds);
                    await File.WriteAllTextAsync(localManifest, manifestJson, ct).ConfigureAwait(false);

                    UpdateUi(12, "Uploading clip to Google Drive via rclone…");
                    await RunTrackedProcessAsync(
                        rclonePath,
                        ["copy", workDir, remoteInboxJob, "--stats", "1s", "--stats-one-line", "-v"],
                        ctx,
                        line =>
                        {
                            if (TryParseRcloneProgress(line, out double pct))
                            {
                                UpdateUi(12 + (pct * 0.13), $"Uploading clip ({pct:0}%)…");
                            }
                        },
                        ct).ConfigureAwait(false);

                    UpdateUi(28, "Waiting for Colab GPU worker (open Lowbeam Cloud Worker notebook)…");
                    int pollCount = 0;
                    bool workerDone = false;

                    while (!workerDone)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(TimeSpan.FromSeconds(settings.PollIntervalSeconds), ct).ConfigureAwait(false);
                        pollCount++;

                        (int catCode, string catOut, _) = await RunSimpleProcessAsync(
                            rclonePath, ["cat", remoteStatusFile], ct).ConfigureAwait(false);

                        if (catCode == 0 && !string.IsNullOrWhiteSpace(catOut))
                        {
                            CloudGpuStatusPayload? payload = TryParseStatusPayload(catOut);
                            if (payload is not null)
                            {
                                string state = (payload.State ?? string.Empty).Trim().ToLowerInvariant();
                                if (state == "done")
                                {
                                    workerDone = true;
                                    break;
                                }

                                if (state == "failed")
                                {
                                    string err = string.IsNullOrWhiteSpace(payload.Error) ? "Unknown remote error." : payload.Error;
                                    throw new InvalidOperationException($"Colab GPU worker failed: {err}");
                                }

                                if (state == "running")
                                {
                                    double remotePct = Math.Clamp(payload.Percent ?? 0, 0, 100);
                                    double mappedPct = 30 + (remotePct * 0.56);
                                    string gpuLabel = string.IsNullOrWhiteSpace(payload.Gpu) ? "Colab" : payload.Gpu;
                                    string detail = string.IsNullOrWhiteSpace(payload.Detail) ? "Processing…" : payload.Detail;
                                    UpdateUi(mappedPct, $"Cloud GPU ({gpuLabel}): {detail}");
                                    continue;
                                }
                            }
                        }

                        if (pollCount % 3 == 0)
                        {
                            (int lsfCode, string lsfOut, _) = await RunSimpleProcessAsync(
                                rclonePath, ["lsf", remoteOutboxFile], ct).ConfigureAwait(false);
                            if (lsfCode == 0 && lsfOut.Contains("output.mp4", StringComparison.OrdinalIgnoreCase))
                            {
                                workerDone = true;
                            }
                        }
                    }

                    UpdateUi(88, "Downloading finished video via rclone…");
                    await RunTrackedProcessAsync(
                        rclonePath,
                        ["copyto", remoteOutboxFile, localResultTemp, "--stats", "1s", "--stats-one-line", "-v"],
                        ctx,
                        line =>
                        {
                            if (TryParseRcloneProgress(line, out double pct))
                            {
                                UpdateUi(88 + (pct * 0.08), $"Downloading result ({pct:0}%)…");
                            }
                        },
                        ct).ConfigureAwait(false);

                    if (!File.Exists(localResultTemp) || new FileInfo(localResultTemp).Length < 50_000)
                    {
                        throw new InvalidDataException("Cloud GPU did not return a usable video.");
                    }

                    string finalPath = EnsureUniqueNonOverwritingPath(outputPath);
                    string? outDir = Path.GetDirectoryName(finalPath);
                    if (!string.IsNullOrEmpty(outDir))
                    {
                        Directory.CreateDirectory(outDir);
                    }

                    File.Move(localResultTemp, finalPath, overwrite: false);
                    UpdateUi(100, "Done (0 MB local VRAM used)");

                    await CleanupRemoteJobBestEffortAsync(rclonePath, baseRemote, jobId).ConfigureAwait(false);
                    return finalPath;
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    await SendCancelFlagBestEffortAsync(rclonePath, remoteInboxJob, workDir).ConfigureAwait(false);
                    throw new TimeoutException($"Cloud GPU job exceeded {settings.TimeoutMinutes} minutes and was stopped.");
                }
                catch (OperationCanceledException)
                {
                    await SendCancelFlagBestEffortAsync(rclonePath, remoteInboxJob, workDir).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    TryDeleteFolder(workDir);
                }
            },
            linked.Token,
            r => r).ConfigureAwait(false);
    }

    private static CloudGpuStatusPayload? TryParseStatusPayload(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<CloudGpuStatusPayload>(json, ManifestJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string EnsureUniqueNonOverwritingPath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
        {
            return desiredPath;
        }

        string dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        for (int n = 2; ; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static async Task SendCancelFlagBestEffortAsync(string rclonePath, string remoteInboxJob, string workDir)
    {
        try
        {
            string flagPath = Path.Combine(workDir, "cancel.flag");
            await File.WriteAllTextAsync(flagPath, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), CancellationToken.None).ConfigureAwait(false);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
            await RunSimpleProcessAsync(rclonePath, ["copyto", flagPath, $"{remoteInboxJob}/cancel.flag"], cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort remote cancellation signal.
        }
    }

    private static async Task CleanupRemoteJobBestEffortAsync(string rclonePath, string baseRemote, string jobId)
    {
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
            await RunSimpleProcessAsync(rclonePath, ["purge", $"{baseRemote}/inbox/{jobId}"], cts.Token).ConfigureAwait(false);
            await RunSimpleProcessAsync(rclonePath, ["purge", $"{baseRemote}/outbox/{jobId}"], cts.Token).ConfigureAwait(false);
            await RunSimpleProcessAsync(rclonePath, ["deletefile", $"{baseRemote}/status/{jobId}.json"], cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort remote cleanup.
        }
    }

    private static async Task<double> ProbeDurationAsync(string ffprobePath, string videoPath, CancellationToken ct)
    {
        (int code, string stdout, _) = await RunSimpleProcessAsync(
            ffprobePath,
            ["-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", videoPath],
            ct).ConfigureAwait(false);
        if (code == 0 && double.TryParse(stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            return seconds;
        }
        return 0;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunSimpleProcessAsync(
        string file,
        IEnumerable<string> arguments,
        CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = new() { StartInfo = psi };
        if (!proc.Start())
        {
            return (-1, string.Empty, $"Failed to start {Path.GetFileName(file)}.");
        }

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string stdout = await outTask.ConfigureAwait(false);
        string stderr = await errTask.ConfigureAwait(false);
        return (proc.ExitCode, stdout, stderr);
    }

    private static async Task RunTrackedProcessAsync(
        string file,
        IEnumerable<string> arguments,
        GpuJobContext ctx,
        Action<string>? onLine,
        CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = new() { StartInfo = psi };
        if (!proc.Start())
        {
            throw new InvalidOperationException($"Failed to start {Path.GetFileName(file)}.");
        }

        ctx.TrackProcess(proc);
        try
        {
            Task<string> outTask = DrainLinesAsync(proc.StandardOutput, onLine, ct);
            Task<string> errTask = DrainLinesAsync(proc.StandardError, onLine, ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                string msg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg)
                    ? $"{Path.GetFileName(file)} exited with code {proc.ExitCode}."
                    : msg);
            }
        }
        finally
        {
            ctx.UntrackProcess(proc);
        }
    }

    private static async Task<string> DrainLinesAsync(
        StreamReader reader,
        Action<string>? onLine,
        CancellationToken ct)
    {
        List<string> tail = [];
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            onLine?.Invoke(line);
            tail.Add(line);
            if (tail.Count > 25)
            {
                tail.RemoveAt(0);
            }
        }

        return string.Join(Environment.NewLine, tail);
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
