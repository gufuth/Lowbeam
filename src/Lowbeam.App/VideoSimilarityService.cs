using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record VideoSimilarityRuntimeValidation(
    string Root,
    bool Ready,
    string ExecutablePath,
    string Version,
    string Summary);

internal sealed record VideoSimilarityScanRequest(
    IReadOnlyList<string> IncludedDirectories,
    bool IncludeSubdirectories = true,
    int SimilarityPercent = 96);

internal sealed record VideoSimilarityItem(
    Guid GroupId,
    string Path,
    long SizeBytes,
    double SimilarityPercent,
    string Duration,
    string FrameSize,
    string VideoFormat,
    string AudioFormat,
    string Flags,
    string PartialClipOffset)
{
    public string DisplayName => System.IO.Path.GetFileName(Path);

    public string FolderPath => System.IO.Path.GetDirectoryName(Path) ?? Path;

    public string ReviewSummary
    {
        get
        {
            string size = SizeBytes switch
            {
                >= 1_073_741_824 => $"{SizeBytes / 1_073_741_824d:0.##} GB",
                >= 1_048_576 => $"{SizeBytes / 1_048_576d:0.##} MB",
                >= 1_024 => $"{SizeBytes / 1_024d:0.##} KB",
                _ => $"{SizeBytes:N0} B"
            };
            return $"{SimilarityPercent:0.##}% match  ·  {Duration}  ·  {FrameSize}  ·  {VideoFormat}/{AudioFormat}  ·  {size}";
        }
    }
}

internal sealed record VideoSimilarityGroup(
    Guid Id,
    IReadOnlyList<VideoSimilarityItem> Items);

internal sealed record VideoSimilarityGroupDisplay(
    int Number,
    VideoSimilarityGroup Group)
{
    public string Title => $"GROUP {Number:00}";
    public string Summary => Group.Items.Count == 1 ? "1 file" : $"{Group.Items.Count:N0} files";
}

internal sealed record VideoSimilarityScanResult(
    string JobRoot,
    string DatabaseRoot,
    string ResultsPath,
    IReadOnlyList<VideoSimilarityGroup> Groups,
    string Summary);

internal static class VideoSimilarityRuntimeValidator
{
    private const string TrustedManifestSha256 = "90DD9AEB608C8410413C415A655F094C21670055975B79535BF6358B1A070B3E";
    private const string TrustedArchiveSha256 = "8ACF6FDE3B357F69B379B7A92398BD1A2655260DFFB5DB116A776EBBD0DCF022";
    private const string TrustedLicenseSha256 = "8D56B405468AAD11F87AB5763F901E276E08D9646FF5C8481B1762B6B789E9ED";
    private const string TrustedExecutableSha256 = "A63E74B509175FD1ED58C3CA2B5F4A489DA10E5586E441C3C18441AF9ED8A8A9";
    private const string TrustedReleaseTag = "v4.1.1";
    private const string TrustedVersion = "4.1.1+21ec967e2e108bb9a2f09f937be000fb1e2c3615";

    internal static VideoSimilarityRuntimeValidation Validate(string? componentRoot = null)
    {
        string root = Path.GetFullPath(componentRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Components",
            "VideoDuplicateFinder",
            "v4.1.1-cli-win-x64"));
        string executablePath = Path.Combine(root, "runtime", "vdf-cli.exe");
        try
        {
            string manifestPath = Path.Combine(root, "Lowbeam.component.json");
            string archivePath = Path.Combine(root, "CLI-win-x64.zip");
            string licensePath = Path.Combine(root, "LICENSE");
            if (!File.Exists(manifestPath) || !File.Exists(archivePath) || !File.Exists(licensePath))
            {
                return Failed(root, executablePath, "Video similarity component files are incomplete.");
            }
            if (!HashFile(manifestPath).Equals(TrustedManifestSha256, StringComparison.OrdinalIgnoreCase) ||
                !HashFile(archivePath).Equals(TrustedArchiveSha256, StringComparison.OrdinalIgnoreCase) ||
                !HashFile(licensePath).Equals(TrustedLicenseSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "Video similarity release evidence changed.");
            }

            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            JsonElement document = manifest.RootElement;
            bool headerReady = document.GetProperty("schemaVersion").GetInt32() == 1 &&
                document.GetProperty("component").GetString() == "0x90d/videoduplicatefinder-cli" &&
                document.GetProperty("releaseTag").GetString() == TrustedReleaseTag &&
                document.GetProperty("versionOutput").GetString() == TrustedVersion &&
                document.GetProperty("archive").GetProperty("sha256").GetString() == TrustedArchiveSha256 &&
                document.GetProperty("license").GetProperty("sha256").GetString() == TrustedLicenseSha256 &&
                document.GetProperty("license").GetProperty("spdx").GetString() == "AGPL-3.0";
            if (!headerReady)
            {
                return Failed(root, executablePath, "Video similarity manifest metadata is invalid.");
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
                    return Failed(root, executablePath, "Video similarity manifest contains an unsafe or duplicate path.");
                }
            }

