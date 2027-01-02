using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Lowbeam.App;

/// <summary>
/// Names the non-speech sounds in a video, such as music, footsteps, laughter, a groan or a door slam, and adds
/// them to the subtitles as bracketed captions. It uses Google's YAMNet sound-recognition model (Apache 2.0)
/// running privately on this PC. If the model is not installed, subtitles simply come out without sound captions.
/// </summary>
internal static class SoundEventTagger
{
    private const string ModelSha256 = "1510041DCE24A2E9E84EC546807AC408AE496DA6D1ED41BC3CCBA649623F8E19";
    private const double FrameSeconds = 0.48;
    private const double WindowSeconds = 0.96;
    private const int ChunkFrames = 1000;

    /// <summary>One kind of caption: which model classes feed it, how sure the model must be, and how long it must last.</summary>
    private sealed record Rule(string Caption, string[] Classes, double Threshold, double MinSeconds, bool OverSpeech);

    private static readonly Rule[] Rules =
    [
        new("[Music]", ["Music", "Background music", "Theme music", "Soundtrack music"], 0.55, 4.0, false),
        new("[Singing]", ["Singing"], 0.55, 2.0, false),
        new("[Humming]", ["Humming"], 0.55, 1.5, false),
        new("[Whistling]", ["Whistling"], 0.55, 0.9, true),
        new("[Applause]", ["Applause"], 0.5, 1.5, false),
        new("[Cheering]", ["Cheering"], 0.5, 1.5, false),
        new("[Laughter]", ["Laughter", "Belly laugh", "Baby laughter"], 0.50, 0.8, true),
        new("[Giggling]", ["Giggle", "Snicker"], 0.48, 0.8, true),
        new("[Chuckling]", ["Chuckle, chortle"], 0.48, 0.8, true),
        new("[Moaning]", ["Wail, moan"], 0.32, 0.45, true),
        new("[Groaning]", ["Groan"], 0.32, 0.45, true),
        new("[Grunting]", ["Grunt"], 0.36, 0.45, true),
        new("[Whimpering]", ["Whimper"], 0.35, 0.45, true),
        new("[Panting]", ["Pant"], 0.35, 1.2, true),
        new("[Heavy breathing]", ["Breathing"], 0.42, 1.2, true),
        new("[Gasping]", ["Gasp"], 0.42, 0.45, true),
        new("[Sighing]", ["Sigh"], 0.45, 0.45, true),
        new("[Whispering]", ["Whispering"], 0.42, 1.2, true),
        new("[Wheezing]", ["Wheeze"], 0.45, 1.2, true),
        new("[Slapping]", ["Slap, smack", "Whack, thwack"], 0.34, 0.45, true),
        new("[Clapping]", ["Clapping"], 0.45, 0.45, true),
        new("[Finger snapping]", ["Finger snapping"], 0.50, 0.45, true),
        new("[Thumping]", ["Thump, thud"], 0.36, 0.45, true),
        new("[Rubbing]", ["Rub"], 0.45, 1.2, true),
        new("[Scratching]", ["Scratch"], 0.50, 1.2, true),
        new("[Squishing]", ["Squish"], 0.42, 0.45, true),
        new("[Sloshing]", ["Slosh"], 0.48, 1.2, true),
        new("[Splashing]", ["Splash, splatter"], 0.52, 1.2, true),
        new("[Rustling]", ["Rustle"], 0.48, 1.2, true),
        new("[Zipper]", ["Zipper (clothing)"], 0.45, 0.45, true),
        new("[Creaking]", ["Creak"], 0.42, 0.9, true),
        new("[Squeaking]", ["Squeak"], 0.48, 0.9, true),
        new("[Coughing]", ["Cough"], 0.52, 0.45, true),
        new("[Clearing throat]", ["Throat clearing"], 0.50, 0.45, true),
        new("[Sniffing]", ["Sniff"], 0.50, 0.45, true),
        new("[Snoring]", ["Snoring"], 0.50, 1.2, true),
        new("[Chewing]", ["Chewing, mastication", "Biting"], 0.52, 1.2, true),
        new("[Heartbeat]", ["Heart sounds, heartbeat"], 0.52, 1.2, true),
        new("[Crying]", ["Crying, sobbing", "Baby cry, infant cry"], 0.45, 1.2, true),
        new("[Screaming]", ["Screaming"], 0.55, 0.45, true),
        new("[Shouting]", ["Shout", "Yell", "Bellow"], 0.55, 0.8, true),
        new("[Running]", ["Run"], 0.45, 1.2, true),
        new("[Footsteps]", ["Walk, footsteps", "Shuffle"], 0.38, 1.2, true),
        new("[Gunshot]", ["Gunshot, gunfire", "Machine gun"], 0.75, 0.45, true),
        new("[Explosion]", ["Explosion"], 0.75, 0.45, true),
        new("[Door slams]", ["Slam"], 0.65, 0.45, true),
        new("[Knocking]", ["Knock"], 0.6, 0.45, true),
        new("[Doorbell]", ["Doorbell"], 0.5, 0.9, true),
        new("[Phone ringing]", ["Telephone bell ringing"], 0.5, 1.0, true),
        new("[Siren]", ["Siren", "Police car (siren)", "Ambulance (siren)", "Fire engine, fire truck (siren)"], 0.5, 1.5, false),
        new("[Glass breaking]", ["Shatter"], 0.7, 0.45, true),
        new("[Crash]", ["Smash, crash"], 0.7, 0.45, true),
        new("[Thunder]", ["Thunder", "Thunderstorm"], 0.7, 1.0, true),
        new("[Dog barking]", ["Bark"], 0.65, 0.45, true),
        new("[Car horn]", ["Vehicle horn, car horn, honking"], 0.7, 0.45, true)
    ];

