using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record NvencRuntimeValidation(
    string Root,
    bool Ready,
    string ExecutablePath,
    string Version,
    string Summary);

internal sealed record NvencPreviewPlan(
    string SourcePath,
    string OutputPath,
    double StartSeconds,
    double DurationSeconds,
    double FrameRate = 0);

internal sealed record NvencPreviewResult(
    string JobRoot,
    string SourcePath,
    string OutputPath,
    double DurationSeconds,
    string Summary);

internal static class NvencRuntimeValidator
{
    private const string TrustedManifestSha256 = "0E7E8AACBB4099B558B65F3A92B2040041AEB1615A230DFD9D9165F4568483BF";
    private const string TrustedArchiveSha256 = "CE116F1145E336F66BC3196D0121D0684A28972CA0461BECFD9EBE1873A74F41";
    private const string TrustedLicenseSha256 = "A1AF95239087BB32FE522C1BA673906733158346BA2F839E598B38468B4DF351";
    private const string TrustedExecutableSha256 = "A3758A01B3B323A1026B61141C7B6B1ABD928E47F12F0A94A20B170481ECE41A";
    private const string TrustedReleaseTag = "9.40";
    private const string TrustedVersion = "NVEncC (x64) 9.40 (r4221)";

    internal static NvencRuntimeValidation Validate(string? componentRoot = null)
    {
        string root = Path.GetFullPath(componentRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Components",
            "NVEncC",
            TrustedReleaseTag));
        string executablePath = Path.Combine(root, "runtime", "NVEncC64.exe");
        try
        {
            string manifestPath = Path.Combine(root, "Lowbeam.component.json");
            string archivePath = Path.Combine(root, "NVEncC_9.40_x64.7z");
            string licensePath = Path.Combine(root, "NVEnc_license.txt");
            if (!File.Exists(manifestPath) || !File.Exists(archivePath) || !File.Exists(licensePath))
            {
                return Failed(root, executablePath, "NVEncC component files are incomplete.");
            }
            if (!HashFile(manifestPath).Equals(TrustedManifestSha256, StringComparison.OrdinalIgnoreCase) ||
                !HashFile(archivePath).Equals(TrustedArchiveSha256, StringComparison.OrdinalIgnoreCase) ||
                !HashFile(licensePath).Equals(TrustedLicenseSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "NVEncC release evidence changed.");
            }

            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            JsonElement document = manifest.RootElement;
            bool headerReady = document.GetProperty("schemaVersion").GetInt32() == 1 &&
                document.GetProperty("component").GetString() == "rigaya/NVEncC" &&
                document.GetProperty("releaseTag").GetString() == TrustedReleaseTag &&
                document.GetProperty("versionOutput").GetString() == TrustedVersion &&
                document.GetProperty("archive").GetProperty("sha256").GetString() == TrustedArchiveSha256 &&
                document.GetProperty("license").GetProperty("sha256").GetString() == TrustedLicenseSha256;
            if (!headerReady)
            {
                return Failed(root, executablePath, "NVEncC manifest metadata is invalid.");
            }

            string runtimeRoot = Path.Combine(root, "runtime");
            Dictionary<string, (long Length, string Hash)> expectedFiles = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement file in document.GetProperty("runtimeFiles").EnumerateArray())
            {
                string relativePath = file.GetProperty("path").GetString() ?? string.Empty;
                if (!IsSafeRelativePath(relativePath) || !expectedFiles.TryAdd(
                        relativePath,
                        (file.GetProperty("length").GetInt64(), file.GetProperty("sha256").GetString() ?? string.Empty)))
                {
                    return Failed(root, executablePath, "NVEncC manifest contains an unsafe or duplicate path.");
                }
            }

            string[] actualFiles = Directory.Exists(runtimeRoot)
                ? Directory.EnumerateFiles(runtimeRoot, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(runtimeRoot, path).Replace('\\', '/'))
                    .ToArray()
                : [];
            if (actualFiles.Length != expectedFiles.Count || actualFiles.Any(path => !expectedFiles.ContainsKey(path)))
            {
                return Failed(root, executablePath, "NVEncC runtime contains missing or unlisted files.");
            }

