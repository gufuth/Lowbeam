using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record LocalTranscriptionRuntimeFile(
    string Path,
    long Bytes,
    string Sha256);

internal sealed record LocalTranscriptionWorkerManifest(
    string EngineId,
    string EngineVersion,
    string ExecutablePath,
    long ExecutableBytes,
    string ExecutableSha256,
    string ModelName,
    string ModelPath,
    long ModelBytes,
    string ModelSha256,
    IReadOnlyList<LocalTranscriptionRuntimeFile> RuntimeFiles);

internal sealed record LocalTranscriptionAdmission(
    bool Ready,
    string Summary,
    LocalTranscriptionWorkerManifest Manifest);

internal sealed record LocalTranscriptionProgress(
    string Stage,
    double Fraction,
    string Detail);

internal enum LocalTranscriptionLanguage
{
    Auto,
    English,
    Spanish,
    French,
    Portuguese,
    Translate
}

internal sealed record LocalTranscriptionOptions(
    LocalTranscriptionLanguage Language = LocalTranscriptionLanguage.Auto,
    bool RelaxedSpeechFiltering = false,
    bool CleanAudio = false,
    string? ResolvedLanguage = null,
    bool SoundCaptions = true,
    bool RemoveMusic = false)
{
    internal string LanguageCode => Language switch
    {
        LocalTranscriptionLanguage.English => "en",
        LocalTranscriptionLanguage.Spanish => "es",
        LocalTranscriptionLanguage.French => "fr",
        LocalTranscriptionLanguage.Portuguese => "pt",
        LocalTranscriptionLanguage.Translate => "translate",
        _ => "auto"
    };

    /// <summary>What whisper is told to listen for. Translate listens in any language.</summary>
    internal string WhisperLanguage => ResolvedLanguage ?? (Language == LocalTranscriptionLanguage.Translate ? "auto" : LanguageCode);

    internal bool TranslateToEnglish => Language == LocalTranscriptionLanguage.Translate;

    internal string LanguageLabel => Language switch
    {
        LocalTranscriptionLanguage.English => "English",
        LocalTranscriptionLanguage.Spanish => "Spanish",
        LocalTranscriptionLanguage.French => "French",
        LocalTranscriptionLanguage.Portuguese => "Portuguese (Brazil)",
        LocalTranscriptionLanguage.Translate => "Translate to English",
        _ => "Auto-detect"
    };
}

internal sealed record LocalTranscriptionResult(
    TimedTextDocument Document,
    bool FromCache,
    string EngineId,
    string EngineVersion,
    string ModelName,
    LocalTranscriptionLanguage Language);

internal sealed record HardToHearTranscriptionResult(
    TimedTextDocument Original,
    TimedTextDocument RelaxedAlternative,
    long RangeStartMilliseconds,
    long RangeEndMilliseconds,
    LocalTranscriptionLanguage Language,
    bool FromCache);

internal interface ILocalTranscriptionWorker
{
    Task RunAsync(
        LocalTranscriptionWorkerManifest manifest,
        string wavePath,
        string outputSrtPath,
        LocalTranscriptionOptions options,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken);
}

internal sealed class WhisperCppTranscriptionWorker : ILocalTranscriptionWorker
{
    private static readonly TimeSpan MaximumRuntime = TimeSpan.FromHours(8);

