using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record VisualSceneHit(long TimeMilliseconds, double Score);

/// <summary>
/// Local semantic visual scene search powered by SigLIP 2 (ViT-SO400M-16-SigLIP2-384) via .venv-vision.
/// Routed through GpuJobCoordinator for single-GPU serialization, live progress, and 0 MB idle VRAM.
/// </summary>
internal static class VisualSceneSearchService
{
    internal static async Task<IReadOnlyList<VisualSceneHit>> SearchAsync(
        string videoPath,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.Siglip2Script))
        {
            throw new InvalidOperationException("SigLIP 2 visual scene search requires .venv-vision and siglip2_scene_search.py.");
        }

        List<VisualSceneHit> hits = [];
        await GpuJobCoordinator.Shared.EnqueueAsync(
            "Visual Scene Search (SigLIP 2)",
            Path.GetFileName(videoPath),
            async (ctx, ct) =>
            {
                ctx.ReportProgress(10, "Loading SigLIP 2 on GPU…");
                ProcessStartInfo psi = new()
                {
                    FileName = LowbeamPaths.VisionPython,
                    WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (string a in new[] { LowbeamPaths.Siglip2Script, "--video", videoPath, "--query", query, "--top-k", "6" })
                {
                    psi.ArgumentList.Add(a);
                }

                using Process p = new() { StartInfo = psi };
                if (!p.Start())
                {
                    throw new InvalidOperationException("Could not start SigLIP 2 scene search worker.");
                }
                ctx.TrackProcess(p);

                Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                string? resultsJson = null;
                while (await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                        double.TryParse(line.AsSpan(9).Trim(), out double pct))
                    {
                        ctx.ReportProgress(pct, "Scanning video frames…");
                    }
                    else if (line.StartsWith("RESULTS_JSON=", StringComparison.Ordinal))
                    {
                        resultsJson = line["RESULTS_JSON=".Length..].Trim();
                    }
                }

                await p.WaitForExitAsync(ct).ConfigureAwait(false);
                string err = await errTask.ConfigureAwait(false);
                ctx.UntrackProcess(p);

                if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(resultsJson))
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Visual scene search failed." : err.Trim());
                }

                using JsonDocument doc = JsonDocument.Parse(resultsJson);
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    long ms = item.GetProperty("time_ms").GetInt64();
                    double score = item.GetProperty("score").GetDouble();
                    hits.Add(new VisualSceneHit(ms, score));
                }
                ctx.ReportProgress(100, $"Found {hits.Count} scenes");
                return videoPath;
            },
            cancellationToken,
            p => p).ConfigureAwait(false);
        return hits;
    }
}