            foreach ((string relativePath, (long length, string hash)) in expectedFiles)
            {
                string path = Path.Combine(runtimeRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
                FileInfo info = new(path);
                if (!info.Exists || info.Length != length || !HashFile(path).Equals(hash, StringComparison.OrdinalIgnoreCase))
                {
                    return Failed(root, executablePath, $"NVEncC runtime verification failed for {relativePath}.");
                }
            }
            if (!expectedFiles.TryGetValue("NVEncC64.exe", out (long Length, string Hash) executable) ||
                !executable.Hash.Equals(TrustedExecutableSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "NVEncC executable is not the admitted release.");
            }

            return new(root, true, executablePath, TrustedVersion, "Pinned NVEncC enhanced-preview runtime verified.");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or
            CryptographicException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Failed(root, executablePath, $"NVEncC runtime needs repair: {exception.Message}");
        }
    }

    private static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        !Path.IsPathRooted(path) &&
        path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .All(part => part is not "." and not "..");

    private static NvencRuntimeValidation Failed(string root, string executablePath, string summary) =>
        new(root, false, executablePath, TrustedVersion, summary);

    private static string HashFile(string path)
    {
        return HashCache.Sha256(path);
    }
}

internal sealed class NvencEnhancedCopyService
{
    private const double MaximumPreviewSeconds = 60;
    private readonly string _jobsRoot;
    private readonly NvencRuntimeValidation _runtime;
    private readonly FfmpegRuntimeValidation _ffmpeg;