            string[] actualFiles = Directory.Exists(runtimeRoot)
                ? Directory.EnumerateFiles(runtimeRoot, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(runtimeRoot, path))
                    .Where(path => !path.Equals("log.txt", StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : [];
            if (actualFiles.Length != expectedFiles.Count || actualFiles.Any(path => !expectedFiles.ContainsKey(path)))
            {
                return Failed(root, executablePath, "Video similarity runtime contains missing or unlisted files.");
            }

            foreach ((string relativePath, (long length, string hash)) in expectedFiles)
            {
                string path = Path.Combine(runtimeRoot, relativePath);
                FileInfo info = new(path);
                if (!info.Exists || info.Length != length || !HashFile(path).Equals(hash, StringComparison.OrdinalIgnoreCase))
                {
                    return Failed(root, executablePath, $"Video similarity runtime verification failed for {relativePath}.");
                }
            }
            if (!expectedFiles.TryGetValue("vdf-cli.exe", out (long Length, string Hash) executable) ||
                !executable.Hash.Equals(TrustedExecutableSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "Video similarity executable is not the admitted release.");
            }

            return new(root, true, executablePath, TrustedVersion, "Pinned review-only video similarity runtime verified.");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or
            CryptographicException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Failed(root, executablePath, $"Video similarity runtime needs repair: {exception.Message}");
        }
    }

    private static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        !Path.IsPathRooted(path) &&
        path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .All(part => part is not "." and not "..");

    private static VideoSimilarityRuntimeValidation Failed(string root, string executablePath, string summary) =>
        new(root, false, executablePath, TrustedVersion, summary);

    private static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

internal sealed class VideoSimilarityService
{
    private const long MaxResultBytes = 64L * 1024 * 1024;
    private static readonly SemaphoreSlim ScanGate = new(1, 1);
    private readonly string _jobsRoot;
    private readonly VideoSimilarityRuntimeValidation _runtime;
    private readonly FfmpegRuntimeValidation _ffmpeg;

    internal VideoSimilarityService(
        string? jobsRoot = null,
        VideoSimilarityRuntimeValidation? runtime = null,
        FfmpegRuntimeValidation? ffmpeg = null)
    {
        _jobsRoot = Path.GetFullPath(jobsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Similarity",
            "Jobs"));
        _runtime = runtime ?? VideoSimilarityRuntimeValidator.Validate();
        _ffmpeg = ffmpeg ?? FfmpegRuntimeValidator.Validate();
    }

    internal ProcessStartInfo BuildStartInfo(
        VideoSimilarityScanRequest request,
        string jobRoot)
    {
        if (!_runtime.Ready)
        {
            throw new InvalidOperationException(_runtime.Summary);
        }
        if (!_ffmpeg.Ready)
        {
            throw new InvalidOperationException(_ffmpeg.Summary);
        }

        IReadOnlyList<string> includeRoots = ValidateRequest(request);
        string canonicalJobRoot = Path.GetFullPath(jobRoot);
        string databaseRoot = Path.Combine(canonicalJobRoot, "database");
        string resultsPath = Path.Combine(canonicalJobRoot, "results.json");
        ProcessStartInfo startInfo = new()
        {
            FileName = _runtime.ExecutablePath,
            WorkingDirectory = canonicalJobRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("scan-and-compare");
        foreach (string includeRoot in includeRoots)
        {
            startInfo.ArgumentList.Add("--include");
            startInfo.ArgumentList.Add(includeRoot);
        }
        if (!request.IncludeSubdirectories)
        {
            startInfo.ArgumentList.Add("--no-subdirs");
        }
        startInfo.ArgumentList.Add("--parallelism");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("--matching-parallelism");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("--percent");
        startInfo.ArgumentList.Add(request.SimilarityPercent.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--db");
        startInfo.ArgumentList.Add(databaseRoot);
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add(resultsPath);
        string currentPath = startInfo.Environment.TryGetValue("PATH", out string? inheritedPath)
            ? inheritedPath ?? string.Empty
            : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        startInfo.Environment["PATH"] = _ffmpeg.Root + Path.PathSeparator + currentPath;
        return startInfo;
    }

    internal async Task<VideoSimilarityScanResult> ScanAsync(
        VideoSimilarityScanRequest request,
        CancellationToken cancellationToken = default)
    {
        await ScanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ScanExclusiveAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ScanGate.Release();
        }
    }

    private async Task<VideoSimilarityScanResult> ScanExclusiveAsync(
        VideoSimilarityScanRequest request,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> includeRoots = ValidateRequest(request);
        Directory.CreateDirectory(_jobsRoot);
        string jobRoot = Path.Combine(_jobsRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobRoot);
        string databaseRoot = Path.Combine(jobRoot, "database");
        Directory.CreateDirectory(databaseRoot);
        string resultsPath = Path.Combine(jobRoot, "results.json");
        CaptureMutableLog(jobRoot, "vdf.previous.log.txt");
        using CancellationTokenSource safetyTimeout = new(TimeSpan.FromHours(8));
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            safetyTimeout.Token);
        using Process process = new() { StartInfo = BuildStartInfo(request, jobRoot) };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The review-only similarity scan did not start.");
            }
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(linked.Token);
            Task<string> standardError = process.StandardError.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            string output = await standardOutput.ConfigureAwait(false);
            string error = await standardError.ConfigureAwait(false);
            CaptureMutableLog(jobRoot, "vdf.log.txt");
            if (process.ExitCode != 0)
            {
                string detail = BoundMessage(string.IsNullOrWhiteSpace(error) ? output : error);
                throw new InvalidOperationException($"Similarity scan failed: {detail}");
            }

