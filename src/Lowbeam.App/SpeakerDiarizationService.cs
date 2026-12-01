using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record SpeakerSegment(long StartMs, long EndMs, string Speaker);

internal static class SpeakerDiarizationService
{
    internal static async Task<IReadOnlyList<SpeakerSegment>> DiarizeAsync(
        string mediaPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(mediaPath))
        {
            throw new FileNotFoundException("Media file not found.", mediaPath);
        }
        if (!File.Exists(LowbeamPaths.AudioPython) || !File.Exists(LowbeamPaths.DiarizeScript))
        {
            throw new InvalidOperationException("Speaker diarization environment (.venv-audio / diarize_speakers.py) is not installed.");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Detect Speakers",
            Path.GetFileName(mediaPath),
            async (ctx, ct) =>
            {
                ctx.ReportProgress(20, "Detecting speakers locally…");
                ProcessStartInfo psi = new()
                {
                    FileName = LowbeamPaths.AudioPython,
                    WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add(LowbeamPaths.DiarizeScript);
                psi.ArgumentList.Add("--input");
                psi.ArgumentList.Add(mediaPath);

                using Process p = new() { StartInfo = psi };
                if (!p.Start())
                {
                    throw new InvalidOperationException("Could not start speaker diarization worker.");
                }
                ctx.TrackProcess(p);
                Task<string> outTask = p.StandardOutput.ReadToEndAsync(ct);
                Task<string> errTask = p.StandardError.ReadToEndAsync(ct);
                await p.WaitForExitAsync(ct);
                string stdout = await outTask;
                string stderr = await errTask;
                ctx.UntrackProcess(p);

                if (p.ExitCode != 0)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? "Speaker detection failed." : stderr.Trim());
                }

                string? jsonLine = stdout
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(l => l.TrimStart().StartsWith('{'));
                if (string.IsNullOrWhiteSpace(jsonLine))
                {
                    return (IReadOnlyList<SpeakerSegment>)[];
                }

                using JsonDocument doc = JsonDocument.Parse(jsonLine);
                List<SpeakerSegment> segments = [];
                if (doc.RootElement.TryGetProperty("segments", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        long startMs = item.TryGetProperty("start_ms", out JsonElement s) ? s.GetInt64() : 0;
                        long endMs = item.TryGetProperty("end_ms", out JsonElement e) ? e.GetInt64() : 0;
                        string spk = item.TryGetProperty("speaker", out JsonElement k) ? k.GetString() ?? "Speaker 1" : "Speaker 1";
                        if (endMs > startMs)
                        {
                            segments.Add(new SpeakerSegment(startMs, endMs, spk));
                        }
                    }
                }
                ctx.ReportProgress(100, "Done");
                return (IReadOnlyList<SpeakerSegment>)segments;
            },
            cancellationToken,
            _ => null);
    }

    internal static string? ResolveSpeakerForCue(
        IReadOnlyList<SpeakerSegment>? segments,
        long cueStartMs,
        long cueEndMs)
    {
        if (segments is null || segments.Count == 0)
        {
            return null;
        }
        Dictionary<string, long> overlapBySpeaker = new(StringComparer.Ordinal);
        foreach (SpeakerSegment seg in segments)
        {
            long ov = Math.Min(cueEndMs, seg.EndMs) - Math.Max(cueStartMs, seg.StartMs);
            if (ov > 0)
            {
                overlapBySpeaker[seg.Speaker] = overlapBySpeaker.TryGetValue(seg.Speaker, out long cur) ? cur + ov : ov;
            }
        }
        if (overlapBySpeaker.Count > 0)
        {
            return overlapBySpeaker.MaxBy(kv => kv.Value).Key;
        }
        // Fallback to nearest segment within 1.5s
        long mid = (cueStartMs + cueEndMs) / 2;
        SpeakerSegment? nearest = segments
            .Select(s => (Seg: s, Dist: mid < s.StartMs ? s.StartMs - mid : mid > s.EndMs ? mid - s.EndMs : 0))
            .OrderBy(x => x.Dist)
            .FirstOrDefault().Seg;
        return nearest is not null && (mid < nearest.StartMs ? nearest.StartMs - mid : mid > nearest.EndMs ? mid - nearest.EndMs : 0) <= 1500
            ? nearest.Speaker
            : null;
    }
}
