using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

internal sealed record SceneThumbnail(
    int Index,
    long PositionMilliseconds,
    string ImagePath,
    string Kind = "SCENE",
    Guid? BookmarkId = null,
    string? Title = null,
    long? EndPositionMilliseconds = null)
{
    public string OrdinalLabel => string.IsNullOrWhiteSpace(Title)
        ? $"{Kind} {Index + 1:D2}"
        : Title;

    public string AutomationLabel => $"{OrdinalLabel}, {TimeLabel}";

    public string TimeLabel => EndPositionMilliseconds is long end && end > PositionMilliseconds
        ? $"{FormatTime(PositionMilliseconds)}–{FormatTime(end)}"
        : FormatTime(PositionMilliseconds);

    private static string FormatTime(long positionMilliseconds) =>
        TimeSpan.FromMilliseconds(positionMilliseconds).TotalHours >= 1
            ? TimeSpan.FromMilliseconds(positionMilliseconds).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : TimeSpan.FromMilliseconds(positionMilliseconds).ToString(@"m\:ss", CultureInfo.InvariantCulture);
}

internal sealed record SceneThumbnailResult(
    string MediaPath,
    long DurationMilliseconds,
    IReadOnlyList<SceneThumbnail> Scenes,
    bool FromCache);

internal sealed class SceneThumbnailService
{
    private const int SchemaVersion = 1;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(20);
    private static readonly SemaphoreSlim GenerationGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _cacheRoot;
    private readonly FfmpegRuntimeValidation _runtime;

