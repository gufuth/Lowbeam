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
    internal const int PriorContextLines = 6;
    internal const int TrailingContextLines = 2;
    private const int SummaryChunkChars = 6_000;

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

    internal static IReadOnlyList<string> ChunkTranscriptForSummary(string transcriptText, int maxChunkChars = SummaryChunkChars)
    {
        if (string.IsNullOrWhiteSpace(transcriptText))
        {
            return [];
        }
        if (transcriptText.Length <= maxChunkChars)
        {
            return [transcriptText.Trim()];
        }
        List<string> chunks = [];
        StringBuilder cur = new(maxChunkChars + 256);
        foreach (string line in transcriptText.Replace("\r\n", "\n").Split('\n'))
        {
            if (cur.Length > 0 && cur.Length + line.Length + 1 > maxChunkChars)
            {
                chunks.Add(cur.ToString().Trim());
                cur.Clear();
            }
            if (line.Length > maxChunkChars)
            {
                for (int off = 0; off < line.Length; off += maxChunkChars)
                {
                    chunks.Add(line.Substring(off, Math.Min(maxChunkChars, line.Length - off)));
                }
            }
            else
            {
                cur.AppendLine(line);
            }
        }
        if (cur.Length > 0)
        {
            chunks.Add(cur.ToString().Trim());
        }
        return chunks;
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

        IReadOnlyList<string> chunks = ChunkTranscriptForSummary(transcriptText);

        return await RunWithLlamaServerAsync(
            "Summarize & chapters (Local AI)",
            mediaName,
            async (http, ctx, jobToken) =>
            {
                static async Task<string> AskAsync(HttpClient client, string system, string user, int maxTokens, CancellationToken ct)
                {
                    var payload = new
                    {
                        model = "local",
                        temperature = 0.2,
                        max_tokens = maxTokens,
                        messages = new[]
                        {
                            new { role = "system", content = system },
                            new { role = "user", content = user }
                        }
                    };
                    using StringContent content = new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                    using HttpResponseMessage response = await client.PostAsync("/v1/chat/completions", content, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    return doc.RootElement
                        .GetProperty("choices")[0]
                        .GetProperty("message")
                        .GetProperty("content")
                        .GetString()?.Trim() ?? string.Empty;
                }

                if (chunks.Count <= 1)
                {
                    ctx.ReportProgress(35, "Summarizing transcript & chapters locally…");
                    string single = await AskAsync(
                        http,
                        "You summarize audio/video transcripts in clear, plain English: 1 brief overview sentence, 3 to 6 concise key takeaways, and a short 'Chapters' list with [mm:ss] timestamps from the transcript.",
                        "Summarize and list chapters for this recording:\n\n" + chunks[0],
                        1024,
                        jobToken).ConfigureAwait(false);
                    ctx.ReportProgress(100, "Done");
                    return string.IsNullOrWhiteSpace(single) ? "No summary generated." : single;
                }

                List<string> partNotes = new(chunks.Count);
                for (int i = 0; i < chunks.Count; i++)
                {
                    jobToken.ThrowIfCancellationRequested();
                    double pct = 15 + (65.0 * (i + 1) / chunks.Count);
                    ctx.ReportProgress(pct, $"Reading part {i + 1} of {chunks.Count}…");
                    string note = await AskAsync(
                        http,
                        "Extract the key points and 2 to 4 timestamped topic shifts ([mm:ss] Topic) from this transcript section in concise plain English.",
                        $"Section {i + 1} of {chunks.Count}:\n\n{chunks[i]}",
                        512,
                        jobToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(note))
                    {
                        partNotes.Add($"Part {i + 1}:\n{note}");
                    }
                }

                // Hierarchical reduce so even multi-hour recordings stay safely inside -c 8192 context.
                List<string> reduced = partNotes;
                while (reduced.Count > 1 && string.Join("\n\n", reduced).Length > 10_000)
                {
                    List<string> nextLevel = [];
                    for (int i = 0; i < reduced.Count; i += 4)
                    {
                        jobToken.ThrowIfCancellationRequested();
                        string group = string.Join("\n\n", reduced.Skip(i).Take(4));
                        string condensed = await AskAsync(
                            http,
                            "Condense these section notes into concise key points while preserving the chronological [mm:ss] timestamps.",
                            group,
                            512,
                            jobToken).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(condensed))
                        {
                            nextLevel.Add(condensed);
                        }
                    }
                    if (nextLevel.Count == 0 || nextLevel.Count >= reduced.Count) break;
                    reduced = nextLevel;
                }

                ctx.ReportProgress(88, "Combining full chapters & summary…");
                string merged = await AskAsync(
                    http,
                    "Combine these section notes into a cohesive plain-English summary: 1 overview sentence, 4 to 6 key bullets, and a clean chronological 'Chapters' list with [mm:ss] timestamps covering the full recording.",
                    string.Join("\n\n", reduced),
                    1200,
                    jobToken).ConfigureAwait(false);
                ctx.ReportProgress(100, "Done");
                return string.IsNullOrWhiteSpace(merged) ? "No summary generated." : merged;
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
                    (IReadOnlyList<string> priorContext, IReadOnlyList<string> trailingContext) =
                        SliceSlidingContext(doc.Cues, offset, count);

                    IReadOnlyList<string> translatedTexts = await TranslateBatchWithFallbackAsync(
                        http, doc.Cues, offset, batch, priorContext, trailingContext, jobToken, preserveEnglish).ConfigureAwait(false);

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
                    Process? server = null;
                    HttpClient? http = null;
                    Task<string>? errTask = null;
                    bool serverHealthy = false;
                    try
                    {
                        // Retry ephemeral port allocation up to 3 times to avoid port-bind TOCTOU races.
                        for (int portTry = 0; portTry < 3 && !serverHealthy; portTry++)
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

                            server = new Process { StartInfo = psi };
                            if (!server.Start())
                            {
                                server.Dispose();
                                server = null;
                                lastFailure = new InvalidOperationException($"Could not start {Path.GetFileName(Path.GetDirectoryName(serverExe))}.");
                                break;
                            }
                            ctx.TrackProcess(server);
                            _ = server.StandardOutput.ReadToEndAsync(CancellationToken.None);
                            errTask = server.StandardError.ReadToEndAsync(CancellationToken.None);

                            ctx.ReportProgress(5, "Starting local Gemma model…");
                            http = new HttpClient
                            {
                                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                                Timeout = TimeSpan.FromMinutes(3)
                            };
                            try
                            {
                                await WaitForHealthAsync(http, server, jobToken).ConfigureAwait(false);
                                serverHealthy = true;
                            }
                            catch (Exception startEx) when (startEx is not OperationCanceledException)
                            {
                                string rawErr = string.Empty;
                                if (server.HasExited && errTask is not null)
                                {
                                    try { rawErr = await errTask.ConfigureAwait(false); } catch { }
                                }
                                bool portRace = rawErr.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                                    || rawErr.Contains("bind", StringComparison.OrdinalIgnoreCase);
                                CleanupLlamaServer(ctx, ref server, ref http);
                                string[] lines = rawErr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                                string errTail = lines.Length > 0 ? " | " + string.Join(" ", lines.TakeLast(3)) : string.Empty;
                                lastFailure = new InvalidOperationException($"{startEx.Message}{errTail}", startEx);
                                if (!portRace)
                                {
                                    break;
                                }
                            }
                        }

                        if (!serverHealthy || http is null)
                        {
                            continue;
                        }

                        // Server is healthy: never fall back to slower Vulkan/CPU backends if a mid-job batch throws.
                        return await work(http, ctx, jobToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        CleanupLlamaServer(ctx, ref server, ref http);
                    }
                }
                throw lastFailure ?? new InvalidOperationException("All local llama-server.exe backends failed to start.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static (IReadOnlyList<string> Prior, IReadOnlyList<string> Trailing) SliceSlidingContext(
        IReadOnlyList<TimedTextCue> allCues, int offset, int count)
    {
        int priorStart = Math.Max(0, offset - PriorContextLines);
        int priorCount = Math.Max(0, offset - priorStart);
        List<string> prior = new(priorCount);
        for (int i = priorStart; i < offset; i++)
        {
            prior.Add(allCues[i].Text.Replace("\r\n", " ").Replace('\n', ' ').Trim());
        }

        int afterStart = Math.Min(allCues.Count, offset + count);
        int afterEnd = Math.Min(allCues.Count, afterStart + TrailingContextLines);
        List<string> trailing = new(afterEnd - afterStart);
        for (int i = afterStart; i < afterEnd; i++)
        {
            trailing.Add(allCues[i].Text.Replace("\r\n", " ").Replace('\n', ' ').Trim());
        }
        return (prior, trailing);
    }

    private static async Task<IReadOnlyList<string>> TranslateBatchWithFallbackAsync(
        HttpClient http,
        IReadOnlyList<TimedTextCue> allCues,
        int batchOffset,
        IReadOnlyList<TimedTextCue> batch,
        IReadOnlyList<string> priorContext,
        IReadOnlyList<string> trailingContext,
        CancellationToken ct,
        bool preserveEnglish = false)
    {
        string raw = await CallChatCompletionAsync(http, batch, priorContext, trailingContext, ct, preserveEnglish).ConfigureAwait(false);
        if (TryParseNumberedTranslations(raw, batch.Count, out List<string> parsed))
        {
            return parsed;
        }

        // Retry in smaller batches of 10 with the same 6+2 sliding context if the model merged or skipped a line.
        if (batch.Count > 10)
        {
            List<string> combined = new(batch.Count);
            for (int i = 0; i < batch.Count; i += 10)
            {
                int subCount = Math.Min(10, batch.Count - i);
                IReadOnlyList<TimedTextCue> sub = batch.Skip(i).Take(subCount).ToList();
                (IReadOnlyList<string> subPrior, IReadOnlyList<string> subTrail) =
                    SliceSlidingContext(allCues, batchOffset + i, subCount);
                string subRaw = await CallChatCompletionAsync(http, sub, subPrior, subTrail, ct, preserveEnglish).ConfigureAwait(false);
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
        IReadOnlyList<string> trailingContext,
        CancellationToken ct,
        bool preserveEnglish = false)
    {
        StringBuilder userPrompt = new();
        userPrompt.AppendLine("Translate each numbered subtitle line below into natural, accurate English.");
        userPrompt.AppendLine("Rules:");
        userPrompt.AppendLine("- Output ONLY the numbered translations in the exact format [1] <English text>, one per line.");
        userPrompt.AppendLine("- Keep the exact count of lines ([1] through [" + batch.Count.ToString(CultureInfo.InvariantCulture) + "]).");
        userPrompt.AppendLine("- Do NOT translate or include the prior or trailing context lines.");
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
        if (trailingContext.Count > 0)
        {
            userPrompt.AppendLine();
            userPrompt.AppendLine("Following context (read-only, do not output):");
            foreach (string line in trailingContext)
            {
                userPrompt.AppendLine("  " + line);
            }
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

    private static void CleanupLlamaServer(GpuJobContext ctx, ref Process? server, ref HttpClient? http)
    {
        http?.Dispose();
        http = null;
        if (server is null)
        {
            return;
        }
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
        server.Dispose();
        server = null;
    }

    private static Dictionary<int, string> ExtractNumberedMap(string output)
    {
        string cleaned = Regex.Replace(output, @"<(?:thought|\|thought\||think)>[\s\S]*?</(?:thought|\|thought\||think)>", string.Empty, RegexOptions.IgnoreCase);
        Dictionary<int, string> map = new();
        int? currentIdx = null;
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
                    currentIdx = idx;
                }
            }
            else if (currentIdx is int activeIdx && !char.IsDigit(line[0]) && map.TryGetValue(activeIdx, out string? existing))
            {
                // Preserve multi-line subtitle continuations while ignoring stray leading-digit lines (e.g. years/stray numbers).
                map[activeIdx] = string.IsNullOrEmpty(existing) ? line : existing + "\n" + line;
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
