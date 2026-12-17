using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

/// <summary>
/// Stage 2 local LLM subtitle translation via ephemeral CUDA llama-server.exe.
/// Spawns on demand inside GpuJobCoordinator, translates in numbered batches of 30 cues with
/// 3-line prior context, validates 1:1 cue count/timestamps, and kills llama-server.exe immediately
/// on completion or cancellation (strict 0 MB idle VRAM/RAM).
/// </summary>
internal static partial class LocalLlmTranslationService
{
    private const int DefaultBatchSize = 30;
    private const int ContextLines = 3;

    internal static string FindLlamaServer() => FindLlamaServersOrdered().FirstOrDefault() ?? string.Empty;

    internal static IReadOnlyList<string> FindLlamaServersOrdered()
    {
        string? env = Environment.GetEnvironmentVariable("LOWBEAM_LLAMA_SERVER");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return [env];
        }

        string backendsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".lmstudio",
            "extensions",
            "backends");
        if (!Directory.Exists(backendsRoot))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(backendsRoot, "llama-server.exe", SearchOption.AllDirectories)
                .OrderByDescending(ScoreLlamaBackend)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static (int Tier, Version Ver) ScoreLlamaBackend(string exePath)
    {
        string dir = Path.GetFileName(Path.GetDirectoryName(exePath) ?? string.Empty);
        int tier = dir.Contains("cuda12", StringComparison.OrdinalIgnoreCase) ? 400
            : dir.Contains("cuda", StringComparison.OrdinalIgnoreCase) ? 300
            : dir.Contains("vulkan", StringComparison.OrdinalIgnoreCase) ? 200
            : 100;

        Match m = Regex.Match(dir, @"(\d+\.\d+\.\d+)");
        Version ver = m.Success && Version.TryParse(m.Groups[1].Value, out Version? v) ? v : new Version(0, 0, 0);
        return (tier, ver);
    }

    internal static string FindTranslationModel()
    {
        string? env = Environment.GetEnvironmentVariable("LOWBEAM_LLM_MODEL");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "models"),
            @"G:\AI\Models"
        ];

        List<string> ggufs = [];
        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                ggufs.AddRange(Directory.EnumerateFiles(root, "*.gguf", SearchOption.AllDirectories)
                    .Where(p => !Path.GetFileName(p).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return ggufs.FirstOrDefault(p => p.Contains("translategemma", StringComparison.OrdinalIgnoreCase))
            ?? ggufs.FirstOrDefault(p => p.Contains("gemma-4-12B", StringComparison.OrdinalIgnoreCase))
            ?? ggufs.FirstOrDefault(p => p.Contains("gemma", StringComparison.OrdinalIgnoreCase))
            ?? string.Empty;
    }

    internal static async Task<string> SummarizeTranscriptAsync(
        string transcriptText,
        string mediaName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(transcriptText))
        {
            return "No transcript text available to summarize yet.";
        }

        string trimmed = transcriptText.Length > 12_000
            ? transcriptText[..12_000] + "\n..."
            : transcriptText;

        return await RunWithLlamaServerAsync(
            "Summarize recording (Local AI)",
            mediaName,
            async (http, ctx, jobToken) =>
            {
                ctx.ReportProgress(35, "Summarizing transcript locally…");
                var payload = new
                {
                    model = "local",
                    temperature = 0.2,
                    max_tokens = 1024,
                    messages = new[]
                    {
                        new { role = "system", content = "You summarize audio/video transcripts in clear, plain English: 1 brief overview sentence followed by 3 to 6 concise bullet points." },
                        new { role = "user", content = "Summarize this recording transcript:\n\n" + trimmed }
                    }
                };
                using StringContent content = new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await http.PostAsync("/v1/chat/completions", content, jobToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(jobToken).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                ctx.ReportProgress(100, "Done");
                return doc.RootElement
                    .GetProperty("choices")[0]
                    .GetProperty("message")
                    .GetProperty("content")
                    .GetString()?.Trim() ?? "No summary generated.";
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> TranslateSrtAsync(
        string srtText,
        string mediaName,
        Action<double, string>? progress,
        CancellationToken cancellationToken,
        bool preserveEnglish = false)
    {
        TimedTextDocument doc = TimedTextService.ParseSubRipText(srtText);
        if (doc.Cues.Count == 0)
        {
            return srtText;
        }

        return await RunWithLlamaServerAsync(
            "Translate subtitles to English",
            mediaName,
            async (http, ctx, jobToken) =>
            {
                ctx.ReportProgress(5, "Starting local Gemma translator…");
                progress?.Invoke(5, "Starting local Gemma translator…");

                List<TimedTextCue> translatedCues = new(doc.Cues.Count);
                int total = doc.Cues.Count;
                for (int offset = 0; offset < total; offset += DefaultBatchSize)
                {
                    jobToken.ThrowIfCancellationRequested();
                    int count = Math.Min(DefaultBatchSize, total - offset);
                    IReadOnlyList<TimedTextCue> batch = doc.Cues.Skip(offset).Take(count).ToList();
                    IReadOnlyList<string> priorContext = doc.Cues
                        .Skip(Math.Max(0, offset - ContextLines))
                        .Take(Math.Min(ContextLines, offset))
                        .Select(c => c.Text.Replace('\n', ' '))
                        .ToList();

                    IReadOnlyList<string> translatedTexts = await TranslateBatchWithFallbackAsync(
                        http, batch, priorContext, jobToken, preserveEnglish).ConfigureAwait(false);

                    for (int j = 0; j < count; j++)
                    {
                        translatedCues.Add(batch[j] with { Text = translatedTexts[j] });
                    }

                    double pct = 10 + (88.0 * (offset + count) / total);
                    string msg = $"Translated {offset + count} of {total} cues";
                    ctx.ReportProgress(pct, msg);
                    progress?.Invoke(pct, msg);
                }

                return BuildSrt(translatedCues);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> RunWithLlamaServerAsync<T>(
        string jobTitle,
        string mediaName,
        Func<HttpClient, GpuJobContext, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> serverCandidates = FindLlamaServersOrdered();
        string modelPath = FindTranslationModel();
        if (serverCandidates.Count == 0 || string.IsNullOrEmpty(modelPath))
        {
            throw new InvalidOperationException("Local LLM requires llama-server.exe and a Gemma GGUF model.");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            jobTitle,
            mediaName,
            async (ctx, jobToken) =>
            {
                Exception? lastFailure = null;
                foreach (string serverExe in serverCandidates)
                {
                    jobToken.ThrowIfCancellationRequested();
                    int port = GetFreeTcpPort();
                    ProcessStartInfo psi = new()
                    {
                        FileName = serverExe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(serverExe) ?? string.Empty
                    };
                    foreach (string arg in new[]
                    {
                        "-m", modelPath,
                        "--host", "127.0.0.1",
                        "--port", port.ToString(CultureInfo.InvariantCulture),
                        "-ngl", "99",
                        "-c", "8192",
                        "-ctk", "q8_0",
                        "-ctv", "q8_0",
                        "-fa", "on",
                        "--reasoning-budget", "0",
                        "--no-webui"
                    })
                    {
                        psi.ArgumentList.Add(arg);
                    }

                    using Process server = new() { StartInfo = psi };
                    if (!server.Start())
                    {
                        lastFailure = new InvalidOperationException($"Could not start {Path.GetFileName(Path.GetDirectoryName(serverExe))}.");
                        continue;
                    }
                    ctx.TrackProcess(server);
                    _ = server.StandardOutput.ReadToEndAsync(CancellationToken.None);
                    Task<string> errTask = server.StandardError.ReadToEndAsync(CancellationToken.None);

                    try
                    {
                        ctx.ReportProgress(5, "Starting local Gemma model…");
                        using HttpClient http = new()
                        {
                            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                            Timeout = TimeSpan.FromMinutes(3)
                        };
                        await WaitForHealthAsync(http, server, jobToken).ConfigureAwait(false);
                        return await work(http, ctx, jobToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        string errTail = string.Empty;
                        try
                        {
                            if (server.HasExited)
                            {
                                string rawErr = await errTask.ConfigureAwait(false);
                                string[] lines = rawErr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                                errTail = lines.Length > 0 ? " | " + string.Join(" ", lines.TakeLast(3)) : string.Empty;
                            }
                        }
                        catch
                        {
                        }
                        lastFailure = new InvalidOperationException($"{ex.Message}{errTail}", ex);
                    }
                    finally
                    {
                        ctx.KillOwnedProcesses();
                        try
                        {
                            if (!server.HasExited)
                            {
                                server.Kill(entireProcessTree: true);
                                server.WaitForExit(5000);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                        }
                        ctx.UntrackProcess(server);
                    }
                }
                throw lastFailure ?? new InvalidOperationException("All local llama-server.exe backends failed to start.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> TranslateBatchWithFallbackAsync(
        HttpClient http,
        IReadOnlyList<TimedTextCue> batch,
        IReadOnlyList<string> priorContext,
        CancellationToken ct,
        bool preserveEnglish = false)
    {
        string raw = await CallChatCompletionAsync(http, batch, priorContext, ct, preserveEnglish).ConfigureAwait(false);
        if (TryParseNumberedTranslations(raw, batch.Count, out List<string> parsed))
        {
            return parsed;
        }

        // Retry in smaller batches of 10 if the model merged or skipped a line.
        if (batch.Count > 10)
        {
            List<string> combined = new(batch.Count);
            for (int i = 0; i < batch.Count; i += 10)
            {
                int subCount = Math.Min(10, batch.Count - i);
                IReadOnlyList<TimedTextCue> sub = batch.Skip(i).Take(subCount).ToList();
                IReadOnlyList<string> subCtx = i == 0
                    ? priorContext
                    : batch.Skip(Math.Max(0, i - ContextLines)).Take(Math.Min(ContextLines, i)).Select(c => c.Text.Replace('\r', ' ').Replace('\n', ' ')).ToList();
                string subRaw = await CallChatCompletionAsync(http, sub, subCtx, ct, preserveEnglish).ConfigureAwait(false);
                if (ExtractNumberedMap(subRaw).Count == 0)
                {
                    throw new InvalidOperationException("Local Gemma translator did not return numbered English lines.");
                }
                combined.AddRange(ParseNumberedTranslationsBestEffort(subRaw, sub));
            }
            return combined;
        }

        if (ExtractNumberedMap(raw).Count == 0)
        {
            throw new InvalidOperationException("Local Gemma translator did not return numbered English lines.");
        }
        return ParseNumberedTranslationsBestEffort(raw, batch);
    }

    private static async Task<string> CallChatCompletionAsync(
        HttpClient http,
        IReadOnlyList<TimedTextCue> batch,
        IReadOnlyList<string> priorContext,
        CancellationToken ct,
        bool preserveEnglish = false)
    {
        StringBuilder userPrompt = new();
        userPrompt.AppendLine("Translate each numbered subtitle line below into natural, accurate English.");
        userPrompt.AppendLine("Rules:");
        userPrompt.AppendLine("- Output ONLY the numbered translations in the exact format [1] <English text>, one per line.");
        userPrompt.AppendLine("- Keep the exact count of lines ([1] through [" + batch.Count.ToString(CultureInfo.InvariantCulture) + "]).");
        userPrompt.AppendLine("- Do NOT translate or include the prior context lines.");
        userPrompt.AppendLine("- Keep sound cues like [Music] or [Footsteps] as-is.");
        if (preserveEnglish)
        {
            userPrompt.AppendLine("- If a line or phrase is already in English, keep it unchanged (do not reword or alter English speech).");
        }
        if (priorContext.Count > 0)
        {
            userPrompt.AppendLine();
            userPrompt.AppendLine("Prior context (read-only, do not output):");
            foreach (string line in priorContext)
            {
                userPrompt.AppendLine("  " + line);
            }
        }
        userPrompt.AppendLine();
        userPrompt.AppendLine("Lines to translate:");
        for (int i = 0; i < batch.Count; i++)
        {
            string clean = batch[i].Text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
            userPrompt.AppendLine($"[{i + 1}] {clean}");
        }

        var payload = new
        {
            model = "local",
            temperature = 0.1,
            max_tokens = 2048,
            messages = new[]
            {
                new { role = "system", content = "You are a precise subtitle translator. Output only numbered English subtitle lines matching [1]..[N] exactly." },
                new { role = "user", content = userPrompt.ToString() }
            }
        };

        using StringContent content = new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync("/v1/chat/completions", content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    internal static bool TryParseNumberedTranslations(string output, int expectedCount, out List<string> results)
    {
        Dictionary<int, string> map = ExtractNumberedMap(output);
        results = new List<string>(expectedCount);
        if (map.Count != expectedCount)
        {
            return false;
        }
        for (int i = 1; i <= expectedCount; i++)
        {
            if (!map.TryGetValue(i, out string? text) || string.IsNullOrWhiteSpace(text))
            {
                return false;
            }
            results.Add(text);
        }
        return true;
    }

    internal static List<string> ParseNumberedTranslationsBestEffort(string output, IReadOnlyList<TimedTextCue> originalBatch)
    {
        Dictionary<int, string> map = ExtractNumberedMap(output);
        List<string> results = new(originalBatch.Count);
        for (int i = 0; i < originalBatch.Count; i++)
        {
            results.Add(map.TryGetValue(i + 1, out string? text) && !string.IsNullOrWhiteSpace(text)
                ? text
                : originalBatch[i].Text);
        }
        return results;
    }

    private static Dictionary<int, string> ExtractNumberedMap(string output)
    {
        string cleaned = Regex.Replace(output, @"<(?:thought|\|thought\|)>[\s\S]*?</(?:thought|\|thought\|)>", string.Empty, RegexOptions.IgnoreCase);
        Dictionary<int, string> map = new();
        foreach (string rawLine in cleaned.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }
            Match m = NumberedCueRegex().Match(line);
            if (m.Success)
            {
                string numStr = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (int.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                {
                    map[idx] = m.Groups[3].Value.Trim();
                }
            }
        }
        return map;
    }

    internal static string BuildSrt(IReadOnlyList<TimedTextCue> cues)
    {
        StringBuilder sb = new();
        for (int i = 0; i < cues.Count; i++)
        {
            TimedTextCue cue = cues[i];
            sb.Append(i + 1).Append("\r\n");
            sb.Append(FormatSrtTime(cue.StartMilliseconds))
              .Append(" --> ")
              .Append(FormatSrtTime(cue.EndMilliseconds))
              .Append("\r\n");
            sb.Append(cue.Text).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    private static string FormatSrtTime(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    private static async Task WaitForHealthAsync(HttpClient http, Process server, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (server.HasExited)
            {
                throw new InvalidOperationException($"llama-server.exe exited early with code {server.ExitCode}.");
            }
            try
            {
                using HttpResponseMessage resp = await http.GetAsync("/health", ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("Timed out waiting for llama-server.exe /health.");
    }

    private static int GetFreeTcpPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [GeneratedRegex(@"^(?:\*{0,2})(?:\[(\d+)\]|(\d+)[\.\)\:])(?:\*{0,2})\s+(.+)$", RegexOptions.Compiled)]
    private static partial Regex NumberedCueRegex();
}
