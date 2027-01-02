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
    BilingualEnEs,
    English,
    Spanish,
    French,
    Portuguese,
    Japanese,
    Korean,
    German,
    Italian,
    Chinese,
    Russian,
    Arabic,
    Hindi,
    Translate
}

internal enum LocalTranscriptionEngine
{
    FasterWhisperLargeV3,
    WhisperCppTurbo,
    ParakeetV3,
    GeminiTranscribe1,
    Qwen3Asr
}

internal sealed record LocalTranscriptionOptions(
    LocalTranscriptionLanguage Language = LocalTranscriptionLanguage.Auto,
    bool RelaxedSpeechFiltering = false,
    bool CleanAudio = false,
    string? ResolvedLanguage = null,
    bool SoundCaptions = true,
    bool RemoveMusic = false,
    int AudioStreamIndex = 0,
    bool TranslateToEnglishFlag = false,
    bool UseFastAsr = false,
    LocalTranscriptionEngine Engine = LocalTranscriptionEngine.FasterWhisperLargeV3,
    string? PreCleanedAudioPath = null,
    string? AudioPipelineHash = null)
{
    internal LocalTranscriptionEngine EffectiveEngine => UseFastAsr ? LocalTranscriptionEngine.ParakeetV3 : Engine;
    internal string LanguageCode => Language switch
    {
        LocalTranscriptionLanguage.BilingualEnEs => "bilingual_en_es",
        LocalTranscriptionLanguage.English => "en",
        LocalTranscriptionLanguage.Spanish => "es",
        LocalTranscriptionLanguage.French => "fr",
        LocalTranscriptionLanguage.Portuguese => "pt",
        LocalTranscriptionLanguage.Japanese => "ja",
        LocalTranscriptionLanguage.Korean => "ko",
        LocalTranscriptionLanguage.German => "de",
        LocalTranscriptionLanguage.Italian => "it",
        LocalTranscriptionLanguage.Chinese => "zh",
        LocalTranscriptionLanguage.Russian => "ru",
        LocalTranscriptionLanguage.Arabic => "ar",
        LocalTranscriptionLanguage.Hindi => "hi",
        LocalTranscriptionLanguage.Translate => "translate",
        _ => "auto"
    };

    /// <summary>What whisper is told to listen for. Translate and Bilingual listen per utterance.</summary>
    internal string WhisperLanguage => ResolvedLanguage ?? (Language is LocalTranscriptionLanguage.Translate or LocalTranscriptionLanguage.BilingualEnEs ? "auto" : LanguageCode);

    internal bool TranslateToEnglish => TranslateToEnglishFlag || Language == LocalTranscriptionLanguage.Translate;

    internal string LanguageLabel => Language switch
    {
        LocalTranscriptionLanguage.BilingualEnEs => "Bilingual (EN / ES)",
        LocalTranscriptionLanguage.English => "English",
        LocalTranscriptionLanguage.Spanish => "Spanish",
        LocalTranscriptionLanguage.French => "French",
        LocalTranscriptionLanguage.Portuguese => "Portuguese (Brazil)",
        LocalTranscriptionLanguage.Japanese => "Japanese",
        LocalTranscriptionLanguage.Korean => "Korean",
        LocalTranscriptionLanguage.German => "German",
        LocalTranscriptionLanguage.Italian => "Italian",
        LocalTranscriptionLanguage.Chinese => "Chinese",
        LocalTranscriptionLanguage.Russian => "Russian",
        LocalTranscriptionLanguage.Arabic => "Arabic",
        LocalTranscriptionLanguage.Hindi => "Hindi",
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
    LocalTranscriptionLanguage Language,
    string? Warning = null);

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
        if (options.EffectiveEngine == LocalTranscriptionEngine.ParakeetV3 &&
            options.Language is LocalTranscriptionLanguage.Auto or LocalTranscriptionLanguage.English or LocalTranscriptionLanguage.Spanish or LocalTranscriptionLanguage.French or LocalTranscriptionLanguage.Portuguese &&
            File.Exists(LowbeamPaths.AudioPython) &&
            File.Exists(LowbeamPaths.ParakeetAsrScript))
        {
            if (await TryRunParakeetAsync(wavePath, outputSrtPath, cancellationToken))
            {
                return;
            }
        }

        string effectiveWavePath = wavePath;
        string? leveledTempWave = null;
        if (options.RelaxedSpeechFiltering &&
            File.Exists(LowbeamPaths.AudioPython) &&
            File.Exists(LowbeamPaths.SpeechPrepScript))
        {
            string candidate = Path.Combine(
                Path.GetDirectoryName(outputSrtPath) ?? Path.GetTempPath(),
                Path.GetFileNameWithoutExtension(outputSrtPath) + "_leveled.wav");
            if (await TryPrepareSpeechWaveAsync(wavePath, candidate, quiet: true, cancellationToken))
            {
                leveledTempWave = candidate;
                effectiveWavePath = candidate;
            }
        }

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
        string? vadModel = FindVoiceDetectionModel(manifest);
        List<string> arguments =
        [
            "--model", manifest.ModelPath,
            "--file", effectiveWavePath,
            "--language", options.WhisperLanguage,
            "--output-srt",
            "--output-file", outputPrefix,
            "--no-prints"
        ];
        if (vadModel is null)
        {
            // Only use word-level splitting when VAD is unavailable; combining --vad and --max-len 1
            // triggers upstream whisper.cpp #4046/#3634 timestamp drift.
            arguments.Add("--max-len");
            arguments.Add("1");
            arguments.Add("--split-on-word");
        }

        arguments.Add("--suppress-nst");
        if (vadModel is not null)
        {
            arguments.Add("--vad");
            arguments.Add("--vad-model");
            arguments.Add(vadModel);
            arguments.AddRange(options.RelaxedSpeechFiltering
                ? [
                    "--vad-threshold", "0.18",
                    "--vad-speech-pad-ms", "300",
                    "--vad-min-silence-duration-ms", "300",
                    "--vad-max-speech-duration-s", "12"
                ]
                : [
                    "--vad-threshold", "0.28",
                    "--vad-speech-pad-ms", "250",
                    "--vad-min-silence-duration-ms", "350",
                    "--vad-max-speech-duration-s", "15"
                ]);
        }

        arguments.Add("--max-context");
        arguments.Add("0");
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        async Task<(int ExitCode, string Stdout, string Stderr)> RunWhisperProcessAsync(GpuJobContext? ctx, CancellationToken ct)
        {
            using Process process = new() { StartInfo = startInfo };
            if (!process.Start())
            {
                throw new InvalidOperationException("The admitted local transcription worker could not start.");
            }

            LowerPriority(process);
            if (ctx is not null) ctx.TrackProcess(process);
            else GpuJobCoordinator.Shared.RegisterProcess(process.Id);

            progress?.Report(new("transcribing", 0.25, $"{manifest.ModelName} is running entirely on this PC"));
            ctx?.ReportProgress(25, $"{manifest.ModelName} transcribing…");
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> standardError = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using CancellationTokenSource timeout = new(MaximumRuntime);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                if (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new TimeoutException("Local transcription exceeded its eight-hour safety bound.");
                }
                throw;
            }
            finally
            {
                if (ctx is not null) ctx.UntrackProcess(process);
                else GpuJobCoordinator.Shared.UnregisterProcess(process.Id);
            }
            return (process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
        }

        int exitCode;
        string stderr;
        try
        {
            (exitCode, _, stderr) = GpuJobCoordinator.Shared.IsCurrentFlowHoldingGate
                ? await RunWhisperProcessAsync(null, cancellationToken).ConfigureAwait(false)
                : await GpuJobCoordinator.Shared.EnqueueAsync(
                    "Transcribe speech (Whisper)",
                    Path.GetFileName(wavePath),
                    (ctx, ct) => RunWhisperProcessAsync(ctx, ct),
                    cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (leveledTempWave is not null)
            {
                try { File.Delete(leveledTempWave); } catch { }
            }
        }

        if (exitCode != 0 || !File.Exists(outputSrtPath))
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

    private static async Task<bool> TryPrepareSpeechWaveAsync(
        string inputWave,
        string outputWave,
        bool quiet,
        CancellationToken cancellationToken)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = LowbeamPaths.AudioPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(LowbeamPaths.SpeechPrepScript) ?? LowbeamPaths.RepoRoot
            };
            psi.ArgumentList.Add(LowbeamPaths.SpeechPrepScript);
            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(inputWave);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(outputWave);
            if (quiet)
            {
                psi.ArgumentList.Add("--quiet");
            }
            using Process p = new() { StartInfo = psi };
            if (!p.Start())
            {
                return false;
            }
            LowerPriority(p);
            await p.WaitForExitAsync(cancellationToken);
            return p.ExitCode == 0 && File.Exists(outputWave) && new FileInfo(outputWave).Length > 44;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<bool> TryRunParakeetAsync(
        string wavePath,
        string outputSrtPath,
        CancellationToken cancellationToken,
        GpuJobContext? gpuCtx = null,
        LocalTranscriptionOptions? options = null)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = LowbeamPaths.AudioPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(LowbeamPaths.ParakeetAsrScript) ?? LowbeamPaths.RepoRoot
            };
            psi.ArgumentList.Add(LowbeamPaths.ParakeetAsrScript);
            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(wavePath);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(outputSrtPath);
            if (options is not null)
            {
                psi.ArgumentList.Add("--language");
                psi.ArgumentList.Add(options.LanguageCode);
                if (options.RelaxedSpeechFiltering)
                {
                    psi.ArgumentList.Add("--quiet");
                }
            }

            using Process p = new() { StartInfo = psi };
            if (!p.Start())
            {
                return false;
            }
            LowerPriority(p);
            if (gpuCtx is not null)
            {
                gpuCtx.TrackProcess(p);
            }
            else
            {
                GpuJobCoordinator.Shared.RegisterProcess(p.Id);
            }
            try
            {
                Task<string> outTask = p.StandardOutput.ReadToEndAsync(cancellationToken);
                Task<string> errTask = p.StandardError.ReadToEndAsync(cancellationToken);
                await p.WaitForExitAsync(cancellationToken);
                _ = await outTask;
                _ = await errTask;
                if (p.ExitCode == 0 && File.Exists(outputSrtPath) && new FileInfo(outputSrtPath).Length > 0)
                {
                    string cleaned = SubtitleCleaner.Clean(File.ReadAllText(outputSrtPath));
                    if (string.IsNullOrWhiteSpace(cleaned))
                    {
                        return false;
                    }
                    File.WriteAllText(outputSrtPath, cleaned, new UTF8Encoding(false));
                    return true;
                }
                return false;
            }
            finally
            {
                if (!p.HasExited)
                {
                    TryKill(p);
                }
                if (gpuCtx is not null)
                {
                    gpuCtx.UntrackProcess(p);
                }
                else
                {
                    GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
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
    // 5: speech-safe loudness leveling, music-adaptive ASR voice stem, and fast-speech overlap fixes.
    private const int SchemaVersion = 5;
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
        bool refresh = false,
        bool useCache = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_ffmpeg.Ready)
        {
            throw new InvalidOperationException(_ffmpeg.Summary);
        }

        if (options.EffectiveEngine == LocalTranscriptionEngine.WhisperCppTurbo)
        {
            LocalTranscriptionAdmission admission = LocalTranscriptionWorkerValidator.Validate(_manifest);
            if (!admission.Ready)
            {
                throw new InvalidOperationException(admission.Summary);
            }
        }

        string fullMediaPath = Path.GetFullPath(mediaPath);
        FileInfo media = new(fullMediaPath);
        if (!media.Exists || media.Length <= 0)
        {
            throw new FileNotFoundException("The media selected for transcription was not found.", fullMediaPath);
        }

        string jobId = Guid.NewGuid().ToString("N");
        string stemEngineSnapshot = EnhanceCopyService.StemEngine;
        string cacheKey = CreateCacheKey(media, options, stemEngineSnapshot);
        string cacheDirectory = Path.Combine(_cacheRoot, "Cache", cacheKey);
        string transcriptPath = useCache
            ? Path.Combine(cacheDirectory, "transcript.srt")
            : Path.Combine(_cacheRoot, "Session", jobId + ".srt");
        string manifestPath = Path.Combine(cacheDirectory, "transcript.json");
        if (useCache && !refresh)
        {
            TranscriptionCacheManifest? cached = TryReadCache(manifestPath, transcriptPath, media, options);
            if (cached is not null)
            {
                progress?.Report(new("ready", 1, "Verified local transcript cache reused"));
                return ToResult(transcriptPath, fromCache: true, options);
            }
        }

        string jobDirectory = Path.Combine(_cacheRoot, "Jobs", jobId);
        string wavePath = Path.Combine(jobDirectory, "audio.wav");
        string workerOutputPath = Path.Combine(jobDirectory, "transcript.srt");
        Directory.CreateDirectory(jobDirectory);
        try
        {
            bool usedPreCleanedTrack = !string.IsNullOrWhiteSpace(options.PreCleanedAudioPath) && File.Exists(options.PreCleanedAudioPath);
            if (usedPreCleanedTrack)
            {
                progress?.Report(new("audio", 0.08, "Using active cleaned voice track for subtitles"));
                LowbeamLog.Job("Subtitles", $"Using pre-cleaned live audio track: {Path.GetFileName(options.PreCleanedAudioPath)}");
                await ExtractAudioAsync(options.PreCleanedAudioPath!, wavePath, cancellationToken, cleanVoices: false, plainMix: true);
            }
            else
            {
                progress?.Report(new("audio", 0.05, "Preparing private local audio"));
                await ExtractAudioAsync(fullMediaPath, wavePath, cancellationToken, cleanVoices: options.CleanAudio && !options.RemoveMusic, audioStreamIndex: options.AudioStreamIndex);
            }
            cancellationToken.ThrowIfCancellationRequested();

            bool usedSeparatedVoice = usedPreCleanedTrack;
            if (options.RemoveMusic && !usedPreCleanedTrack)
            {
                progress?.Report(new("audio", 0.1, "Removing music & singing first"));
                double audioSeconds = Math.Max(0, (new FileInfo(wavePath).Length - 44) / 32_000d);
                string? cachedVoice = EnhanceCopyService.MusicOffCachedAsrVoice(fullMediaPath, stemEngineSnapshot);
                string? voiceOnly = cachedVoice ?? await EnhanceCopyService.SeparateVoiceForSubtitlesAsync(
                    fullMediaPath, audioSeconds, EnhanceCopyService.MusicOffCacheFolder(fullMediaPath, stemEngineSnapshot), cancellationToken, forAsr: true, engine: stemEngineSnapshot);
                if (voiceOnly is not null)
                {
                    string voiceWave = Path.Combine(jobDirectory, "voice16k.wav");
                    await ExtractAudioAsync(voiceOnly, voiceWave, cancellationToken, cleanVoices: options.CleanAudio, plainMix: !options.CleanAudio);
                    File.Move(voiceWave, wavePath, overwrite: true);
                    usedSeparatedVoice = true;
                }
                else
                {
                    progress?.Report(new("audio", 0.14, "Could not remove music first; transcribing original audio"));
                }
            }

            if (options.CleanAudio)
            {
                progress?.Report(new("audio", 0.16, "Cleaning voices with MossFormer2"));
                string? cleanedRaw = await TryRunMossFormerCleanAsync(wavePath, jobDirectory, cancellationToken);
                if (cleanedRaw is not null)
                {
                    string cleanWave = Path.Combine(jobDirectory, "voice_clean16k.wav");
                    await ExtractAudioAsync(cleanedRaw, cleanWave, cancellationToken, plainMix: true);
                    File.Move(cleanWave, wavePath, overwrite: true);
                }
            }

            LocalTranscriptionOptions cacheOptions = options.RemoveMusic && !usedSeparatedVoice
                ? options with { RemoveMusic = false }
                : options;
            if (cacheOptions != options)
            {
                cacheKey = CreateCacheKey(media, cacheOptions, stemEngineSnapshot);
                cacheDirectory = Path.Combine(_cacheRoot, "Cache", cacheKey);
                if (useCache)
                {
                    transcriptPath = Path.Combine(cacheDirectory, "transcript.srt");
                }
                manifestPath = Path.Combine(cacheDirectory, "transcript.json");
            }

            string livePath = Path.Combine(_cacheRoot, "Live", cacheKey + ".srt");
            TryDeleteFile(livePath);
            int failedStretches = 0;
            bool transcribed = false;
            bool usedParakeet = false;
            if (options.EffectiveEngine == LocalTranscriptionEngine.GeminiTranscribe1)
            {
                failedStretches = await TranscribeWithGeminiInChunksAsync(
                    wavePath, jobDirectory, workerOutputPath, options, _ffmpeg.FfmpegPath,
                    progress, cancellationToken, onPartial, livePath, startMilliseconds);
                transcribed = true;
            }
            else if (options.EffectiveEngine == LocalTranscriptionEngine.Qwen3Asr)
            {
                transcribed = await TryRunQwen3AsrAsync(
                    wavePath, workerOutputPath, livePath, options, startMilliseconds,
                    progress, cancellationToken, onPartial);
                if (!transcribed)
                {
                    if (!File.Exists(LowbeamPaths.QwenPython) || !File.Exists(LowbeamPaths.Qwen3AsrScript))
                    {
                        throw new InvalidOperationException("Qwen3-ASR 1.7B runtime is missing (.venv-qwen).");
                    }
                    // Silent or music-only clip produced zero cues cleanly; write an honest empty SRT instead of throwing a runtime error.
                    File.WriteAllText(workerOutputPath, string.Empty);
                    transcribed = true;
                }
            }
            else if (ShouldUseFasterWhisper(options))
            {
                transcribed = await TryRunFasterWhisperBilingualAsync(
                    wavePath, workerOutputPath, livePath, options, startMilliseconds,
                    progress, cancellationToken, onPartial);
                if (!transcribed)
                {
                    throw new InvalidOperationException("Whisper Large-v3 could not produce subtitles.");
                }
            }
            else if (options.EffectiveEngine == LocalTranscriptionEngine.ParakeetV3 &&
                options.Language is LocalTranscriptionLanguage.Auto or LocalTranscriptionLanguage.English or LocalTranscriptionLanguage.Spanish or LocalTranscriptionLanguage.French or LocalTranscriptionLanguage.Portuguese or LocalTranscriptionLanguage.German or LocalTranscriptionLanguage.Italian &&
                File.Exists(LowbeamPaths.AudioPython) &&
                File.Exists(LowbeamPaths.ParakeetAsrScript))
            {
                usedParakeet = true;
                progress?.Report(new("transcribing", 0.25, "Transcribing with Parakeet v3"));
                transcribed = await GpuJobCoordinator.Shared.EnqueueAsync(
                    "Parakeet v3 subtitles",
                    Path.GetFileName(fullMediaPath),
                    async (ctx, jobCt) => await WhisperCppTranscriptionWorker.TryRunParakeetAsync(
                        wavePath, workerOutputPath, jobCt, ctx, options),
                    cancellationToken);
            }

            if (!transcribed)
            {
                LocalTranscriptionAdmission admission = LocalTranscriptionWorkerValidator.Validate(_manifest);
                if (!admission.Ready)
                {
                    throw new InvalidOperationException(admission.Summary);
                }
                LocalTranscriptionOptions fallbackOptions = usedParakeet
                    ? options with { Engine = LocalTranscriptionEngine.WhisperCppTurbo, UseFastAsr = false }
                    : options;
                if (usedParakeet)
                {
                    options = fallbackOptions;
                }
                failedStretches = await TranscribeInChunksAsync(
                    wavePath, jobDirectory, workerOutputPath, fallbackOptions,
                    detectPerChunk: options.Language is LocalTranscriptionLanguage.Auto or LocalTranscriptionLanguage.BilingualEnEs,
                    progress, cancellationToken, onPartial, livePath, startMilliseconds);
            }
            cancellationToken.ThrowIfCancellationRequested();

            string? translationWarning = null;
            string? savedNativeSrt = null;
            if (options.TranslateToEnglish &&
                options.Language != LocalTranscriptionLanguage.English &&
                File.Exists(workerOutputPath))
            {
                try
                {
                    progress?.Report(new("translating", 0.78, "Translating subtitles to English locally"));
                    string nativeSrt = File.ReadAllText(workerOutputPath);
                    string translatedSrt = await LocalLlmTranslationService.TranslateSrtAsync(
                        nativeSrt,
                        Path.GetFileName(fullMediaPath),
                        (pct, status) => progress?.Report(new("translating", 0.78 + (0.10 * pct / 100.0), status)),
                        cancellationToken,
                        preserveEnglish: options.Language == LocalTranscriptionLanguage.BilingualEnEs);
                    if (!string.IsNullOrWhiteSpace(translatedSrt))
                    {
                        savedNativeSrt = nativeSrt;
                        WriteTextAtomically(workerOutputPath, translatedSrt);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    translationWarning = $"Kept original subtitles (translation unavailable: {ex.Message})";
                    failedStretches++;
                }
            }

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

            Directory.CreateDirectory(Path.GetDirectoryName(transcriptPath)!);
            if (!string.IsNullOrWhiteSpace(savedNativeSrt))
            {
                string nativeOut = useCache
                    ? Path.Combine(cacheDirectory, "native.srt")
                    : Path.Combine(Path.GetDirectoryName(transcriptPath)!, jobId + ".native.srt");
                WriteTextAtomically(nativeOut, savedNativeSrt);
            }
            string temporaryTranscriptPath = transcriptPath + $".tmp.{jobId}";
            File.Copy(workerOutputPath, temporaryTranscriptPath, overwrite: true);
            File.Move(temporaryTranscriptPath, transcriptPath, overwrite: true);

            if (useCache)
            {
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
            }

            if (onPartial is not null)
            {
                // The live file the player already shows becomes the finished transcript, and the
                // player is told once more so the last stretch is never left out of what is on screen.
                Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                File.Copy(transcriptPath, livePath, overwrite: true);
                onPartial(livePath);
            }

            progress?.Report(new("ready", 1, translationWarning ?? "Local transcript ready"));
            return ToResult(transcriptPath, fromCache: false, options) with { Warning = translationWarning };
        }
        finally
        {
            TryDeleteDirectory(jobDirectory);
        }
    }

    private static async Task<string?> TryRunMossFormerCleanAsync(
        string wavePath,
        string jobDirectory,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(LowbeamPaths.AudioPython) || !File.Exists(LowbeamPaths.MossFormerScript))
        {
            return null;
        }

        string cleanedPath = Path.Combine(jobDirectory, "mossformer_clean.wav");
        try
        {
            return await GpuJobCoordinator.Shared.EnqueueAsync(
                "Clean voices (MossFormer2)",
                Path.GetFileName(wavePath),
                async (ctx, jobCt) =>
                {
                    ProcessStartInfo psi = new()
                    {
                        FileName = LowbeamPaths.AudioPython,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(LowbeamPaths.MossFormerScript) ?? LowbeamPaths.RepoRoot
                    };
                    psi.ArgumentList.Add(LowbeamPaths.MossFormerScript);
                    psi.ArgumentList.Add("--input");
                    psi.ArgumentList.Add(wavePath);
                    psi.ArgumentList.Add("--output");
                    psi.ArgumentList.Add(cleanedPath);

                    using Process p = new() { StartInfo = psi };
                    if (!p.Start())
                    {
                        throw new InvalidOperationException("Could not start MossFormer2.");
                    }
                    WhisperCppTranscriptionWorker.LowerPriority(p);
                    ctx.TrackProcess(p);
                    try
                    {
                        Task<string> outTask = p.StandardOutput.ReadToEndAsync(jobCt);
                        Task<string> errTask = p.StandardError.ReadToEndAsync(jobCt);
                        await p.WaitForExitAsync(jobCt);
                        _ = await outTask;
                        _ = await errTask;
                        if (p.ExitCode != 0 || !File.Exists(cleanedPath) || new FileInfo(cleanedPath).Length <= 44)
                        {
                            throw new InvalidOperationException($"MossFormer2 exited with code {p.ExitCode}.");
                        }
                        return cleanedPath;
                    }
                    finally
                    {
                        if (!p.HasExited)
                        {
                            TryKill(p);
                        }
                        ctx.UntrackProcess(p);
                    }
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<int> TranscribeWithGeminiInChunksAsync(
        string wavePath,
        string jobDirectory,
        string finalSrtPath,
        LocalTranscriptionOptions options,
        string? ffmpegPath,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken,
        Action<string>? onPartial,
        string livePath,
        long startMilliseconds)
    {
        string apiKey = GeminiApiKeyStore.Load();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Add your Google AI Studio API key in Settings to use Gemini Transcribe 1.");
        }
        if (!File.Exists(LowbeamPaths.AudioPython) || !File.Exists(LowbeamPaths.GeminiTranscribeScript))
        {
            throw new InvalidOperationException("Gemini Transcribe 1 worker script is missing.");
        }

        double total = Math.Max(0, (new FileInfo(wavePath).Length - 44) / 32_000d);
        if (total <= 120.0)
        {
            progress?.Report(new("transcribing", 0.25, "Uploading audio to Gemini Transcribe 1…"));
            (bool ok, string? err) = await TryRunGeminiTranscribeAsync(
                wavePath, finalSrtPath, options, apiKey, ffmpegPath, progress, cancellationToken, allowEmpty: false, skipClean: false);
            if (!ok)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? "Gemini Transcribe 1 could not transcribe this audio."
                    : err);
            }
            if (onPartial is not null && File.Exists(finalSrtPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                File.Copy(finalSrtPath, livePath, overwrite: true);
                onPartial(livePath);
            }
            return 0;
        }

        double from = Math.Clamp(startMilliseconds / 1_000d, 0, Math.Max(0, total - 1));
        if (total - from < 5)
        {
            from = 0;
        }

        List<(double Start, double Length)> plan = [];
        double position = from;
        double size = 60;
        while (position < total - 0.5)
        {
            double length = Math.Min(size, total - position);
            if (total - (position + length) < 30)
            {
                length = total - position;
            }
            plan.Add((position, length));
            position += length;
            size = 240;
        }

        position = 0;
        while (position < from - 0.5)
        {
            double length = Math.Min(240, from - position);
            if (from - (position + length) < 30)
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
        string? lastFailure = null;
        double covered = 0;
        List<int> pending = Enumerable.Range(0, plan.Count).ToList();
        int failedStretches = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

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
            (double start, double length) = plan[i];
            string chunkWave = Path.Combine(jobDirectory, $"gemini_chunk{i}.wav");
            string chunkSrt = Path.Combine(jobDirectory, $"gemini_chunk{i}.srt");
            bool heardThisStretch = false;

            for (int attempt = 0; attempt < 2 && !heardThisStretch; attempt++)
            {
                try
                {
                    const double overlapPadSeconds = 3.0;
                    double padLeft = Math.Min(overlapPadSeconds, start);
                    double paddedStart = start - padLeft;
                    double paddedLength = Math.Min(total - paddedStart, length + padLeft + overlapPadSeconds);
                    await CutWaveAsync(wavePath, chunkWave, paddedStart, paddedLength, cancellationToken);

                    progress?.Report(new(
                        "transcribing",
                        0.25 + (0.50 * covered / Math.Max(total, 1)),
                        $"Gemini Transcribe 1 · listening to {FormatClock(start)}–{FormatClock(start + length)}…"));

                    (bool ok, string? err) = await TryRunGeminiTranscribeAsync(
                        chunkWave, chunkSrt, options, apiKey, ffmpegPath, progress: null, cancellationToken, allowEmpty: true, skipClean: true);
                    if (!ok)
                    {
                        string msg = string.IsNullOrWhiteSpace(err) ? "Gemini Transcribe 1 chunk failed." : err;
                        if (msg.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                            msg.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                            msg.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                            msg.Contains("rejected", StringComparison.OrdinalIgnoreCase) ||
                            msg.Contains("quota", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(msg);
                        }
                        lastFailure = msg;
                        continue;
                    }

                    if (File.Exists(chunkSrt))
                    {
                        string rawChunk = File.ReadAllText(chunkSrt);
                        if (!string.IsNullOrWhiteSpace(rawChunk))
                        {
                            double winStart = start <= 0.01 ? 0 : padLeft;
                            double winEnd = (start + length >= total - 0.1) ? double.PositiveInfinity : padLeft + length;
                            string trimmedSrt = FilterCuesToWindow(rawChunk, winStart, winEnd);
                            string cleaned = SubtitleCleaner.Clean(trimmedSrt);
                            if (!string.IsNullOrWhiteSpace(cleaned))
                            {
                                done.Add((cleaned, paddedStart));
                            }
                        }
                    }
                    heardThisStretch = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (InvalidOperationException ex) when (
                    ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("rejected", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase))
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastFailure = ex.Message;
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
            if (done.Count > 0)
            {
                string joined = SubtitleCleaner.Join(done);
                if (!string.IsNullOrWhiteSpace(joined))
                {
                    WriteTextAtomically(finalSrtPath, joined);
                    if (onPartial is not null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                        WriteTextAtomically(livePath, joined);
                        onPartial(livePath);
                    }
                }
            }

            progress?.Report(new(
                "transcribing",
                0.25 + (0.50 * covered / Math.Max(total, 1)),
                $"Gemini Transcribe 1 · {FormatClock(covered)} of {FormatClock(total)}"));
        }

        if (done.Count == 0 || !File.Exists(finalSrtPath))
        {
            throw new InvalidOperationException(lastFailure ?? "Gemini Transcribe 1 heard no speech in this audio.");
        }

        return failedStretches;
    }

    private static async Task<(bool Ok, string? Error)> TryRunGeminiTranscribeAsync(
        string wavePath,
        string outputSrtPath,
        LocalTranscriptionOptions options,
        string apiKey,
        string? ffmpegPath,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken,
        bool allowEmpty = false,
        bool skipClean = false)
    {
        try
        {
            string languageArg = options.LanguageCode == "translate" ? "auto" : options.LanguageCode;
            ProcessStartInfo psi = new()
            {
                FileName = LowbeamPaths.AudioPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(LowbeamPaths.GeminiTranscribeScript) ?? LowbeamPaths.RepoRoot
            };
            psi.Environment["GEMINI_API_KEY"] = apiKey;
            psi.ArgumentList.Add(LowbeamPaths.GeminiTranscribeScript);
            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(wavePath);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(outputSrtPath);
            psi.ArgumentList.Add("--language");
            psi.ArgumentList.Add(languageArg);
            if (options.RelaxedSpeechFiltering)
            {
                psi.ArgumentList.Add("--quiet");
            }
            if (!string.IsNullOrWhiteSpace(ffmpegPath) && File.Exists(ffmpegPath))
            {
                psi.ArgumentList.Add("--ffmpeg");
                psi.ArgumentList.Add(ffmpegPath);
            }
            if (allowEmpty)
            {
                psi.ArgumentList.Add("--allow-empty");
            }

            using Process p = new() { StartInfo = psi };
            if (!p.Start())
            {
                return (false, "Could not start Gemini Transcribe 1 worker.");
            }
            WhisperCppTranscriptionWorker.LowerPriority(p);
            try
            {
                Task<string> errTask = p.StandardError.ReadToEndAsync(cancellationToken);
                while (true)
                {
                    string? line = await p.StandardOutput.ReadLineAsync(cancellationToken);
                    if (line is null)
                    {
                        break;
                    }
                    if (line.StartsWith("PROGRESS=", StringComparison.Ordinal) &&
                        int.TryParse(line.AsSpan("PROGRESS=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                    {
                        double frac = 0.25 + (Math.Clamp(pct, 0, 100) / 100.0) * 0.50;
                        progress?.Report(new("transcribing", frac, $"Gemini Transcribe 1 ({pct}%)"));
                    }
                }
                await p.WaitForExitAsync(cancellationToken);
                string err = (await errTask).Trim();
                if (p.ExitCode == 0 && File.Exists(outputSrtPath))
                {
                    string raw = File.ReadAllText(outputSrtPath);
                    if (allowEmpty && string.IsNullOrWhiteSpace(raw))
                    {
                        WriteTextAtomically(outputSrtPath, string.Empty);
                        return (true, null);
                    }
                    if (skipClean)
                    {
                        return (true, null);
                    }
                    string cleaned = SubtitleCleaner.Clean(raw);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        WriteTextAtomically(outputSrtPath, cleaned);
                        return (true, null);
                    }
                    if (allowEmpty)
                    {
                        WriteTextAtomically(outputSrtPath, string.Empty);
                        return (true, null);
                    }
                    return (false, "Gemini Transcribe 1 returned an empty transcript.");
                }
                return (false, string.IsNullOrWhiteSpace(err) ? $"Gemini Transcribe 1 exited with code {p.ExitCode}." : err);
            }
            finally
            {
                if (!p.HasExited)
                {
                    TryKill(p);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private bool ShouldUseFasterWhisper(LocalTranscriptionOptions options) =>
        _worker is WhisperCppTranscriptionWorker &&
        options.EffectiveEngine == LocalTranscriptionEngine.FasterWhisperLargeV3 &&
        File.Exists(LowbeamPaths.AudioPython) &&
        File.Exists(LowbeamPaths.WhisperBilingualScript);

    private static async Task<bool> TryRunFasterWhisperBilingualAsync(
        string wavePath,
        string outputSrtPath,
        string livePath,
        LocalTranscriptionOptions options,
        long startMilliseconds,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken,
        Action<string>? onPartial)
    {
        try
        {
            return await GpuJobCoordinator.Shared.EnqueueAsync(
                $"Whisper Large-v3 ({options.LanguageLabel})",
                Path.GetFileName(wavePath),
                async (ctx, jobCt) =>
                {
                    string languageArg = options.LanguageCode == "translate" ? "auto" : options.LanguageCode;
                    ProcessStartInfo psi = new()
                    {
                        FileName = LowbeamPaths.AudioPython,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(LowbeamPaths.WhisperBilingualScript) ?? LowbeamPaths.RepoRoot
                    };
                    psi.ArgumentList.Add(LowbeamPaths.WhisperBilingualScript);
                    psi.ArgumentList.Add("--input");
                    psi.ArgumentList.Add(wavePath);
                    psi.ArgumentList.Add("--output");
                    psi.ArgumentList.Add(outputSrtPath);
                    psi.ArgumentList.Add("--live-output");
                    psi.ArgumentList.Add(livePath);
                    psi.ArgumentList.Add("--language");
                    psi.ArgumentList.Add(languageArg);
                    psi.ArgumentList.Add("--start-sec");
                    psi.ArgumentList.Add((Math.Max(0, startMilliseconds) / 1_000d).ToString("0.###", CultureInfo.InvariantCulture));
                    if (options.RelaxedSpeechFiltering)
                    {
                        psi.ArgumentList.Add("--quiet");
                    }

                    using Process process = new() { StartInfo = psi };
                    if (!process.Start())
                    {
                        throw new InvalidOperationException("Could not start Whisper Large-v3.");
                    }
                    WhisperCppTranscriptionWorker.LowerPriority(process);
                    ctx.TrackProcess(process);
                    progress?.Report(new("transcribing", 0.18, $"Listening carefully with Whisper large-v3 ({options.LanguageLabel})"));
                    try
                    {
                        Task<string> errTask = process.StandardError.ReadToEndAsync(jobCt);
                        while (true)
                        {
                            string? line = await process.StandardOutput.ReadLineAsync(jobCt);
                            if (line is null)
                            {
                                break;
                            }
                            if (line.StartsWith("PROGRESS=", StringComparison.Ordinal) &&
                                int.TryParse(line.AsSpan("PROGRESS=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                            {
                                double frac = 0.18 + (Math.Clamp(pct, 0, 100) / 100.0) * 0.58;
                                progress?.Report(new("transcribing", frac, $"Transcribing {options.LanguageLabel} ({pct}%)"));
                                ctx.ReportProgress(pct, $"Transcribing {options.LanguageLabel}");
                            }
                            else if (line.StartsWith("WARNING_CPU_FALLBACK|", StringComparison.Ordinal))
                            {
                                string warn = line["WARNING_CPU_FALLBACK|".Length..].Trim();
                                LowbeamLog.Job("Whisper", $"CPU fallback warning: {warn}");
                                progress?.Report(new("transcribing", 0.20, $"GPU busy — running Whisper on CPU ({warn})"));
                                ctx.ReportProgress(20, "GPU busy — running on CPU (slower)");
                            }
                            else if (line == "LIVE_UPDATED" && File.Exists(livePath))
                            {
                                onPartial?.Invoke(livePath);
                            }
                        }
                        await process.WaitForExitAsync(jobCt);
                        string stderrText = await errTask;
                        if (process.ExitCode == 0 && File.Exists(outputSrtPath))
                        {
                            string cleaned = SubtitleCleaner.Clean(File.ReadAllText(outputSrtPath));
                            if (string.IsNullOrWhiteSpace(cleaned))
                            {
                                return false;
                            }
                            WriteTextAtomically(outputSrtPath, cleaned);
                            return true;
                        }
                        LowbeamLog.JobFailure("Whisper", $"Whisper Large-v3 exited with code {process.ExitCode}", stderrText);
                        throw new InvalidOperationException($"Whisper Large-v3 exited with code {process.ExitCode}.");
                    }
                    finally
                    {
                        if (!process.HasExited)
                        {
                            try { process.Kill(entireProcessTree: true); } catch { }
                        }
                        ctx.UntrackProcess(process);
                    }
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LowbeamLog.JobFailure("Whisper", "Whisper Large-v3 transcription failed", ex: ex);
            return false;
        }
    }

    private static async Task<bool> TryRunQwen3AsrAsync(
        string wavePath,
        string outputSrtPath,
        string livePath,
        LocalTranscriptionOptions options,
        long startMilliseconds,
        IProgress<LocalTranscriptionProgress>? progress,
        CancellationToken cancellationToken,
        Action<string>? onPartial)
    {
        if (!File.Exists(LowbeamPaths.QwenPython) || !File.Exists(LowbeamPaths.Qwen3AsrScript))
        {
            return false;
        }
        try
        {
            return await GpuJobCoordinator.Shared.EnqueueAsync(
                $"Qwen3-ASR 1.7B ({options.LanguageLabel})",
                Path.GetFileName(wavePath),
                async (ctx, jobCt) =>
                {
                    string languageArg = options.LanguageCode == "translate" ? "auto" : options.LanguageCode;
                    ProcessStartInfo psi = new()
                    {
                        FileName = LowbeamPaths.QwenPython,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(LowbeamPaths.Qwen3AsrScript) ?? LowbeamPaths.RepoRoot
                    };
                    psi.ArgumentList.Add(LowbeamPaths.Qwen3AsrScript);
                    psi.ArgumentList.Add("--input");
                    psi.ArgumentList.Add(wavePath);
                    psi.ArgumentList.Add("--output");
                    psi.ArgumentList.Add(outputSrtPath);
                    psi.ArgumentList.Add("--live-output");
                    psi.ArgumentList.Add(livePath);
                    psi.ArgumentList.Add("--language");
                    psi.ArgumentList.Add(languageArg);
                    psi.ArgumentList.Add("--start-sec");
                    psi.ArgumentList.Add((Math.Max(0, startMilliseconds) / 1_000d).ToString("0.###", CultureInfo.InvariantCulture));
                    if (options.RelaxedSpeechFiltering)
                    {
                        psi.ArgumentList.Add("--quiet");
                    }

                    using Process process = new() { StartInfo = psi };
                    if (!process.Start())
                    {
                        throw new InvalidOperationException("Could not start Qwen3-ASR 1.7B.");
                    }
                    WhisperCppTranscriptionWorker.LowerPriority(process);
                    ctx.TrackProcess(process);
                    progress?.Report(new("transcribing", 0.18, $"Listening carefully with Qwen3-ASR 1.7B ({options.LanguageLabel})"));
                    try
                    {
                        Task<string> errTask = process.StandardError.ReadToEndAsync(jobCt);
                        while (true)
                        {
                            string? line = await process.StandardOutput.ReadLineAsync(jobCt);
                            if (line is null)
                            {
                                break;
                            }
                            if (line.StartsWith("PROGRESS=", StringComparison.Ordinal) &&
                                int.TryParse(line.AsSpan("PROGRESS=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                            {
                                double frac = 0.18 + (Math.Clamp(pct, 0, 100) / 100.0) * 0.58;
                                progress?.Report(new("transcribing", frac, $"Transcribing {options.LanguageLabel} with Qwen3-ASR ({pct}%)"));
                            }
                            else if (line == "LIVE_UPDATED" && File.Exists(livePath))
                            {
                                onPartial?.Invoke(livePath);
                            }
                        }
                        await process.WaitForExitAsync(jobCt);
                        string err = (await errTask).Trim();
                        if (process.ExitCode == 0 && File.Exists(outputSrtPath))
                        {
                            string cleaned = SubtitleCleaner.Clean(File.ReadAllText(outputSrtPath));
                            if (string.IsNullOrWhiteSpace(cleaned))
                            {
                                return false;
                            }
                            WriteTextAtomically(outputSrtPath, cleaned);
                            return true;
                        }
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                            ? $"Qwen3-ASR 1.7B exited with code {process.ExitCode}."
                            : $"Qwen3-ASR 1.7B failed: {err}");
                    }
                    finally
                    {
                        if (!process.HasExited)
                        {
                            try { process.Kill(entireProcessTree: true); } catch { }
                        }
                        ctx.UntrackProcess(process);
                    }
                },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(ex.Message, ex);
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
                    const double overlapPadSeconds = 2.0;
                    double padLeft = Math.Min(overlapPadSeconds, start);
                    double paddedStart = start - padLeft;
                    double paddedLength = Math.Min(total - paddedStart, length + padLeft + overlapPadSeconds);
                    await CutWaveAsync(wavePath, chunkWave, paddedStart, paddedLength, cancellationToken);
                    LocalTranscriptionOptions chunkOptions = options;
                    if (detectPerChunk)
                    {
                        string? heard = await DetectSpokenLanguageAsync(chunkWave, jobDirectory, cancellationToken);
                        language = heard ?? language;
                        chunkOptions = options with { ResolvedLanguage = language };
                    }

                    await _worker.RunAsync(_manifest, chunkWave, chunkSrt, chunkOptions, null, cancellationToken);
                    double winStart = start <= 0.01 ? 0 : padLeft;
                    double winEnd = (start + length >= total - 0.1) ? double.PositiveInfinity : padLeft + length;
                    string trimmedSrt = FilterCuesToWindow(File.ReadAllText(chunkSrt), winStart, winEnd);
                    done.Add((SubtitleCleaner.Clean(trimmedSrt), paddedStart));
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

    private static string FilterCuesToWindow(string srtText, double windowStartSec, double windowEndSec)
    {
        if (string.IsNullOrWhiteSpace(srtText))
        {
            return string.Empty;
        }
        TimedTextDocument parsed = TimedTextService.ParseSubRipText(srtText);
        long startMs = (long)Math.Round(windowStartSec * 1000d);
        long endMs = double.IsPositiveInfinity(windowEndSec)
            ? long.MaxValue
            : (long)Math.Round(windowEndSec * 1000d);
        List<TimedTextCue> kept = [];
        int index = 1;
        foreach (TimedTextCue cue in parsed.Cues)
        {
            long mid = (cue.StartMilliseconds + cue.EndMilliseconds) / 2;
            if (mid >= startMs && mid < endMs)
            {
                kept.Add(cue with { Ordinal = index++ });
            }
        }
        if (kept.Count == 0)
        {
            return string.Empty;
        }
        return string.Join("\r\n\r\n", kept.Select(c =>
            $"{c.Ordinal}\r\n{FormatSrtTime(c.StartMilliseconds)} --> {FormatSrtTime(c.EndMilliseconds)}\r\n{c.Text}"));
    }

    private static string FormatSrtTime(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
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
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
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

    private async Task<bool> HasSurroundAudioAsync(string mediaPath, int audioStreamIndex, CancellationToken cancellationToken)
    {
        try
        {
            string text = await RunCapturedAsync(
                _ffmpeg.FfmpegPath,
                ["-nostdin", "-hide_banner", "-i", mediaPath],
                _ffmpeg.Root,
                TimeSpan.FromSeconds(30),
                cancellationToken);
            var audioLines = text.Replace("\r\n", "\n")
                .Split('\n')
                .Where(l => l.Contains("Audio:", StringComparison.Ordinal))
                .ToList();
            if (audioLines.Count == 0)
            {
                return false;
            }
            int idx = Math.Clamp(audioStreamIndex, 0, audioLines.Count - 1);
            return System.Text.RegularExpressions.Regex.IsMatch(
                audioLines[idx], @"Audio:[^\r\n]*?,\s*(5\.1|6\.1|7\.1)");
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
        bool plainMix = false,
        int audioStreamIndex = 0)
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
            "-map", $"0:a:{Math.Max(0, audioStreamIndex)}",
            "-vn", "-sn", "-dn"
        ]);
        // Films keep the talking in the centre speaker; the other speakers carry music and effects.
        // Listening mostly to the centre gives the speech model far less to be confused by.
        List<string> chain = [];
        if (!plainMix && await HasSurroundAudioAsync(mediaPath, audioStreamIndex, cancellationToken))
        {
            chain.Add("pan=mono|c0=0.707*c2+0.5*c0+0.5*c1");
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

    internal static void CleanupSessionFiles(string cacheRoot)
    {
        TryDeleteDirectory(Path.Combine(cacheRoot, "Session"));
        TryDeleteDirectory(Path.Combine(cacheRoot, "Live"));
    }

    private LocalTranscriptionResult ToResult(
        string transcriptPath,
        bool fromCache,
        LocalTranscriptionOptions options)
    {
        (string engineId, string modelName) = options.EffectiveEngine switch
        {
            LocalTranscriptionEngine.GeminiTranscribe1 => ("gemini-transcribe-1", "Gemini Transcribe 1"),
            LocalTranscriptionEngine.Qwen3Asr => ("qwen3-asr-1.7b", "Qwen3-ASR 1.7B"),
            LocalTranscriptionEngine.FasterWhisperLargeV3 when ShouldUseFasterWhisper(options) => ("faster-whisper-large-v3", "Whisper Large-v3"),
            LocalTranscriptionEngine.ParakeetV3 => ("parakeet-v3", "Parakeet v3"),
            _ => (_manifest.EngineId, _manifest.ModelName)
        };
        return new(
            TimedTextService.Load(transcriptPath),
            fromCache,
            engineId,
            _manifest.EngineVersion,
            modelName,
            options.Language);
    }

    internal string CreateCacheKey(FileInfo media, LocalTranscriptionOptions options, string? stemEngineOverride = null)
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
            "mono-16khz-s16-v4-vad-overlap",
            options.CleanAudio.ToString(CultureInfo.InvariantCulture),
            $"audio-track-{Math.Max(0, options.AudioStreamIndex)}",
            "raw-v6-chunked",
            (options.SoundCaptions && SoundEventTagger.IsInstalled()).ToString(CultureInfo.InvariantCulture)
        ];
        if (options.SoundCaptions && SoundEventTagger.IsInstalled())
        {
            parts.Add("sound-cues-sdh-v2");
        }
        if (options.RemoveMusic)
        {
            string eng = string.IsNullOrWhiteSpace(stemEngineOverride) ? EnhanceCopyService.StemEngine : stemEngineOverride;
            parts.Add($"voices-only-stem-v5-{eng}");
        }
        if (!string.IsNullOrWhiteSpace(options.AudioPipelineHash))
        {
            parts.Add($"audio-pipe-{options.AudioPipelineHash}");
        }
        else if (!string.IsNullOrWhiteSpace(options.PreCleanedAudioPath))
        {
            parts.Add($"preclean-{Path.GetFileName(options.PreCleanedAudioPath)}");
        }
        if (options.TranslateToEnglish)
        {
            parts.Add("llm-translate-en-v1");
        }

        if (options.RelaxedSpeechFiltering)
        {
            // Catch quiet speech changed meaning on 21 Nov (soft speech detection, not detection off).
            parts.Add("catch-quiet-v3");
        }
        parts.Add(options.EffectiveEngine switch
        {
            LocalTranscriptionEngine.GeminiTranscribe1 => "gemini-transcribe-1-v2",
            LocalTranscriptionEngine.ParakeetV3 => "parakeet-v3-v2",
            LocalTranscriptionEngine.Qwen3Asr => "qwen3-asr-1.7b-v2",
            LocalTranscriptionEngine.FasterWhisperLargeV3 when ShouldUseFasterWhisper(options) => "fw-large-v3-v2",
            _ => "whisper-cpp-turbo-v1",
        });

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