    internal SceneThumbnailService(
        string? cacheRoot = null,
        FfmpegRuntimeValidation? runtime = null)
    {
        _cacheRoot = Path.GetFullPath(cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Cache",
            "Scenes"));
        _runtime = runtime ?? FfmpegRuntimeValidator.Validate();
    }

    internal static IReadOnlyList<long> CalculateTimestamps(long durationMilliseconds, int count)
    {
        if (durationMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationMilliseconds));
        }
        if (count is < 1 or > 24)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Scene count must be between 1 and 24.");
        }

        return Enumerable.Range(0, count)
            .Select(index => checked((long)Math.Round(
                durationMilliseconds * ((index + 0.5d) / count),
                MidpointRounding.AwayFromZero)))
            .Select(position => Math.Clamp(position, 0, Math.Max(0, durationMilliseconds - 1)))
            .ToArray();
    }

    internal Task<SceneThumbnailResult> GenerateAsync(
        string mediaPath,
        int count = 12,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default) => GenerateCoreAsync(
            mediaPath,
            count,
            requestedPositions: null,
            cacheDiscriminator: $"centered:{count}",
            labelKind: "SCENE",
            forceRefresh,
            cancellationToken);

    internal Task<SceneThumbnailResult> GenerateAtPositionsAsync(
        string mediaPath,
        IReadOnlyList<long> positions,
        string labelKind,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(positions);
        if (positions.Count is < 1 or > 24 ||
            positions.Any(position => position < 0) ||
            positions.Distinct().Count() != positions.Count ||
            !positions.SequenceEqual(positions.Order()))
        {
            throw new ArgumentException("Custom scene positions must contain 1 to 24 distinct chronological non-negative timestamps.", nameof(positions));
        }
        string normalizedKind = labelKind.Trim().ToUpperInvariant();
        if (normalizedKind is not ("SCENE" or "SHOT" or "BOOKMARK"))
        {
            throw new ArgumentException("Thumbnail labels must be SCENE, SHOT, or BOOKMARK.", nameof(labelKind));
        }
        string positionIdentity = string.Join(",", positions.Select(position => position.ToString(CultureInfo.InvariantCulture)));
        return GenerateCoreAsync(
            mediaPath,
            positions.Count,
            positions.ToArray(),
            $"custom:{normalizedKind}:{positionIdentity}",
            normalizedKind,
            forceRefresh,
            cancellationToken);
    }

    private async Task<SceneThumbnailResult> GenerateCoreAsync(
        string mediaPath,
        int count,
        IReadOnlyList<long>? requestedPositions,
        string cacheDiscriminator,
        string labelKind,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (!_runtime.Ready)
        {
            throw new InvalidOperationException(_runtime.Summary);
        }

        string fullMediaPath = Path.GetFullPath(mediaPath);
        FileInfo media = new(fullMediaPath);
        if (!media.Exists)
        {
            throw new FileNotFoundException("The media file is no longer available.", fullMediaPath);
        }
        await GenerationGate.WaitAsync(cancellationToken);
        try
        {
            _ = CalculateTimestamps(1, count);
            long sourceBytes = media.Length;
            long sourceWriteTicks = media.LastWriteTimeUtc.Ticks;

            string key = CreateCacheKey(fullMediaPath, sourceBytes, sourceWriteTicks, cacheDiscriminator);
            string directory = Path.Combine(_cacheRoot, key);
            string manifestPath = Path.Combine(directory, "scenes.json");
            if (forceRefresh)
            {
                ClearOwnedCacheFiles(directory);
            }
            SceneCacheManifest? cached = TryReadCache(manifestPath, fullMediaPath, media, count);
            if (cached is not null)
            {
                return ToResult(cached, directory, fromCache: true, labelKind);
            }

            Directory.CreateDirectory(directory);
            long durationMilliseconds = await ProbeDurationAsync(fullMediaPath, cancellationToken);
            IReadOnlyList<long> timestamps = requestedPositions ?? CalculateTimestamps(durationMilliseconds, count);
            if (timestamps.Any(position => position >= durationMilliseconds))
            {
                throw new ArgumentOutOfRangeException(nameof(requestedPositions), "A custom scene position falls outside the media duration.");
            }
            List<SceneCacheFrame> frames = new(count);

            try
            {
                for (int index = 0; index < timestamps.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string fileName = $"scene-{index + 1:D2}.jpg";
                    string outputPath = Path.Combine(directory, fileName);
                    string temporaryPath = Path.Combine(directory, $"scene-{index + 1:D2}.tmp.jpg");
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }

                    await ExtractFrameAsync(fullMediaPath, timestamps[index], temporaryPath, cancellationToken);
                    FileInfo frame = new(temporaryPath);
                    if (!frame.Exists || frame.Length < 128 || !IsValidThumbnail(temporaryPath))
                    {
                        throw new InvalidDataException($"Scene {index + 1} did not produce a valid thumbnail.");
                    }

                    File.Move(temporaryPath, outputPath, overwrite: true);
                    frames.Add(new(index, timestamps[index], fileName, frame.Length, HashFile(outputPath)));
                }

                SceneCacheManifest manifest = new(
                    SchemaVersion,
                    fullMediaPath,
                    sourceBytes,
                    sourceWriteTicks,
                    durationMilliseconds,
                    count,
                    frames);
                media.Refresh();
                if (!media.Exists || media.Length != sourceBytes || media.LastWriteTimeUtc.Ticks != sourceWriteTicks)
                {
                    throw new InvalidDataException("The source video changed while its scene map was being created. Try again when the file is stable.");
                }
                WriteManifestAtomically(manifestPath, manifest);
                return ToResult(manifest, directory, fromCache: false, labelKind);
            }
            catch
            {
                foreach (string temporaryPath in Directory.EnumerateFiles(directory, "*.tmp*"))
                {
                    try
                    {
                        File.Delete(temporaryPath);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
                throw;
            }
        }
        finally
        {
            GenerationGate.Release();
        }
    }

    private async Task<long> ProbeDurationAsync(string mediaPath, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateStartInfo(_runtime.FfprobePath);
        foreach (string argument in new[]
        {
            "-v", "error",
            "-protocol_whitelist", "file,pipe,crypto,data",
            "-show_entries", "format=duration",
            "-of", "default=noprint_wrappers=1:nokey=1",
            mediaPath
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

    private async Task ExtractFrameAsync(
        string mediaPath,
        long positionMilliseconds,
        string outputPath,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = CreateStartInfo(_runtime.FfmpegPath);
        string seconds = (positionMilliseconds / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
        foreach (string argument in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-ss", seconds,
            "-protocol_whitelist", "file,pipe,crypto,data",
            "-i", mediaPath,
            "-frames:v", "1",
            "-vf", "scale=320:180:force_original_aspect_ratio=decrease,pad=320:180:(ow-iw)/2:(oh-ih)/2",
            "-q:v", "3",
            "-y", outputPath
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        ProcessResult result = await RunProcessAsync(startInfo, FrameTimeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidDataException(BuildToolFailure("A scene thumbnail could not be created", result));
        }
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

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeoutSource = new(timeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);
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

        return new ProcessResult(process.ExitCode, await stdout, await stderr);
    }

    private SceneCacheManifest? TryReadCache(
        string manifestPath,
        string mediaPath,
        FileInfo media,
        int count)
    {
        try
        {
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            SceneCacheManifest? manifest = JsonSerializer.Deserialize<SceneCacheManifest>(
                File.ReadAllText(manifestPath),
                JsonOptions);
            string directory = Path.GetDirectoryName(manifestPath) ?? string.Empty;
            bool valid = manifest is
            {
                SchemaVersion: SchemaVersion,
                DurationMilliseconds: > 0,
                MediaPath: not null,
                Frames: not null
            } &&
                manifest.MediaPath.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) &&
                manifest.MediaBytes == media.Length &&
                manifest.MediaLastWriteUtcTicks == media.LastWriteTimeUtc.Ticks &&
                manifest.Count == count &&
                manifest.Frames.Count == count &&
                manifest.Frames.Select(frame => frame?.Index).Distinct().Count() == count &&
                manifest.Frames.All(frame =>
                {
                    if (frame is null ||
                        frame.Index is < 0 or >= 24 ||
                        frame.PositionMilliseconds < 0 ||
                        frame.PositionMilliseconds >= manifest.DurationMilliseconds ||
                        !frame.FileName.Equals($"scene-{frame.Index + 1:D2}.jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    FileInfo image = new(Path.Combine(directory, frame.FileName));
                    return image.Exists && image.Length == frame.Bytes && image.Length >= 128 &&
                        IsValidThumbnail(image.FullName) &&
                        !string.IsNullOrWhiteSpace(frame.Sha256) &&
                        HashFile(image.FullName).Equals(frame.Sha256, StringComparison.OrdinalIgnoreCase);
                });
            return valid ? manifest : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NullReferenceException)
        {
            return null;
        }
    }

    private static SceneThumbnailResult ToResult(
        SceneCacheManifest manifest,
        string directory,
        bool fromCache,
        string labelKind) => new(
            manifest.MediaPath,
            manifest.DurationMilliseconds,
            manifest.Frames
                .OrderBy(frame => frame.Index)
                .Select(frame => new SceneThumbnail(
                    frame.Index,
                    frame.PositionMilliseconds,
                    Path.Combine(directory, frame.FileName),
                    labelKind))
                .ToArray(),
            fromCache);

    private static string CreateCacheKey(string mediaPath, long bytes, long writeTicks, string discriminator)
    {
        string identity = $"{mediaPath.ToUpperInvariant()}|{bytes}|{writeTicks}|{discriminator}|320x180|v2";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool IsValidThumbnail(string path)
    {
        try
        {
            using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 128 || stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
            {
                return false;
            }
            stream.Position = 0;
            BitmapDecoder decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            return decoder.Frames.Count == 1 &&
                decoder.Frames[0].PixelWidth == 320 &&
                decoder.Frames[0].PixelHeight == 180;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            return false;
        }
    }

    private static void WriteManifestAtomically(string manifestPath, SceneCacheManifest manifest)
    {
        string temporaryPath = manifestPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, JsonOptions));
        File.Move(temporaryPath, manifestPath, overwrite: true);
    }

    private static void ClearOwnedCacheFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            bool owned = name.Equals("scenes.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("scenes.json.tmp", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("scene-", StringComparison.OrdinalIgnoreCase) &&
                    (name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase)));
            if (owned)
            {
                File.Delete(path);
            }
        }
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

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed record SceneCacheFrame(
        int Index,
        long PositionMilliseconds,
        string FileName,
        long Bytes,
        string Sha256);

    private sealed record SceneCacheManifest(
        int SchemaVersion,
        string MediaPath,
        long MediaBytes,
        long MediaLastWriteUtcTicks,
        long DurationMilliseconds,
        int Count,
        IReadOnlyList<SceneCacheFrame> Frames);
}