    public async Task RunAsync(
        LocalTranscriptionWorkerManifest manifest,
        string wavePath,
        string outputSrtPath,
        LocalTranscriptionOptions options,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken)
    {
        string outputPrefix = Path.Combine(
            Path.GetDirectoryName(outputSrtPath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(outputSrtPath));
        ProcessStartInfo startInfo = new()
        {
            FileName = manifest.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(manifest.ExecutablePath) ?? string.Empty
        };
        List<string> arguments =
        [
            "--model", manifest.ModelPath,
            "--file", wavePath,
            "--language", options.WhisperLanguage,
            "--output-srt",
            "--output-file", outputPrefix,
            // One cue per word keeps true timing even when speech detection stitches pieces together;
            // SubtitleCleaner turns the words back into readable captions.
            "--max-len", "1",
            "--split-on-word",
            "--no-prints"
        ];
        if (options.TranslateToEnglish)
        {
            arguments.Add("--translate");
        }

        arguments.Add("--suppress-nst");
        // Speech detection first: whisper only hears the parts with voices, so a music intro or
        // long noise can no longer send it into a loop ("Music playing", "you") that hides
        // the rest of the video. It also fixes caption start times and language detection.
        string? vadModel = FindVoiceDetectionModel(manifest);
        if (vadModel is not null)
        {
            arguments.Add("--vad");
            arguments.Add("--vad-model");
            arguments.Add(vadModel);
            if (options.RelaxedSpeechFiltering)
            {
                // "Catch quiet speech". Measured 21 Nov (drafts\lowbeam\opus_subtitles\measurements.md): the old
                // relaxed path (no speech detection, --no-speech-thold 0.90, context kept) invented 137 words over
                // 100 s of music-only audio and looped. Keeping detection on but hearing softer speech, with longer
                // padding so word edges are not clipped, kept invented words near zero. Paired with the voices-only
                // sound (see GenerateAsync) it doubled the words caught under music (32% to 62%).
                arguments.AddRange(
                [
                    "--vad-threshold", "0.35",
                    "--vad-speech-pad-ms", "200",
                    "--vad-min-silence-duration-ms", "400",
                    "--vad-max-speech-duration-s", "30"
                ]);
            }
        }

        arguments.Add("--max-context");
        arguments.Add("0");
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("The admitted local transcription worker could not start.");
        }

        LowerPriority(process);

        progress?.Report(new("transcribing", 0.25, $"{manifest.ModelName} is running entirely on this PC"));
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeout = new(MaximumRuntime);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Local transcription exceeded its eight-hour safety bound.");
            }
            throw;
        }

        string stderr = await standardError;
        _ = await standardOutput;
        if (process.ExitCode != 0 || !File.Exists(outputSrtPath))
        {
            string detail = stderr.Trim();
            if (detail.Length > 320)
            {
                detail = detail[..320];
            }
            throw new InvalidDataException(string.IsNullOrWhiteSpace(detail)
                ? "The admitted local transcription worker did not produce timed text."
                : $"Local transcription failed: {detail}");
        }
    }

    /// <summary>The small Silero speech-detection model, if this PC has it. Without it captions still run the old way.</summary>
    internal static string? FindVoiceDetectionModel(LocalTranscriptionWorkerManifest manifest)
    {
        try
        {
            string modelDirectory = Path.GetDirectoryName(manifest.ModelPath) ?? string.Empty;
            string beside = Path.Combine(modelDirectory, "ggml-silero-vad.bin");
            if (File.Exists(beside))
            {
                return beside;
            }

            string? exeDirectory = Path.GetDirectoryName(manifest.ExecutablePath);
            for (DirectoryInfo? directory = exeDirectory is null ? null : new DirectoryInfo(exeDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                string bundled = Path.Combine(directory.FullName, "source", "models", "for-tests-silero-v6.2.0-ggml.bin");
                if (File.Exists(bundled))
                {
                    return bundled;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return null;
    }

    /// <summary>Background work must never steal time from the video that is playing.</summary>
    internal static void LowerPriority(Process process)
    {
        // BelowNormal, not Idle: at Idle the worker got starved while the video played and the captions
        // fell behind the viewer, which looked like subtitles dying out late in a film.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void TryKill(Process process)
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
    }
}

internal static class LocalTranscriptionWorkerValidator
{
    internal static LocalTranscriptionAdmission Validate(LocalTranscriptionWorkerManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.EngineId) ||
            string.IsNullOrWhiteSpace(manifest.EngineVersion) ||
            string.IsNullOrWhiteSpace(manifest.ModelName))
        {
            return new(false, "The local transcription manifest is incomplete.", manifest);
        }

        string? executableFailure = ValidateFile(
            manifest.ExecutablePath,
            manifest.ExecutableBytes,
            manifest.ExecutableSha256,
            "worker");
        if (executableFailure is not null)
        {
            return new(false, executableFailure, manifest);
        }

        string? modelFailure = ValidateFile(
            manifest.ModelPath,
            manifest.ModelBytes,
            manifest.ModelSha256,
            "model");
        if (modelFailure is not null)
        {
            return new(false, modelFailure, manifest);
        }

        if (manifest.RuntimeFiles is null)
        {
            return new(false, "The local transcription runtime manifest is incomplete.", manifest);
        }
        foreach (LocalTranscriptionRuntimeFile runtimeFile in manifest.RuntimeFiles)
        {
            string? runtimeFailure = ValidateFile(
                runtimeFile.Path,
                runtimeFile.Bytes,
                runtimeFile.Sha256,
                $"runtime file {Path.GetFileName(runtimeFile.Path)}");
            if (runtimeFailure is not null)
            {
                return new(false, runtimeFailure, manifest);
            }
        }

        return new(true, $"{manifest.EngineId} {manifest.EngineVersion} with {manifest.ModelName} verified", manifest);
    }

    private static string? ValidateFile(string path, long expectedBytes, string expectedHash, string role)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || expectedBytes <= 0 ||
                expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
            {
                return $"The local transcription {role} manifest is invalid.";
            }

            FileInfo file = new(Path.GetFullPath(path));
            if (!file.Exists)
            {
                return $"The local transcription {role} is missing.";
            }
            if (file.Length != expectedBytes)
            {
                return $"The local transcription {role} changed size.";
            }

            string actualHash = HashCache.Sha256(file.FullName);
            return actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"The local transcription {role} failed verification.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            return $"The local transcription {role} could not be verified: {exception.Message}";
        }
    }
}

internal sealed class LocalTranscriptionService
{
    // 3: older caches could hold transcripts with silent holes from a failed stretch; start clean.
    private const int SchemaVersion = 3;
    private const long HardToHearContextMilliseconds = 3_000;
    private const long MaximumHardToHearRangeMilliseconds = 10 * 60 * 1_000;
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromHours(2);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _cacheRoot;
    private readonly FfmpegRuntimeValidation _ffmpeg;
    private readonly LocalTranscriptionWorkerManifest _manifest;
    private readonly ILocalTranscriptionWorker _worker;

    /// <summary>Where the viewer is now (ms). When set, the next stretch to write is the one they are watching.</summary>
    internal Func<long>? ViewerPositionMilliseconds { get; set; }

    internal LocalTranscriptionService(
        string cacheRoot,
        FfmpegRuntimeValidation ffmpeg,
        LocalTranscriptionWorkerManifest manifest,
        ILocalTranscriptionWorker worker)
    {
        _cacheRoot = Path.GetFullPath(cacheRoot);
        _ffmpeg = ffmpeg;
        _manifest = manifest;
        _worker = worker;
    }