            IReadOnlyList<VideoSimilarityGroup> groups = ParseResults(resultsPath, includeRoots);
            int itemCount = groups.Sum(group => group.Items.Count);
            return new(
                jobRoot,
                databaseRoot,
                resultsPath,
                groups,
                groups.Count == 0
                    ? "No similar-video groups were found. Nothing was changed."
                    : $"Found {groups.Count:N0} review group(s) containing {itemCount:N0} files. Nothing was deleted or moved.");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            CaptureMutableLog(jobRoot, "vdf.log.txt");
            RemoveOwnedJob(jobRoot);
            throw;
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5_000);
            }
            CaptureMutableLog(jobRoot, "vdf.log.txt");
            throw;
        }
    }

    internal static IReadOnlyList<VideoSimilarityGroup> ParseResults(
        string resultsPath,
        IReadOnlyList<string> includedDirectories)
    {
        FileInfo resultFile = new(Path.GetFullPath(resultsPath));
        if (!resultFile.Exists || resultFile.Length == 0 || resultFile.Length > MaxResultBytes)
        {
            throw new InvalidDataException("Similarity results are missing, empty, or too large to review safely.");
        }
        string[] roots = includedDirectories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(resultFile.FullName));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Similarity results are not a JSON group list.");
        }

        List<VideoSimilarityGroup> groups = [];
        foreach (JsonElement groupElement in document.RootElement.EnumerateArray())
        {
            if (groups.Count >= 10_000)
            {
                throw new InvalidDataException("Similarity results contain too many groups for a bounded review.");
            }
            Guid groupId = groupElement.GetProperty("GroupId").GetGuid();
            List<VideoSimilarityItem> items = [];
            foreach (JsonElement item in groupElement.GetProperty("Items").EnumerateArray())
            {
                if (items.Count >= 10_000)
                {
                    throw new InvalidDataException("A similarity group contains too many files for a bounded review.");
                }
                string path = Path.GetFullPath(item.GetProperty("Path").GetString() ?? string.Empty);
                if (!roots.Any(root => IsInside(root, path)))
                {
                    throw new InvalidDataException("Similarity results referenced a file outside the selected scan folders.");
                }
                items.Add(new(
                    groupId,
                    path,
                    item.GetProperty("SizeLong").GetInt64(),
                    item.GetProperty("Similarity").GetDouble(),
                    item.GetProperty("Duration").GetString() ?? string.Empty,
                    item.GetProperty("FrameSize").GetString() ?? string.Empty,
                    item.GetProperty("Format").GetString() ?? string.Empty,
                    item.GetProperty("AudioFormat").GetString() ?? string.Empty,
                    item.GetProperty("Flags").GetString() ?? string.Empty,
                    item.GetProperty("PartialClipOffset").GetString() ?? string.Empty));
            }
            if (items.Count >= 2)
            {
                groups.Add(new(groupId, items));
            }
        }
        return groups;
    }

    private static IReadOnlyList<string> ValidateRequest(VideoSimilarityScanRequest request)
    {
        if (request.IncludedDirectories.Count is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Choose between one and sixteen scan folders.");
        }
        if (request.SimilarityPercent is < 50 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Similarity must be between 50 and 100 percent.");
        }
        string[] roots = request.IncludedDirectories
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (roots.Any(root => !Directory.Exists(root)))
        {
            throw new DirectoryNotFoundException("One or more selected similarity scan folders no longer exist.");
        }
        return roots;
    }

    private static bool IsInside(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private void RemoveOwnedJob(string jobRoot)
    {
        string relative = Path.GetRelativePath(_jobsRoot, jobRoot);
        if (!Path.IsPathRooted(relative) && relative.Length == 32 && !relative.Contains(Path.DirectorySeparatorChar))
        {
            Directory.Delete(jobRoot, recursive: true);
        }
    }

    private void CaptureMutableLog(string jobRoot, string destinationName)
    {
        string runtimeLog = Path.Combine(_runtime.Root, "runtime", "log.txt");
        if (File.Exists(runtimeLog))
        {
            File.Move(runtimeLog, Path.Combine(jobRoot, destinationName), overwrite: true);
        }
    }

    private static string BoundMessage(string message)
    {
        string value = message.Trim();
        return value.Length <= 4_000 ? value : value[..4_000] + "…";
    }
}
