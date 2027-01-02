using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal sealed record SilenceSpan(long StartMs, long EndMs);

internal static partial class SilenceDetectionService
{
    [GeneratedRegex(@"silence_start:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex SilenceStartRegex();

    [GeneratedRegex(@"silence_end:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex SilenceEndRegex();

    [GeneratedRegex(@"Duration:\s*(\d{2}):(\d{2}):(\d{2}\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex DurationRegex();

    internal static (IReadOnlyList<SilenceSpan> Silences, long DurationMs) ParseSilenceDetectOutput(string stderr)
    {
        long durationMs = 0;
        Match dm = DurationRegex().Match(stderr);
        if (dm.Success &&
            int.TryParse(dm.Groups[1].Value, CultureInfo.InvariantCulture, out int hh) &&
            int.TryParse(dm.Groups[2].Value, CultureInfo.InvariantCulture, out int mm) &&
            double.TryParse(dm.Groups[3].Value, CultureInfo.InvariantCulture, out double ss))
        {
            durationMs = (long)Math.Round(((hh * 3600) + (mm * 60) + ss) * 1000.0);
        }

        List<SilenceSpan> spans = [];
        long? openStartMs = null;
        foreach (string line in stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match ms = SilenceStartRegex().Match(line);
            if (ms.Success && double.TryParse(ms.Groups[1].Value, CultureInfo.InvariantCulture, out double sSec))
            {
                openStartMs = (long)Math.Round(sSec * 1000.0);
                continue;
            }
            Match me = SilenceEndRegex().Match(line);
            if (me.Success && openStartMs is long st && double.TryParse(me.Groups[1].Value, CultureInfo.InvariantCulture, out double eSec))
            {
                long en = (long)Math.Round(eSec * 1000.0);
                if (en > st)
                {
                    spans.Add(new SilenceSpan(st, en));
                }
                openStartMs = null;
            }
        }
        if (openStartMs is long tailStart && durationMs > tailStart)
        {
            spans.Add(new SilenceSpan(tailStart, durationMs));
        }
        return (spans, durationMs);
    }

    internal static async Task<(IReadOnlyList<SilenceSpan> Silences, long DurationMs)> DetectSilencesAsync(
        string mediaPath,
        string ffmpegPath,
        double noiseDb = -35.0,
        double minDurationSec = 0.6,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(LowbeamPaths.AudioPython) && File.Exists(LowbeamPaths.VadSilenceScript))
        {
            try
            {
                (IReadOnlyList<SilenceSpan> Silences, long DurationMs)? vadRes =
                    await TryDetectSilencesFusedVadAsync(mediaPath, ffmpegPath, noiseDb, minDurationSec, cancellationToken).ConfigureAwait(false);
                if (vadRes is { DurationMs: > 0 } ok)
                {
                    return ok;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        ProcessStartInfo psi = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(mediaPath);
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-af");
        psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"silencedetect=noise={noiseDb:0.#}dB:d={minDurationSec:0.##}"));
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("null");
        psi.ArgumentList.Add("-");

        using Process p = new() { StartInfo = psi };
        if (!p.Start())
        {
            throw new InvalidOperationException("Could not start FFmpeg silence detector.");
        }
        Task<string> outTask = p.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errTask = p.StandardError.ReadToEndAsync(cancellationToken);
        await p.WaitForExitAsync(cancellationToken);
        _ = await outTask;
        string stderr = await errTask;
        return ParseSilenceDetectOutput(stderr);
    }

    private static async Task<(IReadOnlyList<SilenceSpan> Silences, long DurationMs)?> TryDetectSilencesFusedVadAsync(
        string mediaPath,
        string ffmpegPath,
        double noiseDb,
        double minDurationSec,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo psi = new()
        {
            FileName = LowbeamPaths.AudioPython,
            WorkingDirectory = LowbeamPaths.PythonScriptsDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in new[]
        {
            LowbeamPaths.VadSilenceScript,
            "--input", mediaPath,
            "--ffmpeg", ffmpegPath,
            "--rms-floor-db", noiseDb.ToString("0.#", CultureInfo.InvariantCulture),
            "--min-duration", minDurationSec.ToString("0.##", CultureInfo.InvariantCulture)
        })
        {
            psi.ArgumentList.Add(a);
        }

        using Process p = new() { StartInfo = psi };
        if (!p.Start()) return null;
        using CancellationTokenRegistration reg = cancellationToken.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
        string stdout = await p.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await p.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        _ = await errTask.ConfigureAwait(false);
        if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
        long durMs = doc.RootElement.GetProperty("duration_ms").GetInt64();
        List<SilenceSpan> spans = [];
        foreach (System.Text.Json.JsonElement el in doc.RootElement.GetProperty("silences").EnumerateArray())
        {
            if (el.GetArrayLength() == 2)
            {
                long st = el[0].GetInt64();
                long en = el[1].GetInt64();
                if (en > st) spans.Add(new SilenceSpan(st, en));
            }
        }
        return (spans, durMs);
    }

    internal static IReadOnlyList<(double StartSec, double EndSec)> ComputeKeptIntervals(
        IReadOnlyList<SilenceSpan> silences,
        long durationMs,
        long padMs = 120)
    {
        if (durationMs <= 0)
        {
            return [];
        }
        if (silences.Count == 0)
        {
            return [(0.0, durationMs / 1000.0)];
        }

        List<(long StartMs, long EndMs)> kept = [];
        long cursor = 0;
        foreach (SilenceSpan s in silences.OrderBy(x => x.StartMs))
        {
            long speechEnd = Math.Min(durationMs, s.StartMs + padMs);
            if (speechEnd > cursor + 80)
            {
                kept.Add((cursor, speechEnd));
            }
            cursor = Math.Max(cursor, Math.Max(0, s.EndMs - padMs));
        }
        if (durationMs > cursor + 80)
        {
            kept.Add((cursor, durationMs));
        }

        // Merge tiny overlapping/adjacent kept segments
        List<(double StartSec, double EndSec)> merged = [];
        foreach ((long st, long en) in kept)
        {
            if (merged.Count > 0 && st / 1000.0 <= merged[^1].EndSec + 0.05)
            {
                merged[^1] = (merged[^1].StartSec, Math.Max(merged[^1].EndSec, en / 1000.0));
            }
            else
            {
                merged.Add((st / 1000.0, en / 1000.0));
            }
        }
        return merged;
    }

    internal static async Task<string> ExportWithoutSilenceAsync(
        string mediaPath,
        string outputPath,
        string ffmpegPath,
        CancellationToken cancellationToken = default,
        double noiseDb = -35.0,
        double minDurationSec = 0.6)
    {
        (IReadOnlyList<SilenceSpan> silences, long durationMs) = await DetectSilencesAsync(
            mediaPath, ffmpegPath, noiseDb: noiseDb, minDurationSec: minDurationSec, cancellationToken: cancellationToken);

        IReadOnlyList<(double StartSec, double EndSec)> keep = ComputeKeptIntervals(silences, durationMs);
        if (keep.Count == 0 || silences.Count == 0)
        {
            throw new InvalidOperationException("No long silent gaps (>0.6s) were found to remove.");
        }

        bool isVideo = MediaRegistry.IsVideo(mediaPath);
        StringBuilder filter = new();
        for (int i = 0; i < keep.Count; i++)
        {
            string s = keep[i].StartSec.ToString("0.###", CultureInfo.InvariantCulture);
            string e = keep[i].EndSec.ToString("0.###", CultureInfo.InvariantCulture);
            if (isVideo)
            {
                filter.Append($"[0:v]trim=start={s}:end={e},setpts=PTS-STARTPTS[v{i}];");
                filter.Append($"[0:a]atrim=start={s}:end={e},asetpts=PTS-STARTPTS[a{i}];");
            }
            else
            {
                filter.Append($"[0:a]atrim=start={s}:end={e},asetpts=PTS-STARTPTS[a{i}];");
            }
        }
        for (int i = 0; i < keep.Count; i++)
        {
            if (isVideo)
            {
                filter.Append($"[v{i}][a{i}]");
            }
            else
            {
                filter.Append($"[a{i}]");
            }
        }
        filter.Append(isVideo
            ? $"concat=n={keep.Count}:v=1:a=1[outv][outa]"
            : $"concat=n={keep.Count}:v=0:a=1[outa]");

        string filterScript = Path.Combine(Path.GetTempPath(), $"lowbeam_sil_{Guid.NewGuid():N}.txt");
        string tempOut = outputPath + ".part" + Path.GetExtension(outputPath);
        try
        {
            await File.WriteAllTextAsync(filterScript, filter.ToString(), cancellationToken);
            ProcessStartInfo psi = new()
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mediaPath);
            psi.ArgumentList.Add("-/filter_complex");
            psi.ArgumentList.Add(filterScript);
            if (isVideo)
            {
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("[outv]");
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("[outa]");
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("libx264");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("veryfast");
                psi.ArgumentList.Add("-crf");
                psi.ArgumentList.Add("18");
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
            }
            else
            {
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("[outa]");
                if (outputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    psi.ArgumentList.Add("-c:a");
                    psi.ArgumentList.Add("pcm_s16le");
                }
                else
                {
                    psi.ArgumentList.Add("-c:a");
                    psi.ArgumentList.Add("aac");
                    psi.ArgumentList.Add("-b:a");
                    psi.ArgumentList.Add("192k");
                }
            }
            psi.ArgumentList.Add(tempOut);

            using Process p = new() { StartInfo = psi };
            if (!p.Start())
            {
                throw new InvalidOperationException("Failed to start FFmpeg dead-air export.");
            }
            Task<string> errTask = p.StandardError.ReadToEndAsync(cancellationToken);
            _ = p.StandardOutput.ReadToEndAsync(cancellationToken);
            await p.WaitForExitAsync(cancellationToken);
            string err = await errTask;
            if (p.ExitCode != 0 || !File.Exists(tempOut))
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Dead-air removal failed." : err.Trim());
            }
            File.Move(tempOut, outputPath, overwrite: true);
            return outputPath;
        }
        finally
        {
            try { if (File.Exists(filterScript)) File.Delete(filterScript); } catch (IOException) { }
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch (IOException) { }
        }
    }
}