    internal async Task<LocalTranscriptionResult> GenerateAsync(
        string mediaPath,
        IProgress<LocalTranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await GenerateAsync(mediaPath, new LocalTranscriptionOptions(), progress, cancellationToken);

    internal async Task<LocalTranscriptionResult> GenerateAsync(
        string mediaPath,
        LocalTranscriptionOptions options,
        IProgress<LocalTranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        Action<string>? onPartial = null,
        long startMilliseconds = 0,
        bool refresh = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_ffmpeg.Ready)
        {
            throw new InvalidOperationException(_ffmpeg.Summary);
        }

        // Measured 15 Nov: Whisper large-v3-turbo cannot translate (it prints the original language as one
        // giant cue). The small model can, so Translate uses it when it is installed.
        if (options.TranslateToEnglish && !_manifest.ModelPath.EndsWith("ggml-small.bin", StringComparison.OrdinalIgnoreCase))
        {
            string smallPath = Path.Combine(Path.GetDirectoryName(_manifest.ModelPath) ?? string.Empty, "ggml-small.bin");
            if (File.Exists(smallPath))
            {
                LocalTranscriptionWorkerManifest small = LocalTranscriptionRuntimeStore.BuildManifest(
                    _manifest.EngineVersion,
                    _manifest.ExecutablePath,
                    "Whisper small · multilingual (translate)",
                    smallPath);
                LocalTranscriptionService translator = new(_cacheRoot, _ffmpeg, small, _worker);
                return await translator.GenerateAsync(mediaPath, options, progress, cancellationToken, onPartial, startMilliseconds, refresh);
            }
        }

        LocalTranscriptionAdmission admission = LocalTranscriptionWorkerValidator.Validate(_manifest);
        if (!admission.Ready)
        {
            throw new InvalidOperationException(admission.Summary);
        }

        string fullMediaPath = Path.GetFullPath(mediaPath);
        FileInfo media = new(fullMediaPath);
        if (!media.Exists || media.Length <= 0)
        {
            throw new FileNotFoundException("The media selected for transcription was not found.", fullMediaPath);
        }

        string cacheKey = CreateCacheKey(media, options);
        string cacheDirectory = Path.Combine(_cacheRoot, "Cache", cacheKey);
        string transcriptPath = Path.Combine(cacheDirectory, "transcript.srt");
        string manifestPath = Path.Combine(cacheDirectory, "transcript.json");
        TranscriptionCacheManifest? cached = refresh ? null : TryReadCache(manifestPath, transcriptPath, media, options);
        if (cached is not null)
        {
            progress?.Report(new("ready", 1, "Verified local transcript cache reused"));
            return ToResult(transcriptPath, fromCache: true, options.Language);
        }

        string jobId = Guid.NewGuid().ToString("N");
        string jobDirectory = Path.Combine(_cacheRoot, "Jobs", jobId);
        string wavePath = Path.Combine(jobDirectory, "audio.wav");
        string workerOutputPath = Path.Combine(jobDirectory, "transcript.srt");
        Directory.CreateDirectory(jobDirectory);
        try
        {
            progress?.Report(new("audio", 0.05, "Preparing private local audio"));
            await ExtractAudioAsync(fullMediaPath, wavePath, cancellationToken, cleanVoices: options.CleanAudio);
            cancellationToken.ThrowIfCancellationRequested();

            // "Catch quiet speech" also listens to the voices alone: that was the single biggest gain measured
            // (words caught under music 32% to 64% with normal detection; with the softer detection above, 62% and
            // about a third more uncertain words on clear speech).
            if (options.RemoveMusic || options.RelaxedSpeechFiltering)
            {
                // Listen to the voices alone. Any problem here (tool missing, graphics card busy, a very long
                // film) quietly keeps the normal sound, so subtitles still get written.
                progress?.Report(new("audio", 0.1, "Taking the music out first"));
                double audioSeconds = Math.Max(0, (new FileInfo(wavePath).Length - 44) / 32_000d);
                // If Music off already split this video, reuse those voices instead of splitting it a second time.
                string? cachedVoice = EnhanceCopyService.MusicOffCachedVoice(fullMediaPath);
                string? voiceOnly = cachedVoice ?? await EnhanceCopyService.SeparateVoiceForSubtitlesAsync(
                    fullMediaPath, audioSeconds, jobDirectory, cancellationToken);
                if (voiceOnly is not null)
                {
                    string voiceWave = Path.Combine(jobDirectory, "voice16k.wav");
                    await ExtractAudioAsync(voiceOnly, voiceWave, cancellationToken, plainMix: true);
                    File.Move(voiceWave, wavePath, overwrite: true);
                    if (cachedVoice is null)
                    {
                        TryDeleteFile(voiceOnly);
                    }
                }
            }

            // Translate listens in any language, so settle that once. Auto settles it per chunk below,
            // which is what lets a film that switches between English and Spanish keep both right.
            LocalTranscriptionOptions workerOptions = options;
            if (options.Language == LocalTranscriptionLanguage.Translate)
            {
                progress?.Report(new("detecting", 0.15, "Listening for the spoken language"));
                string? heard = await DetectSpokenLanguageAsync(wavePath, jobDirectory, cancellationToken);
                if (heard is not null)
                {
                    workerOptions = options with { ResolvedLanguage = heard };
                    progress?.Report(new("detected", 0.19, $"Heard {LanguageName(heard)}"));
                }
            }

            string livePath = Path.Combine(_cacheRoot, "Live", cacheKey + ".srt");
            int failedStretches = await TranscribeInChunksAsync(
                wavePath, jobDirectory, workerOutputPath, workerOptions, options.Language == LocalTranscriptionLanguage.Auto,
                progress, cancellationToken, onPartial, livePath, startMilliseconds);
            cancellationToken.ThrowIfCancellationRequested();

            if (options.SoundCaptions && SoundEventTagger.IsInstalled())
            {
                progress?.Report(new("sounds", 0.8, "Listening for music and other sounds"));
                try
                {
                    // Sound effects live in every speaker, so this pass hears the full mix, not just the centre.
                    string eventsPath = Path.Combine(jobDirectory, "events.wav");
                    await ExtractAudioAsync(fullMediaPath, eventsPath, cancellationToken, plainMix: true);
                    List<SoundEventTagger.SoundCue> sounds = await Task.Run(
                        () => SoundEventTagger.Tag(eventsPath, cancellationToken),
                        cancellationToken);
                    if (sounds.Count > 0)
                    {
                        string merged = SoundEventTagger.MergeIntoSrt(File.ReadAllText(workerOutputPath), sounds);
                        if (merged.Length > 0)
                        {
                            File.WriteAllText(workerOutputPath, merged, new UTF8Encoding(false));
                        }
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Sound captions are a bonus; the speech subtitles stand without them.
                }
            }

            progress?.Report(new("validating", 0.9, "Validating generated timed text"));
            TimedTextDocument generated = LoadWorkerOutputOrUnclear(workerOutputPath, 0, 1_000);
            if (generated.Format != TimedTextFormat.SubRip)
            {
                throw new InvalidDataException("The local transcription worker did not produce SRT timed text.");
            }

            Directory.CreateDirectory(cacheDirectory);
            string temporaryTranscriptPath = transcriptPath + $".tmp.{jobId}";
            File.Copy(workerOutputPath, temporaryTranscriptPath, overwrite: true);
            File.Move(temporaryTranscriptPath, transcriptPath, overwrite: true);

            FileInfo output = new(transcriptPath);
            TranscriptionCacheManifest cacheManifest = new(
                SchemaVersion,
                fullMediaPath,
                media.Length,
                media.LastWriteTimeUtc.Ticks,
                _manifest.EngineId,
                _manifest.EngineVersion,
                _manifest.ModelName,
                _manifest.ModelSha256,
                options.LanguageCode,
                options.RelaxedSpeechFiltering,
                output.Length,
                HashFile(transcriptPath),
                DateTimeOffset.UtcNow);
            if (failedStretches == 0)
            {
                WriteManifestAtomically(manifestPath, cacheManifest);
            }
            else
            {
                // A stretch of the film could not be heard even after a second try. Show what we have,
                // but do not remember it as finished: the next run starts that stretch over.
                TryDeleteFile(manifestPath);
            }

            if (onPartial is not null)
            {
                // The live file the player already shows becomes the finished transcript, and the
                // player is told once more so the last stretch is never left out of what is on screen.
                Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                File.Copy(transcriptPath, livePath, overwrite: true);
                onPartial(livePath);
            }

            progress?.Report(new("ready", 1, "Local transcript ready"));
            return ToResult(transcriptPath, fromCache: false, options.Language);
        }
        finally
        {
            TryDeleteDirectory(jobDirectory);
        }
    }

    /// <returns>How many stretches of the film still had no captions after a second try.</returns>
    private async Task<int> TranscribeInChunksAsync(
        string wavePath,
        string jobDirectory,
        string finalSrtPath,
        LocalTranscriptionOptions options,
        bool detectPerChunk,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken,
        Action<string>? onPartial,
        string livePath,
        long startMilliseconds)
    {
        // 16 kHz mono 16-bit: 32,000 bytes a second after a 44-byte header.
        double total = Math.Max(0, (new FileInfo(wavePath).Length - 44) / 32_000d);
        double from = Math.Clamp(startMilliseconds / 1_000d, 0, Math.Max(0, total - 1));
        if (total - from < 5)
        {
            from = 0;
        }

        // Where the viewer is first, in a short first piece so captions appear within seconds; then on
        // to the end; then back to the start for whatever was skipped.
        List<(double Start, double Length)> plan = [];
        double position = from;
        double size = 90;
        while (position < total - 0.5)
        {
            double length = Math.Min(size, total - position);
            if (total - (position + length) < 20)
            {
                length = total - position;
            }

            plan.Add((position, length));
            position += length;
            size = 300;
        }

        position = 0;
        while (position < from - 0.5)
        {
            double length = Math.Min(300, from - position);
            if (from - (position + length) < 20)
            {
                length = from - position;
            }

            plan.Add((position, length));
            position += length;
        }

        if (plan.Count == 0)
        {
            plan.Add((0, Math.Max(total, 1)));
        }

        List<(string Srt, double Offset)> done = [];
        string? language = options.ResolvedLanguage;
        Exception? lastFailure = null;
        double covered = 0;
        List<int> pending = Enumerable.Range(0, plan.Count).ToList();
        int finished = 0;
        int failedStretches = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Follow the viewer: if they have played ahead of the next planned stretch (or skipped around),
            // do the stretch they are in, or the next one after it, before going back for earlier ones.
            int pick = 0;
            long? viewerMs = ViewerPositionMilliseconds?.Invoke();
            if (viewerMs is long viewer && viewer >= 0)
            {
                double viewerSeconds = viewer / 1_000d;
                int ahead = pending.FindIndex(index => plan[index].Start + plan[index].Length > viewerSeconds);
                pick = ahead >= 0 ? ahead : 0;
            }

            int i = pending[pick];
            pending.RemoveAt(pick);
            finished++;
            (double start, double length) = plan[i];
            string chunkWave = Path.Combine(jobDirectory, $"chunk{i}.wav");
            string chunkSrt = Path.Combine(jobDirectory, $"chunk{i}.srt");
            bool heardThisStretch = false;
            for (int attempt = 0; attempt < 2 && !heardThisStretch; attempt++)
            {
                try
                {
                    await CutWaveAsync(wavePath, chunkWave, start, length, cancellationToken);
                    LocalTranscriptionOptions chunkOptions = options;
                    if (detectPerChunk)
                    {
                        string? heard = await DetectSpokenLanguageAsync(chunkWave, jobDirectory, cancellationToken);
                        language = heard ?? language;
                        chunkOptions = options with { ResolvedLanguage = language };
                    }

                    await _worker.RunAsync(_manifest, chunkWave, chunkSrt, chunkOptions, null, cancellationToken);
                    done.Add((SubtitleCleaner.Clean(File.ReadAllText(chunkSrt)), start));
                    heardThisStretch = true;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // One bad stretch (a failed cut, a worker that would not start or hung) must not cost
                    // the rest of the film its captions. It gets one more try before it is given up on.
                    lastFailure = exception;
                }
                finally
                {
                    TryDeleteFile(chunkWave);
                    TryDeleteFile(chunkSrt);
                }
            }

            if (!heardThisStretch)
            {
                failedStretches++;
            }

            covered += length;
            string joined = SubtitleCleaner.Join(done);
            if (joined.Length > 0)
            {
                WriteTextAtomically(finalSrtPath, joined);
                if (onPartial is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                    WriteTextAtomically(livePath, joined);
                    onPartial(livePath);
                }
            }

            progress?.Report(new(
                "transcribing",
                0.2 + (0.6 * covered / Math.Max(total, 1)),
                $"Subtitles written for {FormatClock(covered)} of {FormatClock(total)}"));
        }

        if (done.Count == 0 || !File.Exists(finalSrtPath))
        {
            throw new InvalidDataException(lastFailure is null
                ? "The admitted local transcription worker did not produce timed text."
                : $"Local transcription failed: {lastFailure.Message}");
        }

        return failedStretches;
    }

