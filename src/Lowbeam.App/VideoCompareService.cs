using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record VideoCompareRuntimeValidation(
    string Root,
    bool Ready,
    string ExecutablePath,
    string Version,
    string Summary);

internal sealed record VideoCompareLaunchPlan(
    string SourcePath,
    string ResultPath,
    double TimeShiftSeconds);

internal static class VideoCompareRuntimeValidator
{
    private const string TrustedManifestSha256 = "B608107C7ECF743C4305B4217F3C7FE113EF84422D2EF727F559B9DF4C75420A";
    private const string TrustedArchiveSha256 = "3D757F9DB6D367F92A330F325D476F0284BDEA709A8A700BBC2487861CE65C50";
    private const string TrustedSbomSha256 = "D59BB040B3909103E9E19D1ECD6B46860FCA574ACC577043F255EB473CDEFAF5";
    private const string TrustedExecutableSha256 = "AB71BD04D83F9E9903195C0C5C797F86B4E26E0A9A5EDC1E22A2AB5AB5DF26A2";
    private const string TrustedReleaseTag = "20261004";
    private const string TrustedVersion = "video-compare 20261004-osaka";

    internal static VideoCompareRuntimeValidation Validate(string? componentRoot = null)
    {
        string root = Path.GetFullPath(componentRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Components",
            "VideoCompare",
            TrustedReleaseTag));
        string executablePath = Path.Combine(root, "runtime", "video-compare.exe");
        try
        {
            string manifestPath = Path.Combine(root, "Lowbeam.component.json");
            string archivePath = Path.Combine(root, "video-compare-20261004-win10-x86_64.zip");
            string sbomPath = Path.Combine(root, "sbom.spdx.json");
            if (!File.Exists(manifestPath) || !File.Exists(archivePath) || !File.Exists(sbomPath))
            {
                return Failed(root, executablePath, "Video comparison component files are incomplete.");
            }
            if (!HashFile(manifestPath).Equals(TrustedManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "Video comparison manifest does not match the admitted release.");
            }
            if (!HashFile(archivePath).Equals(TrustedArchiveSha256, StringComparison.OrdinalIgnoreCase) ||
                !HashFile(sbomPath).Equals(TrustedSbomSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "Video comparison release evidence changed.");
            }

            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            JsonElement document = manifest.RootElement;
            bool headerReady = document.GetProperty("schemaVersion").GetInt32() == 1 &&
                document.GetProperty("component").GetString() == "pixop/video-compare" &&
                document.GetProperty("releaseTag").GetString() == TrustedReleaseTag &&
                document.GetProperty("versionOutput").GetString() == TrustedVersion &&
                document.GetProperty("archive").GetProperty("sha256").GetString() == TrustedArchiveSha256 &&
                document.GetProperty("sbom").GetProperty("sha256").GetString() == TrustedSbomSha256;
            if (!headerReady)
            {
                return Failed(root, executablePath, "Video comparison manifest metadata is invalid.");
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
                    return Failed(root, executablePath, "Video comparison manifest contains an unsafe or duplicate path.");
                }
            }

            string[] actualFiles = Directory.Exists(runtimeRoot)
                ? Directory.EnumerateFiles(runtimeRoot, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(runtimeRoot, path))
                    .ToArray()
                : [];
            if (actualFiles.Length != expectedFiles.Count || actualFiles.Any(path => !expectedFiles.ContainsKey(path)))
            {
                return Failed(root, executablePath, "Video comparison runtime contains missing or unlisted files.");
            }

            foreach ((string relativePath, (long length, string hash)) in expectedFiles)
            {
                string path = Path.Combine(runtimeRoot, relativePath);
                FileInfo info = new(path);
                if (!info.Exists || info.Length != length || !HashFile(path).Equals(hash, StringComparison.OrdinalIgnoreCase))
                {
                    return Failed(root, executablePath, $"Video comparison runtime verification failed for {relativePath}.");
                }
            }
            if (!expectedFiles.TryGetValue("video-compare.exe", out (long Length, string Hash) executable) ||
                !executable.Hash.Equals(TrustedExecutableSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(root, executablePath, "Video comparison executable is not the admitted release.");
            }

            return new(root, true, executablePath, TrustedVersion, "Pinned external comparison runtime verified.");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or
            CryptographicException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Failed(root, executablePath, $"Video comparison runtime needs repair: {exception.Message}");
        }
    }

    private static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        !Path.IsPathRooted(path) &&
        path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .All(part => part is not "." and not "..");

    private static VideoCompareRuntimeValidation Failed(string root, string executablePath, string summary) =>
        new(root, false, executablePath, TrustedVersion, summary);

    private static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

internal static class VideoCompareService
{
    internal static VideoCompareLaunchPlan CreatePlan(
        string sourcePath,
        string resultPath,
        double timeShiftSeconds = 0)
    {
        string source = RequireLocalFile(sourcePath, "original");
        string result = RequireLocalFile(resultPath, "processed result");
        if (source.Equals(result, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Choose a processed result that is different from the original file.");
        }
        if (!double.IsFinite(timeShiftSeconds) || Math.Abs(timeShiftSeconds) > 86_400)
        {
            throw new ArgumentOutOfRangeException(nameof(timeShiftSeconds), "Comparison alignment must be within twenty-four hours.");
        }

        return new(source, result, timeShiftSeconds);
    }

    internal static ProcessStartInfo BuildStartInfo(
        VideoCompareRuntimeValidation runtime,
        VideoCompareLaunchPlan plan)
    {
        if (!runtime.Ready)
        {
            throw new InvalidOperationException(runtime.Summary);
        }

        ProcessStartInfo startInfo = new()
        {
            FileName = runtime.ExecutablePath,
            WorkingDirectory = Path.GetDirectoryName(runtime.ExecutablePath) ?? runtime.Root,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("--no-auto-options-file");
        startInfo.ArgumentList.Add("--window-fit-display");
        startInfo.ArgumentList.Add("--auto-loop-mode");
        startInfo.ArgumentList.Add("on");
        if (Math.Abs(plan.TimeShiftSeconds) > 0.000_000_1)
        {
            startInfo.ArgumentList.Add("--time-shift");
            startInfo.ArgumentList.Add(plan.TimeShiftSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        }
        startInfo.ArgumentList.Add(plan.SourcePath);
        startInfo.ArgumentList.Add(plan.ResultPath);
        return startInfo;
    }

    internal static Process Launch(VideoCompareRuntimeValidation runtime, VideoCompareLaunchPlan plan) =>
        Process.Start(BuildStartInfo(runtime, plan)) ??
        throw new InvalidOperationException("The external comparison window did not start.");

    private static string RequireLocalFile(string path, string role)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException($"Choose a local {role} file.", nameof(path));
        }

        string fullPath = Path.GetFullPath(path);
        FileInfo info = new(fullPath);
        if (!info.Exists || info.Length == 0)
        {
            throw new FileNotFoundException($"The selected {role} file is missing or empty.", fullPath);
        }
        return fullPath;
    }
}