    internal static string ComponentFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "Components",
        "SoundTags");

    private static string? ResolveModelFolder()
    {
        string primary = ComponentFolder;
        if (File.Exists(Path.Combine(primary, "yamnet.onnx")) &&
            File.Exists(Path.Combine(primary, "yamnet_class_map.csv")))
        {
            return primary;
        }
        string legacy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PotPlayerStudio",
            "Components",
            "SoundTags");
        if (File.Exists(Path.Combine(legacy, "yamnet.onnx")) &&
            File.Exists(Path.Combine(legacy, "yamnet_class_map.csv")))
        {
            return legacy;
        }
        return null;
    }

    internal static string CedFolder => Path.Combine(
        LowbeamPaths.AppDataRoot,
        "Components",
        "SoundEvents");

    internal static bool IsCedInstalled() =>
        File.Exists(Path.Combine(CedFolder, "ced-base.onnx")) &&
        File.Exists(LowbeamPaths.AudioPython) &&
        File.Exists(LowbeamPaths.CedTaggerScript);

    internal static bool IsInstalled()
    {
        try
        {
            if (IsCedInstalled())
            {
                return true;
            }
            return ResolveModelFolder() is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal sealed record SoundCue(double Start, double End, string Caption, bool OverSpeech);

    /// <summary>Listens to a 16 kHz mono 16-bit wav and returns sound captions, or an empty list when unavailable.</summary>
    internal static List<SoundCue> Tag(string wavePath, CancellationToken cancellationToken)
    {
        if (IsCedInstalled())
        {
            List<SoundCue> ced = TagWithCed(wavePath, cancellationToken);
            if (ced.Count > 0)
            {
                return ced;
            }
        }

        ThreadPriority original = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        try
        {
            // Load our own copy of the engine first; an older one lives in the Windows system folder.
            System.Runtime.InteropServices.NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"), out _);
            return TagCore(wavePath, cancellationToken);
        }
        finally
        {
            Thread.CurrentThread.Priority = original;
        }
    }

    private static List<SoundCue> TagWithCed(string wavePath, CancellationToken cancellationToken)
    {
        List<SoundCue> cues = [];
        try
        {
            string model = Path.Combine(CedFolder, "ced-base.onnx");
            string labels = Path.Combine(CedFolder, "ced_class_map.json");
            System.Diagnostics.ProcessStartInfo psi = new()
            {
                FileName = LowbeamPaths.AudioPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(LowbeamPaths.CedTaggerScript);
            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(wavePath);
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
            if (File.Exists(labels))
            {
                psi.ArgumentList.Add("--labels");
                psi.ArgumentList.Add(labels);
            }

            async Task<(int ExitCode, string Stdout, string Stderr)> RunCedAsync(GpuJobContext? ctx, CancellationToken ct)
            {
                using System.Diagnostics.Process p = new() { StartInfo = psi };
                if (!p.Start())
                {
                    return (-1, string.Empty, "Could not start ced_tagger.py");
                }
                if (ctx is not null) ctx.TrackProcess(p);
                else GpuJobCoordinator.Shared.RegisterProcess(p.Id);

                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
                using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
                {
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                    GpuJobCoordinator.Shared.KillAndUnregister(p.Id);
                });
                try
                {
                    // Drain both stdout and stderr concurrently to prevent Windows 4 KB pipe deadlocks.
                    Task<string> outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
                    Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                    await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                    string stdoutText = await outTask.ConfigureAwait(false);
                    string stderrText = await errTask.ConfigureAwait(false);
                    return (p.ExitCode, stdoutText, stderrText);
                }
                finally
                {
                    if (ctx is not null) ctx.UntrackProcess(p);
                    else GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
                }
            }

            (int exitCode, string stdout, string stderr) = GpuJobCoordinator.Shared.IsCurrentFlowHoldingGate
                ? RunCedAsync(null, cancellationToken).GetAwaiter().GetResult()
                : GpuJobCoordinator.Shared.EnqueueAsync(
                    "Detect sound cues (CED)",
                    Path.GetFileName(wavePath),
                    (ctx, ct) => RunCedAsync(ctx, ct),
                    cancellationToken).GetAwaiter().GetResult();

            cancellationToken.ThrowIfCancellationRequested();
            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    LowbeamLog.JobFailure("SoundEventTagger", $"ced_tagger.py exited {exitCode}", stderrTail: stderr);
                }
                return cues;
            }
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(stdout);
            foreach (System.Text.Json.JsonElement el in doc.RootElement.EnumerateArray())
            {
                double start = el.GetProperty("start_ms").GetDouble() / 1000d;
                double end = el.GetProperty("end_ms").GetDouble() / 1000d;
                string label = el.GetProperty("label").GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(label))
                {
                    bool overSpeech = Rules.Any(r => string.Equals(r.Caption, label, StringComparison.Ordinal) && r.OverSpeech);
                    cues.Add(new SoundCue(start, end, label, overSpeech));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LowbeamLog.JobFailure("SoundEventTagger", "CED sound event tagging failed (falling back cleanly)", ex: ex);
        }
        return cues;
    }

    private static List<SoundCue> TagCore(string wavePath, CancellationToken cancellationToken)
    {
        List<SoundCue> cues = [];
        if (ResolveModelFolder() is not { } modelFolder)
        {
            return cues;
        }

        string modelPath = Path.Combine(modelFolder, "yamnet.onnx");
        if (!HashMatches(modelPath))
        {
            return cues;
        }

        string[] names = ReadClassNames(Path.Combine(modelFolder, "yamnet_class_map.csv"));
        if (names.Length != 521)
        {
            return cues;
        }

        int speechIndex = Array.IndexOf(names, "Speech");
        List<(Rule Rule, int[] Indices)> active = [];
        foreach (Rule rule in Rules)
        {
            int[] indices = rule.Classes.Select(name => Array.IndexOf(names, name)).Where(i => i >= 0).ToArray();
            if (indices.Length > 0)
            {
                active.Add((rule, indices));
            }
        }

        using SessionOptions options = new() { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        using InferenceSession session = new(modelPath, options);

        // Per rule: the frames (by start time) in which it was heard strongly enough.
        Dictionary<Rule, List<int>> hits = active.ToDictionary(item => item.Rule, _ => new List<int>());
        Dictionary<int, double> speechByFrame = [];
        int frameBase = 0;
        foreach (float[] chunk in ReadChunks(wavePath, ChunkFrames * (int)(FrameSeconds * 16000)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk.Length < 15600)
            {
                break;
            }

            DenseTensor<float> input = new(chunk, [chunk.Length]);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(
                [NamedOnnxValue.CreateFromTensor("waveform", input)]);
            Tensor<float> scores = results.First().AsTensor<float>();
            int frames = scores.Dimensions[0];
            for (int frame = 0; frame < frames; frame++)
            {
                int absolute = frameBase + frame;
                double speech = speechIndex >= 0 ? scores[frame, speechIndex] : 0;
                speechByFrame[absolute] = speech;
                foreach ((Rule rule, int[] indices) in active)
                {
                    double best = 0;
                    foreach (int index in indices)
                    {
                        best = Math.Max(best, scores[frame, index]);
                    }

                    // Sounds that are not voices only count where nobody is talking over them.
                    if (best >= rule.Threshold && (rule.OverSpeech || speech < 0.5))
                    {
                        hits[rule].Add(absolute);
                    }
                }
            }

            frameBase += frames;
        }

        foreach ((Rule rule, List<int> frames) in hits)
        {
            int? runStart = null;
            int previous = 0;
            void Close()
            {
                if (runStart is int first)
                {
                    double start = first * FrameSeconds;
                    double end = (previous * FrameSeconds) + WindowSeconds;
                    if (end - start >= rule.MinSeconds)
                    {
                        cues.Add(new SoundCue(start, end, rule.Caption, rule.OverSpeech));
                    }
                }

                runStart = null;
            }

            foreach (int frame in frames)
            {
                // Frames close together (a one-frame gap) belong to the same sound.
                if (runStart is not null && frame - previous > 2)
                {
                    Close();
                }

                runStart ??= frame;
                previous = frame;
            }

            Close();
        }

        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;
    }

    /// <summary>Adds sound captions to speech subtitles, keeping music and ambience out of the way of talking.</summary>
    internal static string MergeIntoSrt(string speechSrt, IReadOnlyList<SoundCue> sounds)
    {
        List<(double Start, double End, string Text)> cues = [];
        foreach (Match block in Regex.Matches(
                     speechSrt.Replace("\r\n", "\n"),
                     @"(?:^|\n)\d+\s*\n(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)[^\n]*\n(.*?)(?=\n\s*\n|\s*$)",
                     RegexOptions.Singleline))
        {
            double start = ToSeconds(block, 1);
            double end = ToSeconds(block, 5);
            string text = block.Groups[9].Value.Trim();
            // A speech cue longer than half a minute is the model looping on noise, not a sentence.
            if (text.Length > 0 && end - start <= 30)
            {
                cues.Add((start, end, text));
            }
        }

        List<(double Start, double End)> speechSpans = cues.Select(c => (c.Start, c.End)).ToList();
        Dictionary<string, double> lastAnnounced = new(StringComparer.Ordinal);
        void Announce(string caption, double start, double end)
        {
            if (lastAnnounced.TryGetValue(caption, out double last) && start - last < 45)
            {
                return;
            }

            lastAnnounced[caption] = start;
            cues.Add((start, Math.Min(end, start + 4.0), caption));
        }

        Dictionary<string, double> lastHumanAnnounced = new(StringComparer.Ordinal);
        foreach (SoundCue sound in sounds.OrderBy(s => s.Start))
        {
            if (sound.OverSpeech)
            {
                if (lastHumanAnnounced.TryGetValue(sound.Caption, out double lastHuman) && sound.Start - lastHuman < 6.0)
                {
                    continue;
                }
                lastHumanAnnounced[sound.Caption] = sound.Start;
                cues.Add((sound.Start, Math.Min(sound.End, sound.Start + 4.0), sound.Caption));
                continue;
            }

            // Music and ambience: only the stretches where nobody is speaking, and only announced when they
            // start: a tag that sits on screen for a whole scene is noise. Same tag is not repeated within 45 s.
            double cursor = sound.Start;
            foreach ((double speechStart, double speechEnd) in speechSpans.OrderBy(s => s.Start))
            {
                if (speechEnd <= cursor || speechStart >= sound.End)
                {
                    continue;
                }

                if (speechStart - cursor >= 2.5)
                {
                    Announce(sound.Caption, cursor, speechStart);
                }

                cursor = Math.Max(cursor, speechEnd);
            }

            if (sound.End - cursor >= 2.5)
            {
                Announce(sound.Caption, cursor, sound.End);
            }
        }

        StringBuilder output = new();
        int number = 1;
        HashSet<string> written = new(StringComparer.Ordinal);
        foreach ((double start, double end, string text) in cues.OrderBy(c => c.Start).ThenBy(c => c.End))
        {
            if (!written.Add(text + '|' + start.ToString("0.0", CultureInfo.InvariantCulture)))
            {
                continue;
            }

            output.Append(number++.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append(Stamp(start)).Append(" --> ").Append(Stamp(Math.Max(end, start + 0.5))).Append('\n')
                .Append(text).Append("\n\n");
        }

        return output.ToString();
    }

    private static double ToSeconds(Match match, int firstGroup)
    {
        double hours = double.Parse(match.Groups[firstGroup].Value, CultureInfo.InvariantCulture);
        double minutes = double.Parse(match.Groups[firstGroup + 1].Value, CultureInfo.InvariantCulture);
        double seconds = double.Parse(match.Groups[firstGroup + 2].Value, CultureInfo.InvariantCulture);
        string fraction = match.Groups[firstGroup + 3].Value;
        double millis = double.Parse("0." + fraction, CultureInfo.InvariantCulture);
        return (hours * 3600) + (minutes * 60) + seconds + millis;
    }

    private static string Stamp(double seconds)
    {
        TimeSpan span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00},{span.Milliseconds:000}");
    }

    private static bool HashMatches(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(ModelSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string[] ReadClassNames(string path)
    {
        List<string> names = [];
        foreach (string line in File.ReadLines(path).Skip(1))
        {
            // index,mid,display_name (display_name is quoted when it contains a comma)
            int first = line.IndexOf(',');
            int second = first < 0 ? -1 : line.IndexOf(',', first + 1);
            if (second < 0)
            {
                continue;
            }

            string name = line[(second + 1)..].Trim();
            if (name.Length >= 2 && name[0] == '"' && name[^1] == '"')
            {
                name = name[1..^1];
            }

            names.Add(name);
        }

        return names.ToArray();
    }

    /// <summary>Reads a 16-bit mono wav as float samples, one chunk at a time so long films stay small in memory.</summary>
    private static IEnumerable<float[]> ReadChunks(string wavePath, int chunkSamples)
    {
        using FileStream stream = File.OpenRead(wavePath);
        using BinaryReader reader = new(stream);
        if (stream.Length < 12)
        {
            yield break;
        }

        reader.ReadBytes(12); // RIFF header
        long dataLength = 0;
        while (stream.Position + 8 <= stream.Length)
        {
            string id = Encoding.ASCII.GetString(reader.ReadBytes(4));
            uint size = reader.ReadUInt32();
            if (id == "data")
            {
                dataLength = size == 0xFFFFFFFF || size == 0 ? stream.Length - stream.Position : Math.Min(size, stream.Length - stream.Position);
                break;
            }

            stream.Position += size + (size & 1);
        }

        long remaining = dataLength / 2;
        byte[] buffer = new byte[chunkSamples * 2];
        while (remaining > 0)
        {
            int want = (int)Math.Min(chunkSamples, remaining);
            int read = reader.Read(buffer, 0, want * 2);
            if (read < 2)
            {
                yield break;
            }

            int samples = read / 2;
            float[] chunk = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                chunk[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            }

            remaining -= samples;
            yield return chunk;
        }
    }
}