    private async Task CutWaveAsync(string source, string target, double startSeconds, double lengthSeconds, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = _ffmpeg.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _ffmpeg.Root
        };
        foreach (string argument in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
            "-ss", startSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", lengthSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", source, "-c", "copy", target
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = startInfo };
        process.Start();
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0 || !File.Exists(target))
        {
            throw new InvalidDataException($"Could not cut the audio for transcription: {(await error).Trim()}");
        }
    }

    private static void WriteTextAtomically(string path, string text)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string FormatClock(double seconds)
    {
        TimeSpan t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    internal async Task<HardToHearTranscriptionResult> GenerateHardToHearRangeAsync(
        string mediaPath,
        long rangeStartMilliseconds,
        long rangeEndMilliseconds,
        LocalTranscriptionLanguage language,
        IProgress<LocalTranscriptionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (rangeStartMilliseconds < 0 || rangeEndMilliseconds <= rangeStartMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeEndMilliseconds), "The selected speech range is invalid.");
        }
        if (rangeEndMilliseconds - rangeStartMilliseconds > MaximumHardToHearRangeMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeEndMilliseconds), "Hard-to-hear review supports ranges up to ten minutes.");
        }
        if (!_ffmpeg.Ready)
        {
            throw new InvalidOperationException(_ffmpeg.Summary);
        }
        LocalTranscriptionAdmission admission = LocalTranscriptionWorkerValidator.Validate(_manifest);
        if (!admission.Ready)
        {
            throw new InvalidOperationException(admission.Summary);
        }

        string fullMediaPath = Path.GetFullPath(mediaPath);
        FileInfo media = new(fullMediaPath);
        if (!media.Exists || media.Length <= 0)
        {
            throw new FileNotFoundException("The media selected for transcription was not found.", fullMediaPath);
        }

        LocalTranscriptionOptions originalOptions = new(language, RelaxedSpeechFiltering: false);
        LocalTranscriptionOptions relaxedOptions = new(language, RelaxedSpeechFiltering: true);
        string reviewKey = CreateRangeReviewKey(media, rangeStartMilliseconds, rangeEndMilliseconds, originalOptions);
        string reviewDirectory = Path.Combine(_cacheRoot, "HardToHear", reviewKey);
        string originalPath = Path.Combine(reviewDirectory, "original.srt");
        string relaxedPath = Path.Combine(reviewDirectory, "relaxed-alternative.srt");
        string reviewManifestPath = Path.Combine(reviewDirectory, "review.json");
        HardToHearCacheManifest? cached = TryReadHardToHearCache(
            reviewManifestPath,
            originalPath,
            relaxedPath,
            media,
            rangeStartMilliseconds,
            rangeEndMilliseconds,
            originalOptions);
        if (cached is not null)
        {
            progress?.Report(new("ready", 1, "Verified hard-to-hear review reused"));
            return new(
                TimedTextService.Load(originalPath),
                TimedTextService.Load(relaxedPath),
                rangeStartMilliseconds,
                rangeEndMilliseconds,
                language,
                FromCache: true);
        }

        long contextStart = Math.Max(0, rangeStartMilliseconds - HardToHearContextMilliseconds);
        long contextEnd = checked(rangeEndMilliseconds + HardToHearContextMilliseconds);
        string jobId = Guid.NewGuid().ToString("N");
        string jobDirectory = Path.Combine(_cacheRoot, "Jobs", jobId);
        string wavePath = Path.Combine(jobDirectory, "original-range-with-context.wav");
        string originalWorkerPath = Path.Combine(jobDirectory, "original.srt");
        string relaxedWorkerPath = Path.Combine(jobDirectory, "relaxed.srt");
        Directory.CreateDirectory(jobDirectory);
        try
        {
            progress?.Report(new("audio", 0.05, "Preparing the original selected audio with nearby context"));
            await ExtractAudioAsync(
                fullMediaPath,
                wavePath,
                cancellationToken,
                contextStart,
                contextEnd - contextStart);

            progress?.Report(new("original", 0.2, "Transcribing the original audio first"));
            await _worker.RunAsync(
                _manifest,
                wavePath,
                originalWorkerPath,
                originalOptions,
                progress,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new("relaxed", 0.55, "Retrying the same audio with speech skipping relaxed"));
            await _worker.RunAsync(
                _manifest,
                wavePath,
                relaxedWorkerPath,
                relaxedOptions,
                progress,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new("validating", 0.9, "Keeping both alternatives for review"));
            long contextDuration = Math.Max(1_000, contextEnd - contextStart);
            TimedTextDocument originalWorker = LoadWorkerOutputOrUnclear(
                originalWorkerPath,
                0,
                contextDuration);
            TimedTextDocument relaxedWorker = LoadWorkerOutputOrUnclear(
                relaxedWorkerPath,
                0,
                contextDuration);
            Directory.CreateDirectory(reviewDirectory);
            WriteRangeResult(originalPath, originalWorker, contextStart, rangeStartMilliseconds, rangeEndMilliseconds);
            WriteRangeResult(relaxedPath, relaxedWorker, contextStart, rangeStartMilliseconds, rangeEndMilliseconds);

            HardToHearCacheManifest reviewManifest = new(
                SchemaVersion,
                fullMediaPath,
                media.Length,
                media.LastWriteTimeUtc.Ticks,
                _manifest.EngineId,
                _manifest.EngineVersion,
                _manifest.ModelSha256,
                originalOptions.LanguageCode,
                rangeStartMilliseconds,
                rangeEndMilliseconds,
                HashFile(originalPath),
                HashFile(relaxedPath),
                DateTimeOffset.UtcNow);
            WriteHardToHearManifestAtomically(reviewManifestPath, reviewManifest);
            progress?.Report(new("ready", 1, "Original and relaxed alternatives are ready for review"));
            return new(
                TimedTextService.Load(originalPath),
                TimedTextService.Load(relaxedPath),
                rangeStartMilliseconds,
                rangeEndMilliseconds,
                language,
                FromCache: false);
        }
        finally
        {
            TryDeleteDirectory(jobDirectory);
        }
    }

    /// <summary>English name for a whisper language code ("es" becomes "Spanish").</summary>
    internal static string LanguageName(string code)
    {
        try
        {
            return CultureInfo.GetCultureInfo(code).EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return code.ToUpperInvariant();
        }
    }

    /// <summary>
    /// Asks whisper which language is spoken, on several 30-second stretches spread through the video,
    /// and goes with the language the confident ones agree on. Music or silence in one stretch cannot
    /// decide it. Returns null when nothing was confident, and the caller falls back to plain auto.
    /// </summary>
    private async Task<string?> DetectSpokenLanguageAsync(string wavePath, string jobDirectory, CancellationToken cancellationToken)
    {
        try
        {
            double seconds = Math.Max(0, (new FileInfo(wavePath).Length - 44) / 32_000d);
            double[] starts = seconds <= 40
                ? [0]
                : [seconds * 0.10, seconds * 0.33, seconds * 0.57, seconds * 0.80];
            Dictionary<string, double> score = [];
            string slice = Path.Combine(jobDirectory, "detect.wav");
            foreach (double start in starts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = await RunCapturedAsync(
                    _ffmpeg.FfmpegPath,
                    ["-nostdin", "-hide_banner", "-loglevel", "error", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture),
                        "-t", "30", "-i", wavePath, "-c:a", "pcm_s16le", "-y", slice],
                    _ffmpeg.Root,
                    TimeSpan.FromMinutes(2),
                    cancellationToken);
                if (!File.Exists(slice))
                {
                    continue;
                }

                string output = await RunCapturedAsync(
                    _manifest.ExecutablePath,
                    ["--model", _manifest.ModelPath, "--file", slice, "--detect-language"],
                    Path.GetDirectoryName(_manifest.ExecutablePath) ?? string.Empty,
                    TimeSpan.FromMinutes(5),
                    cancellationToken);
                System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                    output, @"auto-detected language:\s*([a-z]{2,3})\s*\(p\s*=\s*([0-9.]+)\)");
                if (match.Success &&
                    double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) &&
                    p >= 0.5)
                {
                    string code = match.Groups[1].Value;
                    score[code] = score.GetValueOrDefault(code) + p;
                }
            }

            return score.Count == 0 ? null : score.MaxBy(pair => pair.Value).Key;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Detection is a helper; plain auto-detect still works without it.
            return null;
        }
    }

    private static async Task<string> RunCapturedAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan limit,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = startInfo };
        if (!process.Start())
        {
            return string.Empty;
        }

        WhisperCppTranscriptionWorker.LowerPriority(process);

        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeout = new(limit);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return string.Empty;
        }

        return await standardOutput + "\n" + await standardError;
    }

    private async Task<bool> HasSurroundAudioAsync(string mediaPath, CancellationToken cancellationToken)
    {
        try
        {
            string text = await RunCapturedAsync(
                _ffmpeg.FfmpegPath,
                ["-nostdin", "-hide_banner", "-i", mediaPath],
                _ffmpeg.Root,
                TimeSpan.FromSeconds(30),
                cancellationToken);
            return System.Text.RegularExpressions.Regex.IsMatch(
                text, @"Audio:[^\r\n]*?,\s*(5\.1|6\.1|7\.1)");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ExtractAudioAsync(
        string mediaPath,
        string wavePath,
        CancellationToken cancellationToken,
        long? startMilliseconds = null,
        long? durationMilliseconds = null,
        bool cleanVoices = false,
        bool plainMix = false)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = _ffmpeg.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _ffmpeg.Root
        };
        List<string> arguments =
        [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file,pipe,crypto,data",
            "-i", mediaPath
        ];
        if (startMilliseconds is long start)
        {
            arguments.Add("-ss");
            arguments.Add((start / 1_000d).ToString("0.###", CultureInfo.InvariantCulture));
        }
        if (durationMilliseconds is long duration)
        {
            arguments.Add("-t");
            arguments.Add((duration / 1_000d).ToString("0.###", CultureInfo.InvariantCulture));
        }
        arguments.AddRange(
        [
            "-map", "0:a:0",
            "-vn", "-sn", "-dn"
        ]);
        // Films keep the talking in the centre speaker; the other speakers carry music and effects.
        // Listening mostly to the centre gives the speech model far less to be confused by.
        List<string> chain = [];
        if (!plainMix && await HasSurroundAudioAsync(mediaPath, cancellationToken))
        {
            chain.Add("pan=mono|c0=1.0*c2+0.2*c0+0.2*c1");
        }

        // Measured 11 Nov on a quiet phone clip: every loudness-levelling step (dynaudnorm) made the speech
        // filter find NO speech, while the untouched audio found the most. So the speech model gets the
        // original sound; Voices only changes what you hear, never what the subtitles are built from.

        if (chain.Count > 0)
        {
            arguments.AddRange(["-af", string.Join(',', chain)]);
        }
        arguments.AddRange(
        [
            "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le",
            "-y", wavePath
        ]);
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("The local audio preparation worker could not start.");
        }

        WhisperCppTranscriptionWorker.LowerPriority(process);

        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeout = new(ExtractionTimeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Local audio preparation exceeded its two-hour bound.");
            }
            throw;
        }

        string stderr = await standardError;
        _ = await standardOutput;
        if (process.ExitCode != 0 || !File.Exists(wavePath) || new FileInfo(wavePath).Length < 44)
        {
            string detail = stderr.Trim();
            if (detail.Length > 240)
            {
                detail = detail[..240];
            }
            throw new InvalidDataException(string.IsNullOrWhiteSpace(detail)
                ? "The selected media has no readable audio track."
                : $"Local audio preparation failed: {detail}");
        }
    }

    private static TimedTextDocument LoadWorkerOutputOrUnclear(
        string workerOutputPath,
        long startMilliseconds,
        long endMilliseconds)
    {
        try
        {
            return TimedTextService.Load(workerOutputPath);
        }
        catch (InvalidDataException)
        {
            TimedTextService.WriteSubRip(
                workerOutputPath,
                [new TimedTextCue(
                    1,
                    Math.Max(0, startMilliseconds),
                    Math.Max(startMilliseconds + 1, endMilliseconds),
                    "[unclear or inaudible]")]);
            return TimedTextService.Load(workerOutputPath);
        }
    }

    private TranscriptionCacheManifest? TryReadCache(
        string manifestPath,
        string transcriptPath,
        FileInfo media,
        LocalTranscriptionOptions options)
    {
        try
        {
            if (!File.Exists(manifestPath) || !File.Exists(transcriptPath))
            {
                return null;
            }

            TranscriptionCacheManifest? manifest = JsonSerializer.Deserialize<TranscriptionCacheManifest>(
                File.ReadAllText(manifestPath),
                JsonOptions);
            FileInfo transcript = new(transcriptPath);
            bool valid = manifest is
            {
                SchemaVersion: SchemaVersion,
                TranscriptBytes: > 0
            } &&
                manifest.MediaPath.Equals(media.FullName, StringComparison.OrdinalIgnoreCase) &&
                manifest.MediaBytes == media.Length &&
                manifest.MediaLastWriteUtcTicks == media.LastWriteTimeUtc.Ticks &&
                manifest.EngineId.Equals(_manifest.EngineId, StringComparison.Ordinal) &&
                manifest.EngineVersion.Equals(_manifest.EngineVersion, StringComparison.Ordinal) &&
                manifest.ModelSha256.Equals(_manifest.ModelSha256, StringComparison.OrdinalIgnoreCase) &&
                manifest.LanguageCode.Equals(options.LanguageCode, StringComparison.Ordinal) &&
                manifest.RelaxedSpeechFiltering == options.RelaxedSpeechFiltering &&
                transcript.Length == manifest.TranscriptBytes &&
                HashFile(transcriptPath).Equals(manifest.TranscriptSha256, StringComparison.OrdinalIgnoreCase);
            if (!valid)
            {
                return null;
            }

            _ = TimedTextService.Load(transcriptPath);
            return manifest;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
                InvalidDataException or NotSupportedException or NullReferenceException)
        {
            return null;
        }
    }

    private LocalTranscriptionResult ToResult(
        string transcriptPath,
        bool fromCache,
        LocalTranscriptionLanguage language) => new(
        TimedTextService.Load(transcriptPath),
        fromCache,
        _manifest.EngineId,
        _manifest.EngineVersion,
        _manifest.ModelName,
        language);

    private string CreateCacheKey(FileInfo media, LocalTranscriptionOptions options)
    {
        List<string> parts =
        [
            media.FullName.ToUpperInvariant(),
            media.Length.ToString(CultureInfo.InvariantCulture),
            media.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
            _manifest.EngineId,
            _manifest.EngineVersion,
            _manifest.ModelSha256.ToUpperInvariant(),
            options.LanguageCode,
            options.RelaxedSpeechFiltering.ToString(CultureInfo.InvariantCulture),
            "mono-16khz-s16-v3-vad-detect",
            options.CleanAudio.ToString(CultureInfo.InvariantCulture),
            "raw-v6-chunked",
            (options.SoundCaptions && SoundEventTagger.IsInstalled()).ToString(CultureInfo.InvariantCulture)
        ];
        if (options.RemoveMusic || options.RelaxedSpeechFiltering)
        {
            // Only added when on, so every subtitle already saved without it stays valid.
            parts.Add("voices-only-demucs-v1");
        }

        if (options.RelaxedSpeechFiltering)
        {
            // Catch quiet speech changed meaning on 21 Nov (soft speech detection, not detection off).
            parts.Add("catch-quiet-v2");
        }

        string identity = string.Join('|', parts);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private string CreateRangeReviewKey(
        FileInfo media,
        long startMilliseconds,
        long endMilliseconds,
        LocalTranscriptionOptions options)
    {
        string identity = string.Join(
            '|',
            CreateCacheKey(media, options),
            startMilliseconds.ToString(CultureInfo.InvariantCulture),
            endMilliseconds.ToString(CultureInfo.InvariantCulture),
            "hard-to-hear-v1");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private HardToHearCacheManifest? TryReadHardToHearCache(
        string manifestPath,
        string originalPath,
        string relaxedPath,
        FileInfo media,
        long startMilliseconds,
        long endMilliseconds,
        LocalTranscriptionOptions options)
    {
        try
        {
            if (!File.Exists(manifestPath) || !File.Exists(originalPath) || !File.Exists(relaxedPath))
            {
                return null;
            }
            HardToHearCacheManifest? manifest = JsonSerializer.Deserialize<HardToHearCacheManifest>(
                File.ReadAllText(manifestPath),
                JsonOptions);
            bool valid = manifest is { SchemaVersion: SchemaVersion } &&
                manifest.MediaPath.Equals(media.FullName, StringComparison.OrdinalIgnoreCase) &&
                manifest.MediaBytes == media.Length &&
                manifest.MediaLastWriteUtcTicks == media.LastWriteTimeUtc.Ticks &&
                manifest.EngineId.Equals(_manifest.EngineId, StringComparison.Ordinal) &&
                manifest.EngineVersion.Equals(_manifest.EngineVersion, StringComparison.Ordinal) &&
                manifest.ModelSha256.Equals(_manifest.ModelSha256, StringComparison.OrdinalIgnoreCase) &&
                manifest.LanguageCode.Equals(options.LanguageCode, StringComparison.Ordinal) &&
                manifest.RangeStartMilliseconds == startMilliseconds &&
                manifest.RangeEndMilliseconds == endMilliseconds &&
                HashFile(originalPath).Equals(manifest.OriginalSha256, StringComparison.OrdinalIgnoreCase) &&
                HashFile(relaxedPath).Equals(manifest.RelaxedSha256, StringComparison.OrdinalIgnoreCase);
            if (!valid)
            {
                return null;
            }
            _ = TimedTextService.Load(originalPath);
            _ = TimedTextService.Load(relaxedPath);
            return manifest;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
                InvalidDataException or NotSupportedException or NullReferenceException)
        {
            return null;
        }
    }

    private static void WriteRangeResult(
        string path,
        TimedTextDocument workerDocument,
        long contextStartMilliseconds,
        long rangeStartMilliseconds,
        long rangeEndMilliseconds)
    {
        TimedTextCue[] selected = workerDocument.Cues
            .Select(cue => cue with
            {
                StartMilliseconds = checked(cue.StartMilliseconds + contextStartMilliseconds),
                EndMilliseconds = checked(cue.EndMilliseconds + contextStartMilliseconds)
            })
            .Where(cue => cue.EndMilliseconds > rangeStartMilliseconds && cue.StartMilliseconds < rangeEndMilliseconds)
            .Select((cue, index) => cue with { Ordinal = index + 1 })
            .ToArray();
        if (selected.Length == 0)
        {
            selected =
            [
                new TimedTextCue(
                    1,
                    rangeStartMilliseconds,
                    Math.Max(rangeStartMilliseconds + 1, rangeEndMilliseconds),
                    "[unclear or inaudible]")
            ];
        }
        TimedTextService.WriteSubRip(path, selected);
    }

    private static string HashFile(string path)
    {
        return HashCache.Sha256(path);
    }

    private static void WriteManifestAtomically(string path, TranscriptionCacheManifest manifest)
    {
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private static void WriteHardToHearManifestAtomically(string path, HardToHearCacheManifest manifest)
    {
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private static void TryKill(Process process)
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
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record TranscriptionCacheManifest(
        int SchemaVersion,
        string MediaPath,
        long MediaBytes,
        long MediaLastWriteUtcTicks,
        string EngineId,
        string EngineVersion,
        string ModelName,
        string ModelSha256,
        string LanguageCode,
        bool RelaxedSpeechFiltering,
        long TranscriptBytes,
        string TranscriptSha256,
        DateTimeOffset GeneratedAt);

    private sealed record HardToHearCacheManifest(
        int SchemaVersion,
        string MediaPath,
        long MediaBytes,
        long MediaLastWriteUtcTicks,
        string EngineId,
        string EngineVersion,
        string ModelSha256,
        string LanguageCode,
        long RangeStartMilliseconds,
        long RangeEndMilliseconds,
        string OriginalSha256,
        string RelaxedSha256,
        DateTimeOffset GeneratedAt);
}
