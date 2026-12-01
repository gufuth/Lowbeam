using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record OcrResult(string Engine, string Text, IReadOnlyList<string> Lines, int ElapsedMs);

internal static class OcrService
{
    internal static async Task<OcrResult> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(imagePath))
        {
            throw new FileNotFoundException("Image file not found.", imagePath);
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.OcrFrameScript))
        {
            throw new InvalidOperationException("Local OCR environment (.venv-vision / ocr_frame.py) is not installed.");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Copy Text (Local OCR)",
            Path.GetFileName(imagePath),
            async (ctx, ct) =>
            {
                ctx.ReportProgress(25, "Reading text in image…");
                ProcessStartInfo psi = new()
                {
                    FileName = LowbeamPaths.VisionPython,
                    WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add(LowbeamPaths.OcrFrameScript);
                psi.ArgumentList.Add("--input");
                psi.ArgumentList.Add(imagePath);

                using Process p = new() { StartInfo = psi };
                if (!p.Start())
                {
                    throw new InvalidOperationException("Could not start local OCR worker.");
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
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? "Local OCR failed." : stderr.Trim());
                }

                string? jsonLine = stdout
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(l => l.TrimStart().StartsWith('{'));
                if (string.IsNullOrWhiteSpace(jsonLine))
                {
                    return new OcrResult("rapidocr", string.Empty, [], 0);
                }

                using JsonDocument doc = JsonDocument.Parse(jsonLine);
                JsonElement root = doc.RootElement;
                string engine = root.TryGetProperty("engine", out JsonElement e) ? e.GetString() ?? "rapidocr" : "rapidocr";
                string text = root.TryGetProperty("text", out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty;
                int elapsed = root.TryGetProperty("elapsed_ms", out JsonElement ms) ? ms.GetInt32() : 0;
                List<string> lines = [];
                if (root.TryGetProperty("lines", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        string? s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            lines.Add(s);
                        }
                    }
                }
                ctx.ReportProgress(100, "Done");
                return new OcrResult(engine, text, lines, elapsed);
            },
            cancellationToken,
            _ => null);
    }
}