    internal NvencEnhancedCopyService(
        string? jobsRoot = null,
        NvencRuntimeValidation? runtime = null,
        FfmpegRuntimeValidation? ffmpeg = null)
    {
        _jobsRoot = Path.GetFullPath(jobsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "EnhancedCopies",
            "Jobs"));
        _runtime = runtime ?? NvencRuntimeValidator.Validate();
        _ffmpeg = ffmpeg ?? FfmpegRuntimeValidator.Validate();
    }

    internal static NvencPreviewPlan CreatePlan(
        string sourcePath,
        string outputPath,
        double startSeconds = 0,
        double durationSeconds = 12)
    {
        string source = Path.GetFullPath(sourcePath);
        FileInfo sourceInfo = new(source);
        if (!sourceInfo.Exists || sourceInfo.Length == 0)
        {
            throw new FileNotFoundException("The enhanced-copy source is missing or empty.", source);
        }

        string output = Path.GetFullPath(outputPath);
        if (source.Equals(output, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Enhanced copies must never overwrite the source.");
        }
        if (!Path.GetExtension(output).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The admitted enhanced-preview preset writes a new MP4 file.");
        }
        if (File.Exists(output))
        {
            throw new IOException("The enhanced-copy output already exists. Choose a new destination.");
        }
        if (!double.IsFinite(startSeconds) || startSeconds < 0 || startSeconds >= 86_400)
        {
            throw new ArgumentOutOfRangeException(nameof(startSeconds), "Preview start must be within the first 24 hours.");
        }
        if (!double.IsFinite(durationSeconds) || durationSeconds is < 1 or > MaximumPreviewSeconds ||
            startSeconds + durationSeconds >= 86_400)
        {
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "Preview duration must be between 1 and 60 seconds.");
        }

        return new(source, output, startSeconds, durationSeconds);
    }

    internal static ProcessStartInfo BuildStartInfo(
        NvencRuntimeValidation runtime,
        NvencPreviewPlan plan)
    {
        if (!runtime.Ready)
        {
            throw new InvalidOperationException(runtime.Summary);
        }
        if (File.Exists(plan.OutputPath))
        {
            throw new IOException("The enhanced-copy output already exists. Source and prior results were not changed.");
        }

        ProcessStartInfo startInfo = new()
        {
            FileName = runtime.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(runtime.ExecutablePath) ?? runtime.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        AddArguments(startInfo,
            "--avhw",
            "--codec", "h264",
            "--preset", "quality",
            "--qvbr", "19",
            "--multipass", "2pass-quarter",
            "--lookahead", "16",
            "--aq",
            "--aq-temporal",
            "--vpp-unsharp", "radius=3,weight=0.25,threshold=10",
            "--audio-copy",
            "--chapter-copy",
            "--metadata", "copy",
            "--video-metadata", "copy",
            "--avsync", "vfr",
            "--colorrange", "auto",
            "--colorprim", "auto",
            "--transfer", "auto",
            "--colormatrix", "auto");
        if (plan.FrameRate > 0)
        {
            // Frame-exact cut. --seek snaps to the next keyframe, which shortened previews and broke Compare alignment.
            long startFrame = (long)Math.Round(plan.StartSeconds * plan.FrameRate);
            long frameCount = Math.Max(1, (long)Math.Round(plan.DurationSeconds * plan.FrameRate));
            AddArguments(startInfo, "--trim", $"{startFrame}:{startFrame + frameCount - 1}");
            AddArguments(startInfo, "--input", plan.SourcePath, "--output", plan.OutputPath);
            return startInfo;
        }
        if (plan.StartSeconds > 0.000_000_1)
        {
            AddArguments(startInfo, "--seek", FormatTimestamp(plan.StartSeconds));
        }
        AddArguments(
            startInfo,
            "--seekto", FormatTimestamp(plan.StartSeconds + plan.DurationSeconds),
            "--input", plan.SourcePath,
            "--output", plan.OutputPath);
        return startInfo;
    }

    internal async Task<NvencPreviewResult> CreatePreviewAsync(
        string sourcePath,
        double startSeconds = 0,
        double durationSeconds = 12,
        CancellationToken cancellationToken = default)
    {
        if (!_runtime.Ready)
        {
            throw new InvalidOperationException(_runtime.Summary);
        }
        if (!_ffmpeg.Ready)
        {
            throw new InvalidOperationException(_ffmpeg.Summary);
        }

        Directory.CreateDirectory(_jobsRoot);
        string jobRoot = Path.Combine(_jobsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobRoot);
        string outputPath = Path.Combine(jobRoot, "enhanced-preview.mp4");
        NvencPreviewPlan plan = CreatePlan(sourcePath, outputPath, startSeconds, durationSeconds);
        plan = plan with { FrameRate = (await ProbeAsync(sourcePath, cancellationToken).ConfigureAwait(false)).FrameRate };
        using CancellationTokenSource safetyTimeout = new(TimeSpan.FromMinutes(10));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            safetyTimeout.Token);
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Enhanced preview",
            Path.GetFileName(sourcePath),
            async (ctx, jobToken) =>
            {
                using Process process = new() { StartInfo = BuildStartInfo(_runtime, plan) };
                try
                {
                    ctx.ReportProgress(10, "Encoding with NVEncC…");
                    if (!process.Start())
                    {
                        throw new InvalidOperationException("The enhanced-preview encode did not start.");
                    }
                    ctx.TrackProcess(process);
                    Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(jobToken);
                    Task<string> standardError = process.StandardError.ReadToEndAsync(jobToken);
                    await process.WaitForExitAsync(jobToken).ConfigureAwait(false);
                    string output = await standardOutput.ConfigureAwait(false);
                    string error = await standardError.ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(jobRoot, "NVEncC.stdout.txt"), output, jobToken).ConfigureAwait(false);
                    await File.WriteAllTextAsync(Path.Combine(jobRoot, "NVEncC.stderr.txt"), error, jobToken).ConfigureAwait(false);
                    if (process.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"Enhanced preview failed: {BoundMessage(string.IsNullOrWhiteSpace(error) ? output : error)}");
                    }

                    ctx.ReportProgress(95, "Verifying output…");
                    await ValidateOutputAsync(plan, jobToken).ConfigureAwait(false);
                    return new NvencPreviewResult(
                        jobRoot,
                        plan.SourcePath,
                        plan.OutputPath,
                        plan.DurationSeconds,
                        "Enhanced preview created as a new file; source, audio timing, color signaling, chapters and user metadata were checked.");
                }
                catch (OperationCanceledException)
                {
                    await StopAsync(process).ConfigureAwait(false);
                    RemoveOwnedJob(jobRoot);
                    throw;
                }
                catch
                {
                    await StopAsync(process).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    ctx.UntrackProcess(process);
                }
            },
            linked.Token,
            r => r.OutputPath).ConfigureAwait(false);
    }

    private async Task ValidateOutputAsync(NvencPreviewPlan plan, CancellationToken cancellationToken)
    {
        MediaProbe source = await ProbeAsync(plan.SourcePath, cancellationToken).ConfigureAwait(false);
        MediaProbe output = await ProbeAsync(plan.OutputPath, cancellationToken).ConfigureAwait(false);
        if (!output.HasVideo || Math.Abs(output.DurationSeconds - plan.DurationSeconds) > 0.15)
        {
            throw new InvalidDataException("Enhanced preview duration or video stream did not validate.");
        }
        if (Math.Abs(output.VideoStartSeconds) > 0.05)
        {
            throw new InvalidDataException("Enhanced preview video does not begin at the expected zero point.");
        }
        if (source.HasAudio && (!output.HasAudio || Math.Abs(output.AudioStartSeconds) > 0.05 ||
            Math.Abs(output.AudioDurationSeconds - output.DurationSeconds) > 0.15))
        {
            throw new InvalidDataException("Enhanced preview audio timing did not validate.");
        }
        foreach ((string key, string value) in source.Color)
        {
            if (!string.IsNullOrWhiteSpace(value) &&
                (!output.Color.TryGetValue(key, out string? outputValue) || !value.Equals(outputValue, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"Enhanced preview changed declared {key} color signaling.");
            }
        }
        foreach (string key in new[] { "title", "comment" })
        {
            if (source.Metadata.TryGetValue(key, out string? value) &&
                (!output.Metadata.TryGetValue(key, out string? outputValue) || value != outputValue))
            {
                throw new InvalidDataException($"Enhanced preview did not preserve {key} metadata.");
            }
        }
    }

    private async Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = _ffmpeg.FfprobePath,
            WorkingDirectory = _ffmpeg.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        AddArguments(
            startInfo,
            "-v", "error",
            "-show_entries", "format=duration,start_time:format_tags:stream=index,codec_type,start_time,duration,avg_frame_rate,color_range,color_space,color_transfer,color_primaries",
            "-of", "json",
            path);
        using Process process = new() { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Media validation did not start.");
            }
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string output = await standardOutput.ConfigureAwait(false);
            string error = await standardError.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"Media validation failed: {BoundMessage(error)}");
            }
            return MediaProbe.Parse(output);
        }
        catch
        {
            await StopAsync(process).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task StopAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // The process never started; there is no owned process tree to stop.
        }
    }

    private void RemoveOwnedJob(string jobRoot)
    {
        string relative = Path.GetRelativePath(_jobsRoot, jobRoot);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refusing to remove an enhanced-copy path outside its job root.");
        }
        if (Directory.Exists(jobRoot))
        {
            Directory.Delete(jobRoot, recursive: true);
        }
    }

    private static string FormatTimestamp(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    private static void AddArguments(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }

    private static string BoundMessage(string value)
    {
        string compact = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= 600 ? compact : compact[..600] + "…";
    }

    private sealed record MediaProbe(
        double DurationSeconds,
        bool HasVideo,
        double VideoStartSeconds,
        bool HasAudio,
        double AudioStartSeconds,
        double AudioDurationSeconds,
        IReadOnlyDictionary<string, string> Color,
        IReadOnlyDictionary<string, string> Metadata,
        double FrameRate = 0)
    {
        internal static MediaProbe Parse(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement video = root.GetProperty("streams").EnumerateArray()
                .FirstOrDefault(stream => stream.GetProperty("codec_type").GetString() == "video");
            JsonElement audio = root.GetProperty("streams").EnumerateArray()
                .FirstOrDefault(stream => stream.GetProperty("codec_type").GetString() == "audio");
            JsonElement format = root.GetProperty("format");
            Dictionary<string, string> color = new(StringComparer.OrdinalIgnoreCase);
            if (video.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "color_range", "color_space", "color_transfer", "color_primaries" })
                {
                    if (video.TryGetProperty(key, out JsonElement value))
                    {
                        color[key] = value.GetString() ?? string.Empty;
                    }
                }
            }
            Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase);
            if (format.TryGetProperty("tags", out JsonElement tags))
            {
                foreach (JsonProperty property in tags.EnumerateObject())
                {
                    metadata[property.Name] = property.Value.GetString() ?? string.Empty;
                }
            }
            return new(
                ParseNumber(format, "duration"),
                video.ValueKind == JsonValueKind.Object,
                ParseNumber(video, "start_time"),
                audio.ValueKind == JsonValueKind.Object,
                ParseNumber(audio, "start_time"),
                ParseNumber(audio, "duration"),
                color,
                metadata,
                ParseFrameRate(video));
        }

        private static double ParseFrameRate(JsonElement video)
        {
            if (video.ValueKind != JsonValueKind.Object ||
                !video.TryGetProperty("avg_frame_rate", out JsonElement value) ||
                value.GetString()?.Split('/') is not { Length: 2 } parts ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator) ||
                denominator <= 0)
            {
                return 0;
            }
            double rate = numerator / denominator;
            return rate is > 1 and < 241 ? rate : 0;
        }

        private static double ParseNumber(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(property, out JsonElement value) &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
                ? result
                : 0;
    }
}
