using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal sealed record ShotBoundary(long PositionMilliseconds, double Confidence);

internal sealed record ShotDetectionResult(
    string MediaPath,
    long DurationMilliseconds,
    IReadOnlyList<ShotBoundary> Boundaries,
    IReadOnlyList<long> RepresentativePositions)
{
    public bool UsedCenteredFallback => Boundaries.Count == 0;
}

internal static partial class ShotBoundaryDetector
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DetectionTimeout = TimeSpan.FromSeconds(45);

    internal static async Task<ShotDetectionResult> DetectAsync(
        string mediaPath,
        FfmpegRuntimeValidation runtime,
        double threshold = 0.18,
        long minimumGapMilliseconds = 750,
        int maximumShots = 24,
        CancellationToken cancellationToken = default)
    {
        if (!runtime.Ready)
        {
            throw new InvalidOperationException(runtime.Summary);
        }
        if (!double.IsFinite(threshold) || threshold is <= 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold));
        }
        if (minimumGapMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumGapMilliseconds));
        }
        if (maximumShots is < 2 or > 48)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumShots));
        }

        string fullMediaPath = Path.GetFullPath(mediaPath);
        if (!File.Exists(fullMediaPath))
        {
            throw new FileNotFoundException("The media file is no longer available.", fullMediaPath);
        }

        long duration = await ProbeDurationAsync(fullMediaPath, runtime, cancellationToken);
        ProcessStartInfo startInfo = CreateStartInfo(runtime.FfmpegPath);
        string thresholdText = threshold.ToString("0.######", CultureInfo.InvariantCulture);
        foreach (string argument in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "warning",
            "-protocol_whitelist", "file,pipe,crypto,data",
            "-i", fullMediaPath,
            "-an",
            "-vf", $"select='gt(scene,{thresholdText})',metadata=print:file=-",
            "-f", "null", "NUL"
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        ProcessResult detection = await RunProcessAsync(startInfo, DetectionTimeout, cancellationToken);
        if (detection.ExitCode != 0)
        {
            throw new InvalidDataException(BuildToolFailure("Shot boundaries could not be read", detection));
        }

        IReadOnlyList<ShotBoundary> parsed = ParseBoundaries(detection.StandardOutput, duration);
        ShotBoundary[] selected = parsed
            .OrderByDescending(boundary => boundary.Confidence)
            .Aggregate(new List<ShotBoundary>(), (accepted, candidate) =>
            {
                if (accepted.Count < maximumShots - 1 &&
                    accepted.All(existing => Math.Abs(existing.PositionMilliseconds - candidate.PositionMilliseconds) >= minimumGapMilliseconds))
                {
                    accepted.Add(candidate);
                }
                return accepted;
            })
            .OrderBy(boundary => boundary.PositionMilliseconds)
            .ToArray();
        IReadOnlyList<long> representatives = selected.Length == 0
            ? SceneThumbnailService.CalculateTimestamps(duration, Math.Min(12, maximumShots))
            : BuildRepresentatives(duration, selected);
        return new(fullMediaPath, duration, selected, representatives);
    }

    internal static IReadOnlyList<ShotBoundary> ParseBoundaries(string output, long durationMilliseconds)
    {
        List<ShotBoundary> boundaries = [];
        MatchCollection matches = BoundaryBlockRegex().Matches(output);
        foreach (Match match in matches)
        {
            if (!double.TryParse(match.Groups["time"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
                !double.TryParse(match.Groups["score"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double score))
            {
                continue;
            }

            long position = checked((long)Math.Round(seconds * 1000d, MidpointRounding.AwayFromZero));
            if (position > 0 && position < durationMilliseconds)
            {
                boundaries.Add(new(position, score));
            }
        }
        return boundaries;
    }

    internal static IReadOnlyList<long> BuildRepresentatives(
        long durationMilliseconds,
        IReadOnlyList<ShotBoundary> boundaries)
    {
        long[] points = [0, .. boundaries.Select(boundary => boundary.PositionMilliseconds), durationMilliseconds];
        return Enumerable.Range(0, points.Length - 1)
            .Select(index => points[index] + ((points[index + 1] - points[index]) / 2))
            .ToArray();
    }

    private static async Task<long> ProbeDurationAsync(
        string mediaPath,
        FfmpegRuntimeValidation runtime,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateStartInfo(runtime.FfprobePath);
        foreach (string argument in new[]
        {
            "-v", "error", "-protocol_whitelist", "file,pipe,crypto,data",
            "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", mediaPath
        })
        {
            startInfo.ArgumentList.Add(argument);
        }
        ProcessResult result = await RunProcessAsync(startInfo, ProbeTimeout, cancellationToken);
        if (result.ExitCode != 0 ||
            !double.TryParse(result.StandardOutput.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
            !double.IsFinite(seconds) || seconds <= 0)
        {
            throw new InvalidDataException(BuildToolFailure("Media duration could not be read", result));
        }
        return checked((long)Math.Round(seconds * 1000d, MidpointRounding.AwayFromZero));
    }

    private static ProcessStartInfo CreateStartInfo(string executablePath) => new()
    {
        FileName = executablePath,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty
    };

    private static async Task<ProcessResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using Process process = new() { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {Path.GetFileName(startInfo.FileName)}.");
        }
        GpuJobCoordinator.Shared.RegisterProcess(process.Id);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using CancellationTokenSource timeoutSource = new(timeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }
            if (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{Path.GetFileName(startInfo.FileName)} exceeded its bounded runtime.");
            }
            throw;
        }
        finally
        {
            GpuJobCoordinator.Shared.UnregisterProcess(process.Id);
        }
        return new(process.ExitCode, await stdout, await stderr);
    }

    private static string BuildToolFailure(string prefix, ProcessResult result)
    {
        string detail = result.StandardError.Trim();
        if (detail.Length > 240)
        {
            detail = detail[..240];
        }
        return string.IsNullOrWhiteSpace(detail) ? prefix : $"{prefix}: {detail}";
    }

    [GeneratedRegex(@"pts_time:(?<time>[0-9]+(?:\.[0-9]+)?)[\s\S]*?lavfi\.scene_score=(?<score>[0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex BoundaryBlockRegex();

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
