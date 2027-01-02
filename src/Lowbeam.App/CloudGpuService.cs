using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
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
    string? Error,
    long? OutputBytes = null,
    string? OutputSha256 = null,
    string? OutputFile = null);

internal sealed record CloudToolSpec(string Id, Dictionary<string, object>? Params = null);

internal static partial class CloudGpuService
{
    private static readonly HashSet<string> SupportedVideoTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "darkir", "propainter", "sharper", "smoother", "seedvr2_7b", "star", "flashvsr"
    };

    private static readonly HashSet<string> SupportedImageTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "kandinsky", "faithdiff"
    };

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"\b(\d{1,3})%", RegexOptions.Compiled)]
    private static partial Regex PercentRegex();

    internal static bool IsSupportedTool(string toolId) =>
        !string.IsNullOrWhiteSpace(toolId) && (SupportedVideoTools.Contains(toolId) || SupportedImageTools.Contains(toolId));

    internal static bool IsImageTool(string toolId) =>
        !string.IsNullOrWhiteSpace(toolId) && SupportedImageTools.Contains(toolId);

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

        string[] localBundled =
        [
            Path.Combine(AppContext.BaseDirectory, "tools", "rclone", "rclone.exe"),
            Path.Combine(LowbeamPaths.RepoRoot, "tools", "rclone", "rclone.exe"),
            Path.Combine(LowbeamPaths.AppDataRoot, "Components", "rclone", "rclone.exe")
        ];
        foreach (string c in localBundled)
        {
            if (File.Exists(c)) return c;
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
        if (File.Exists(direct)) return direct;
        if (maxDepth <= 0) return null;
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(root))
            {
                string? nested = FindFileTopLevels(sub, fileName, maxDepth - 1);
                if (nested is not null) return nested;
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
            return new CloudGpuHealth(false, string.Empty, "rclone.exe not found. Click 'Setup Google Drive (rclone)…' after installing rclone.");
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
                $"rclone ready, but Google Drive remote '{expected}' is not signed in yet. Click 'Setup Google Drive (rclone)…' above.");
        }

        return new CloudGpuHealth(
            true,
            rclonePath,
            $"Ready — rclone remote '{expected}{normalized.RemoteFolder}' detected (parallel non-blocking Cloud GPU, 0 MB idle RAM).");
    }

    internal static string? ParseColabNotebookUrlFromLsJson(string lsJson)
    {
        if (string.IsNullOrWhiteSpace(lsJson)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(lsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                JsonElement first = doc.RootElement[0];
                if (first.TryGetProperty("ID", out JsonElement idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    string? id = idProp.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        return $"https://colab.research.google.com/drive/{id.Trim()}";
                    }
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    internal static async Task<string?> EnsureRemoteFoldersAsync(CloudGpuSettings settings, CancellationToken ct = default)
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

        // Best-effort sync of the latest worker notebook into Drive root and auto-discover its Colab URL
        string remoteNotebook = $"{baseRemote}/lowbeam_cloud_worker.ipynb";
        string localNotebook = Path.Combine(LowbeamPaths.RepoRoot, "colab", "lowbeam_cloud_worker.ipynb");
        if (File.Exists(localNotebook))
        {
            try
            {
                _ = await RunSimpleProcessAsync(rclonePath, ["copyto", localNotebook, remoteNotebook], ct).ConfigureAwait(false);
            }
            catch { }
        }

        try
        {
            (int lsCode, string lsOut, _) = await RunSimpleProcessAsync(rclonePath, ["lsjson", remoteNotebook], ct).ConfigureAwait(false);
            if (lsCode == 0)
            {
                return ParseColabNotebookUrlFromLsJson(lsOut);
            }
        }
        catch { }

        return null;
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

    /// <summary>Builds a single-tool Cloud GPU job manifest (video or image). Never writes any API keys or HF tokens.</summary>
    internal static string BuildJobManifestJson(
        string jobId,
        string toolId,
        string sourceFileName,
        bool hasMask,
        double durationSeconds,
        Dictionary<string, object>? toolParams = null)
    {
        if (!IsSupportedTool(toolId))
        {
            throw new ArgumentException($"Unsupported Cloud GPU tool ID: '{toolId}'.", nameof(toolId));
        }

        bool isImage = IsImageTool(toolId);
        string inputFile = isImage ? "input.png" : "input.mp4";
        string outputFile = isImage ? "output.png" : "output.mp4";

        Dictionary<string, object> p = toolParams is not null
            ? new Dictionary<string, object>(toolParams)
            : new Dictionary<string, object>();
        if (!isImage)
        {
            p.TryAdd("scale", 2);
            p.TryAdd("rife_multiplier", 2);
        }

        var manifest = new
        {
            schema_version = 2,
            job_id = jobId,
            media_type = isImage ? "image" : "video",
            tool = toolId.ToLowerInvariant(),
            tools = new[] { new { id = toolId.ToLowerInvariant(), @params = p } },
            created_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            input_file = inputFile,
            output_file = outputFile,
            mask_file = hasMask ? "mask.png" : null,
            source_name = sourceFileName,
            duration_seconds = Math.Round(durationSeconds, 3),
            @params = p
        };

        return JsonSerializer.Serialize(manifest, ManifestJsonOptions);
    }

    /// <summary>Builds a single-roundtrip batched Cloud GPU manifest for multi-tool tandem video pipelines.</summary>
    internal static string BuildBatchedJobManifestJson(
        string jobId,
        IReadOnlyList<CloudToolSpec> tools,
        string sourceFileName,
        bool hasMask,
        double durationSeconds)
    {
        if (tools.Count == 0)
        {
            throw new ArgumentException("At least one Cloud GPU tool is required.", nameof(tools));
        }
        foreach (CloudToolSpec t in tools)
        {
            if (!IsSupportedTool(t.Id))
            {
                throw new ArgumentException($"Unsupported Cloud GPU tool ID: '{t.Id}'.", nameof(tools));
            }
        }

        bool isImage = IsImageTool(tools[0].Id);
        string inputFile = isImage ? "input.png" : "input.mp4";
        string outputFile = isImage ? "output.png" : "output.mp4";
        var toolArray = tools.Select(t => new
        {
            id = t.Id.ToLowerInvariant(),
            @params = t.Params ?? new Dictionary<string, object> { ["scale"] = 2, ["rife_multiplier"] = 2 }
        }).ToArray();

        var manifest = new
        {
            schema_version = 2,
            job_id = jobId,
            media_type = isImage ? "image" : "video",
            tool = tools[0].Id.ToLowerInvariant(),
            tools = toolArray,
            created_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            input_file = inputFile,
            output_file = outputFile,
            mask_file = hasMask ? "mask.png" : null,
            source_name = sourceFileName,
            duration_seconds = Math.Round(durationSeconds, 3),
            @params = toolArray[0].@params
        };
        return JsonSerializer.Serialize(manifest, ManifestJsonOptions);
    }

    internal static Task<string> RunCloudVideoJobAsync(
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
        => RunCloudBatchedVideoJobAsync(
            [new CloudToolSpec(toolId)],
            jobLabel,
            sourceMediaPath,
            startSeconds,
            durationSeconds,
            outputPath,
            maskPath,
            ffmpeg,
            statusCallback,
            cancellationToken);

    internal static async Task<string> RunCloudBatchedVideoJobAsync(
        IReadOnlyList<CloudToolSpec> tools,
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
        if (!File.Exists(sourceMediaPath)) throw new FileNotFoundException("The original video is missing.", sourceMediaPath);
        if (!ffmpeg.Ready) throw new InvalidOperationException(ffmpeg.Summary);
        if (maskPath is not null && !File.Exists(maskPath)) throw new FileNotFoundException("The mask image is missing.", maskPath);

        CloudGpuSettings settings = CloudGpuSettingsStore.Load().Normalize();
        CloudGpuHealth health = await InspectAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!health.Ready) throw new InvalidOperationException(health.Summary);

        string primaryId = tools[0].Id.ToLowerInvariant();
        string jobId = $"{primaryId}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32];

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(settings.TimeoutMinutes));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        // Non-blocking Cloud GPU slot: NEVER blocks local RTX 4070 SUPER!
        return await GpuJobCoordinator.Shared.EnqueueCloudAsync(
            $"{jobLabel} (Cloud GPU)",
            Path.GetFileName(sourceMediaPath),
            async (ctx, ct) =>
            {
                string workDir = Path.Combine(LowbeamPaths.AppDataRoot, "Jobs", $"cloud-{primaryId}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(workDir);
                string localInput = Path.Combine(workDir, "input.mp4");
                try
                {
                    ctx.ReportProgress(5, "Preparing clip for cloud upload…");
                    statusCallback?.Invoke("Preparing clip for cloud upload…");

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
                        ctx, null, ct).ConfigureAwait(false);

                    if (!File.Exists(localInput) || new FileInfo(localInput).Length < 1024)
                    {
                        throw new InvalidDataException("Could not extract video clip for Cloud GPU upload.");
                    }

                    double actualDuration = await ProbeDurationAsync(ffmpeg.FfprobePath, localInput, ct).ConfigureAwait(false);
                    string manifestJson = tools.Count == 1
                        ? BuildJobManifestJson(jobId, tools[0].Id, Path.GetFileName(sourceMediaPath), maskPath is not null, actualDuration > 0 ? actualDuration : durationSeconds, tools[0].Params)
                        : BuildBatchedJobManifestJson(jobId, tools, Path.GetFileName(sourceMediaPath), maskPath is not null, actualDuration > 0 ? actualDuration : durationSeconds);

                    return await ExecuteAtomicCloudRoundtripAsync(
                        settings, health.RclonePath, jobId, workDir,
                        localInputPath: localInput, remoteInputFileName: "input.mp4",
                        localMaskPath: maskPath,
                        manifestJson: manifestJson,
                        defaultOutputFileName: "output.mp4",
                        finalDesiredOutputPath: outputPath,
                        minValidBytes: 20_000,
                        ctx, statusCallback, ct, timeout.Token, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    TryDeleteFolder(workDir);
                }
            },
            linked.Token,
            r => r).ConfigureAwait(false);
    }

    internal static async Task<string> RunCloudImageJobAsync(
        string toolId,
        string jobLabel,
        string sourceImagePath,
        string outputPath,
        Dictionary<string, object>? toolParams,
        Action<string>? statusCallback,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(sourceImagePath)) throw new FileNotFoundException("The photo file is missing.", sourceImagePath);
        if (!IsImageTool(toolId)) throw new ArgumentException($"Tool '{toolId}' is not a Cloud photo tool.", nameof(toolId));

        CloudGpuSettings settings = CloudGpuSettingsStore.Load().Normalize();
        CloudGpuHealth health = await InspectAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!health.Ready) throw new InvalidOperationException(health.Summary);

        string jobId = $"{toolId.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32];
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(settings.TimeoutMinutes));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        return await GpuJobCoordinator.Shared.EnqueueCloudAsync(
            $"{jobLabel} (Cloud GPU)",
            Path.GetFileName(sourceImagePath),
            async (ctx, ct) =>
            {
                string workDir = Path.Combine(LowbeamPaths.AppDataRoot, "Jobs", $"cloud-{toolId}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(workDir);
                string localInput = Path.Combine(workDir, "input.png");
                try
                {
                    File.Copy(sourceImagePath, localInput, overwrite: true);
                    string manifestJson = BuildJobManifestJson(jobId, toolId, Path.GetFileName(sourceImagePath), hasMask: false, durationSeconds: 0, toolParams: toolParams);
                    return await ExecuteAtomicCloudRoundtripAsync(
                        settings, health.RclonePath, jobId, workDir,
                        localInputPath: localInput, remoteInputFileName: "input.png",
                        localMaskPath: null,
                        manifestJson: manifestJson,
                        defaultOutputFileName: "output.png",
                        finalDesiredOutputPath: outputPath,
                        minValidBytes: 1024,
                        ctx, statusCallback, ct, timeout.Token, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    TryDeleteFolder(workDir);
                }
            },
            linked.Token,
            r => r).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes the atomic two-phase Cloud GPU protocol:
    /// 1. Inbox: upload input.* (and optional mask.png) FIRST via rclone copyto; upload job.json LAST as atomic trigger.
    /// 2. Poll: wait strictly for status/{jobId}.json with state == "done" (never racing partial outbox writes).
    /// 3. Outbox: download to local .part, verify OutputBytes + OutputSha256 when provided, and File.Move atomically.
    /// </summary>
    private static async Task<string> ExecuteAtomicCloudRoundtripAsync(
        CloudGpuSettings settings,
        string rclonePath,
        string jobId,
        string workDir,
        string localInputPath,
        string remoteInputFileName,
        string? localMaskPath,
        string manifestJson,
        string defaultOutputFileName,
        string finalDesiredOutputPath,
        long minValidBytes,
        GpuJobContext ctx,
        Action<string>? statusCallback,
        CancellationToken ct,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        string baseRemote = $"{settings.RcloneRemote}:{settings.RemoteFolder}";
        string remoteInboxJob = $"{baseRemote}/inbox/{jobId}";
        string remoteStatusFile = $"{baseRemote}/status/{jobId}.json";
        string localManifest = Path.Combine(workDir, "job.json");
        string localPartOut = Path.Combine(workDir, "output.part");

        void UpdateUi(double pct, string detail)
        {
            ctx.ReportProgress(pct, detail);
            statusCallback?.Invoke(detail);
        }

        try
        {
            // Step 1A: Upload input media FIRST so Colab never reads a half-uploaded file
            UpdateUi(10, "Uploading media to Google Drive (rclone)…");
            await RunTrackedProcessAsync(
                rclonePath,
                ["copyto", localInputPath, $"{remoteInboxJob}/{remoteInputFileName}", "--stats", "1s", "--stats-one-line", "-v"],
                ctx,
                line => { if (TryParseRcloneProgress(line, out double pct)) UpdateUi(10 + (pct * 0.14), $"Uploading media ({pct:0}%)…"); },
                ct).ConfigureAwait(false);

            // Step 1B: Upload optional mask.png BEFORE job.json
            if (!string.IsNullOrWhiteSpace(localMaskPath) && File.Exists(localMaskPath))
            {
                await RunTrackedProcessAsync(
                    rclonePath,
                    ["copyto", localMaskPath, $"{remoteInboxJob}/mask.png"],
                    ctx, null, ct).ConfigureAwait(false);
            }

            // Step 1C: Upload job.json LAST (atomic inbox trigger)
            await File.WriteAllTextAsync(localManifest, manifestJson, ct).ConfigureAwait(false);
            await RunTrackedProcessAsync(
                rclonePath,
                ["copyto", localManifest, $"{remoteInboxJob}/job.json"],
                ctx, null, ct).ConfigureAwait(false);

            // Step 2: Poll strictly until status/{jobId}.json reports state == "done"
            UpdateUi(26, "Waiting for Colab GPU worker (local RTX stays 100% free)…");
            DateTime waitStartedUtc = DateTime.UtcNow;
            bool autoOpenedWorker = false;
            bool sawAnyRemoteStatus = false;
            CloudGpuStatusPayload? donePayload = null;
            while (donePayload is null)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromSeconds(settings.PollIntervalSeconds), ct).ConfigureAwait(false);

                (int catCode, string catOut, _) = await RunSimpleProcessAsync(
                    rclonePath, ["cat", remoteStatusFile], ct).ConfigureAwait(false);

                if (catCode == 0 && !string.IsNullOrWhiteSpace(catOut))
                {
                    CloudGpuStatusPayload? payload = TryParseStatusPayload(catOut);
                    if (payload is not null)
                    {
                        sawAnyRemoteStatus = true;
                        string state = (payload.State ?? string.Empty).Trim().ToLowerInvariant();
                        if (state == "done")
                        {
                            donePayload = payload;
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
                            double mappedPct = 28 + (remotePct * 0.58);
                            string gpuLabel = string.IsNullOrWhiteSpace(payload.Gpu) ? "Colab" : payload.Gpu;
                            string detail = string.IsNullOrWhiteSpace(payload.Detail) ? "Processing…" : payload.Detail;
                            UpdateUi(mappedPct, $"Cloud GPU ({gpuLabel}): {detail}");
                        }
                        continue;
                    }
                }

                if (!sawAnyRemoteStatus && !autoOpenedWorker && (DateTime.UtcNow - waitStartedUtc).TotalSeconds >= 12.0)
                {
                    autoOpenedWorker = true;
                    string targetUrl = Uri.TryCreate(settings.NotebookUrl, UriKind.Absolute, out Uri? nbUri) &&
                        (nbUri.Scheme == Uri.UriSchemeHttps || nbUri.Scheme == Uri.UriSchemeHttp)
                        ? nbUri.AbsoluteUri
                        : "https://colab.research.google.com/";
                    try
                    {
                        Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
                    }
                    catch { }
                    UpdateUi(27, "Opened your Colab GPU worker — press Ctrl+F9 (Run all) once; Lowbeam handles the rest.");
                }
            }

            // Step 3: Download to local .part and verify byte size + SHA-256 integrity
            string remoteOutName = string.IsNullOrWhiteSpace(donePayload.OutputFile) ? defaultOutputFileName : donePayload.OutputFile!;
            string remoteOutboxFile = $"{baseRemote}/outbox/{jobId}/{remoteOutName}";
            UpdateUi(88, "Downloading finished output via rclone…");
            await RunTrackedProcessAsync(
                rclonePath,
                ["copyto", remoteOutboxFile, localPartOut, "--stats", "1s", "--stats-one-line", "-v"],
                ctx,
                line => { if (TryParseRcloneProgress(line, out double pct)) UpdateUi(88 + (pct * 0.08), $"Downloading result ({pct:0}%)…"); },
                ct).ConfigureAwait(false);

            VerifyDownloadedOutput(localPartOut, minValidBytes, donePayload.OutputBytes, donePayload.OutputSha256);

            string finalPath = EnsureUniqueNonOverwritingPath(finalDesiredOutputPath);
            string? outDir = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            File.Move(localPartOut, finalPath, overwrite: false);
            UpdateUi(100, "Done (0 MB local VRAM used)");

            await CleanupRemoteJobBestEffortAsync(rclonePath, baseRemote, jobId).ConfigureAwait(false);
            return finalPath;
        }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            await SendCancelFlagBestEffortAsync(rclonePath, remoteInboxJob, workDir).ConfigureAwait(false);
            throw new TimeoutException($"Cloud GPU job exceeded {settings.TimeoutMinutes} minutes and was stopped.");
        }
        catch (OperationCanceledException)
        {
            await SendCancelFlagBestEffortAsync(rclonePath, remoteInboxJob, workDir).ConfigureAwait(false);
            throw;
        }
    }

    internal static void VerifyDownloadedOutput(string localPath, long minBytes, long? expectedBytes, string? expectedSha256)
    {
        if (!File.Exists(localPath))
        {
            throw new InvalidDataException("Cloud GPU did not return a file.");
        }
        long actualBytes = new FileInfo(localPath).Length;
        if (actualBytes < minBytes)
        {
            throw new InvalidDataException($"Cloud GPU returned an incomplete file ({actualBytes} bytes).");
        }
        if (expectedBytes is > 0 && actualBytes != expectedBytes.Value)
        {
            throw new InvalidDataException($"Cloud GPU download size mismatch (expected {expectedBytes.Value} bytes, got {actualBytes}).");
        }
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            using FileStream fs = File.OpenRead(localPath);
            string actualHash = Convert.ToHexString(SHA256.HashData(fs));
            if (!actualHash.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Cloud GPU download SHA-256 verification failed (corrupted transfer).");
            }
        }
    }

    internal static CloudGpuStatusPayload? TryParseStatusPayload(string json)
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
        if (!File.Exists(desiredPath)) return desiredPath;
        string dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        for (int n = 2; ; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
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
        catch { }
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
        catch { }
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
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);

        using Process proc = new() { StartInfo = psi };
        if (!proc.Start()) return (-1, string.Empty, $"Failed to start {Path.GetFileName(file)}.");
        GpuJobCoordinator.Shared.RegisterProcess(proc.Id);
        using CancellationTokenRegistration cancelReg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        try
        {
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        finally
        {
            GpuJobCoordinator.Shared.UnregisterProcess(proc.Id);
        }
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
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);

        using Process proc = new() { StartInfo = psi };
        if (!proc.Start()) throw new InvalidOperationException($"Failed to start {Path.GetFileName(file)}.");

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

    private static async Task<string> DrainLinesAsync(StreamReader reader, Action<string>? onLine, CancellationToken ct)
    {
        List<string> tail = [];
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            onLine?.Invoke(line);
            tail.Add(line);
            if (tail.Count > 25) tail.RemoveAt(0);
        }
        return string.Join(Environment.NewLine, tail);
    }

    private static void TryDeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
