using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal sealed record AudioStageChain(
    string BaseMode = "original",        // "original" | "stem" | "sam_audio"
    string StemEngine = "bandit_v2",     // bandit_v2 | stem_fission_small | stem_fission_large | bs_roformer | bandit_dnr | mel_band_roformer | bandit_roformer_unison
    string? SamPrompt = null,
    string SamAction = "remove",         // "remove" | "keep"
    bool DeClip = false,                 // FFmpeg adeclip (0% GPU)
    string DeReverb = "off",             // "off" | "stem_fission_dereverb" | "mossformer2"
    bool BandwidthRescue = false)        // LavaSR v2 48k
{
    internal bool HasOfflineStages =>
        !string.Equals(BaseMode, "original", StringComparison.OrdinalIgnoreCase)
        || DeClip
        || !string.Equals(DeReverb, "off", StringComparison.OrdinalIgnoreCase)
        || BandwidthRescue;

    internal string CanonicalDescriptor()
        => $"{BaseMode}|{StemEngine}|{SamPrompt ?? ""}|{SamAction}|declip={DeClip}|dereverb={DeReverb}|bwe={BandwidthRescue}";

    internal string ShortSummary()
    {
        List<string> parts = [];
        if (DeClip) parts.Add("De-Clip");
        if (BaseMode == "stem") parts.Add(StemEngine switch
        {
            "stem_fission_small" => "Meta Stem-Fission Fast",
            "stem_fission_large" => "Meta Stem-Fission Studio",
            "bandit_v2" => "No Music & Singing",
            "bandit_roformer_unison" => "Max Singing Removal",
            "bs_roformer" => "BS-RoFormer 1297",
            _ => "Stems"
        });
        else if (BaseMode == "sam_audio" && !string.IsNullOrWhiteSpace(SamPrompt))
            parts.Add($"SAM-Audio ({SamAction}: {SamPrompt})");
        if (DeReverb == "stem_fission_dereverb") parts.Add("Studio De-Reverb (Meta)");
        else if (DeReverb == "mossformer2") parts.Add("De-Reverb (MossFormer2)");
        if (BandwidthRescue) parts.Add("48 kHz Voice Rescue");
        return parts.Count == 0 ? "Original audio" : string.Join(" → ", parts);
    }
}

internal sealed record PreparedAudioResult(
    string PreparedWavPath,
    string? ResidualMusicWavPath,
    string PipelineHash,
    string Summary);

/// <summary>
/// Two-tier harmonic audio pipeline:
/// - Tier 1 (PlaybackEqStage): 0%-GPU live libmpv filters (VoiceBoost, NightMode, LiveHiss, AutoLevel).
///   Never hashes into subtitles and never triggers heavy GPU work.
/// - Tier 2 (OfflineAudioStage): Ordered composable 48 kHz WAV chain
///   (De-Clip -> Separate/SAM-Audio -> De-Reverb -> LavaSR 48k -> optional 2-pass EBU R128 loudnorm)
///   producing ONE canonical hash + PreparedAudioWav that feeds Live Playback, Subtitles, alass Auto-Sync, and Voice Dub.
///   Intermediate stage WAVs are deleted immediately after writing the final output to protect the 8 GB LRU cap.
/// </summary>
internal static partial class AudioPipelineService
{
    [GeneratedRegex(@"PROGRESS\s+(\d{1,3})\|(.*)$", RegexOptions.Compiled)]
    private static partial Regex ProgressRegex();

    internal static string ComputePipelineHash(string mediaPath, AudioStageChain chain)
    {
        FileInfo fi = new(mediaPath);
        string raw = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{chain.CanonicalDescriptor()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
    }

    internal static string CacheDirectoryFor(string pipelineHash)
        => Path.Combine(LowbeamPaths.AppDataRoot, "cache", "audio_pipeline", pipelineHash);

    internal static string? TryGetCachedPreparedWav(string mediaPath, AudioStageChain chain)
    {
        if (!chain.HasOfflineStages || !File.Exists(mediaPath)) return null;
        string hash = ComputePipelineHash(mediaPath, chain);
        string wav = Path.Combine(CacheDirectoryFor(hash), "prepared_48k.wav");
        return File.Exists(wav) && new FileInfo(wav).Length > 4096 ? wav : null;
    }

    /// <summary>
    /// True 2-pass linear EBU R128 loudness normalization (optionally preceded by FFmpeg adeclip).
    /// Replaces single-pass dynamic loudnorm to eliminate volume pumping.
    /// </summary>
    internal static async Task<string> BuildTwoPassLoudnormFilterAsync(
        string ffmpegPath,
        string inputPath,
        bool includeDeClip,
        bool includeHighpass,
        double targetI = -16.0,
        double targetTp = -1.5,
        double targetLra = 11.0,
        CancellationToken ct = default)
    {
        List<string> prefix = [];
        if (includeDeClip) prefix.Add("adeclip");
        if (includeHighpass) prefix.Add("highpass=f=80");
        string preStr = prefix.Count > 0 ? string.Join(',', prefix) + "," : string.Empty;
        string measureFilter = $"{preStr}loudnorm=I={targetI.ToString("0.#", CultureInfo.InvariantCulture)}:TP={targetTp.ToString("0.#", CultureInfo.InvariantCulture)}:LRA={targetLra.ToString("0.#", CultureInfo.InvariantCulture)}:print_format=json";

        ProcessStartInfo psi = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string a in new[] { "-hide_banner", "-i", inputPath, "-vn", "-af", measureFilter, "-f", "null", "NUL" })
        {
            psi.ArgumentList.Add(a);
        }

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg for loudness pass 1.");
        GpuJobCoordinator.Shared.RegisterProcess(p.Id);
        try
        {
            Task<string> outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await outTask.ConfigureAwait(false);
            string err = await errTask.ConfigureAwait(false);

            int braceStart = err.LastIndexOf('{');
            int braceEnd = err.LastIndexOf('}');
            if (braceStart >= 0 && braceEnd > braceStart)
            {
                string json = err[braceStart..(braceEnd + 1)];
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                string? mI = root.TryGetProperty("input_i", out var vI) ? vI.GetString() : null;
                string? mTp = root.TryGetProperty("input_tp", out var vTp) ? vTp.GetString() : null;
                string? mLra = root.TryGetProperty("input_lra", out var vLra) ? vLra.GetString() : null;
                string? mThresh = root.TryGetProperty("input_thresh", out var vTh) ? vTh.GetString() : null;
                string? mOffset = root.TryGetProperty("target_offset", out var vOff) ? vOff.GetString() : null;
                if (IsFiniteNumber(mI) && IsFiniteNumber(mTp) && IsFiniteNumber(mLra) && IsFiniteNumber(mThresh) && IsFiniteNumber(mOffset))
                {
                    return $"{preStr}loudnorm=I={targetI.ToString("0.#", CultureInfo.InvariantCulture)}:TP={targetTp.ToString("0.#", CultureInfo.InvariantCulture)}:LRA={targetLra.ToString("0.#", CultureInfo.InvariantCulture)}:measured_I={mI}:measured_TP={mTp}:measured_LRA={mLra}:measured_thresh={mThresh}:offset={mOffset}:linear=true";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LowbeamLog.JobFailure("AudioPipeline", "2-pass loudnorm measurement failed; falling back to single-pass", ex: ex);
        }
        finally
        {
            GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
        }

        return $"{preStr}loudnorm=I={targetI.ToString("0.#", CultureInfo.InvariantCulture)}:TP={targetTp.ToString("0.#", CultureInfo.InvariantCulture)}:LRA={targetLra.ToString("0.#", CultureInfo.InvariantCulture)}";
    }

    private static bool IsFiniteNumber(string? s)
        => !string.IsNullOrWhiteSpace(s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d);

    /// <summary>
    /// Runs Meta Stem Fission (dereverb-v1-Large, v1-Small, or v1-Large) cleanly under GpuJobCoordinator.Shared.
    /// </summary>
    internal static async Task<(string VocalsPath, string? MusicPath)> RunStemFissionAsync(
        string mediaPath,
        string modelName,
        string outputPath,
        string? musicOutputPath,
        bool muxVideo,
        double startSeconds,
        double? durationSeconds,
        Action<double, string>? progress,
        CancellationToken ct)
    {
        string script = Path.Combine(LowbeamPaths.RepoRoot, "python", "stem_fission_run.py");
        if (!File.Exists(script))
        {
            throw new FileNotFoundException("Meta Stem Fission runner script is missing.", script);
        }
        if (!File.Exists(LowbeamPaths.AudioPython))
        {
            throw new FileNotFoundException("Audio Python runtime is missing.", LowbeamPaths.AudioPython);
        }

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        string jobTitle = modelName == "dereverb-v1-Large" ? "Studio De-Reverb (Meta)" : $"Stem Fission ({modelName})";

        async Task<(string, string?)> RunCoreAsync(GpuJobContext? ctx, CancellationToken token)
        {
            ProcessStartInfo psi = new()
            {
                FileName = LowbeamPaths.AudioPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add("--input");
            psi.ArgumentList.Add(mediaPath);
            psi.ArgumentList.Add("--output");
            psi.ArgumentList.Add(outputPath);
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(modelName);
            if (!string.IsNullOrWhiteSpace(musicOutputPath))
            {
                psi.ArgumentList.Add("--music-output");
                psi.ArgumentList.Add(musicOutputPath);
            }
            if (muxVideo)
            {
                psi.ArgumentList.Add("--mux-video");
            }
            if (startSeconds > 0.01)
            {
                psi.ArgumentList.Add("--start");
                psi.ArgumentList.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            }
            if (durationSeconds is > 0.1)
            {
                psi.ArgumentList.Add("--seconds");
                psi.ArgumentList.Add(durationSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture));
            }
            if (ff.Ready)
            {
                psi.ArgumentList.Add("--ffmpeg");
                psi.ArgumentList.Add(ff.FfmpegPath);
            }

            using Process p = new() { StartInfo = psi };
            if (!p.Start())
            {
                throw new InvalidOperationException("Could not start stem_fission_run.py");
            }
            if (ctx is not null) ctx.TrackProcess(p);
            else GpuJobCoordinator.Shared.RegisterProcess(p.Id);
            using CancellationTokenRegistration reg = token.Register(() =>
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            });
            try
            {
                Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                while (await p.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                {
                    Match m = ProgressRegex().Match(line);
                    if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        string detail = m.Groups[2].Value.Trim();
                        ctx?.ReportProgress(pct, detail);
                        progress?.Invoke(pct, detail);
                    }
                }
                await p.WaitForExitAsync(token).ConfigureAwait(false);
                string err = (await errTask.ConfigureAwait(false)).Trim();
                if (p.ExitCode != 0 || !File.Exists(outputPath))
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"Stem Fission exited {p.ExitCode}." : err);
                }
                return (outputPath, !string.IsNullOrWhiteSpace(musicOutputPath) && File.Exists(musicOutputPath) ? musicOutputPath : null);
            }
            finally
            {
                if (ctx is not null) ctx.UntrackProcess(p);
                else GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
            }
        }

        if (GpuJobCoordinator.Shared.IsCurrentFlowHoldingGate)
        {
            return await RunCoreAsync(null, ct).ConfigureAwait(false);
        }
        return await GpuJobCoordinator.Shared.EnqueueAsync(
            jobTitle,
            Path.GetFileName(mediaPath),
            (ctx, token) => RunCoreAsync(ctx, token),
            ct,
            r => r.Item1).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes an ordered composable OfflineAudioStage chain and returns ONE cached 48 kHz WAV
    /// (cleaning up all intermediate stage WAVs immediately).
    /// </summary>
    internal static async Task<PreparedAudioResult> PrepareChainAsync(
        string mediaPath,
        AudioStageChain chain,
        Action<double, string>? progress,
        CancellationToken ct)
    {
        string hash = ComputePipelineHash(mediaPath, chain);
        string cacheDir = CacheDirectoryFor(hash);
        Directory.CreateDirectory(cacheDir);
        string finalWav = Path.Combine(cacheDir, "prepared_48k.wav");
        string residualMusic = Path.Combine(cacheDir, "music.wav");

        if (File.Exists(finalWav) && new FileInfo(finalWav).Length > 4096)
        {
            return new PreparedAudioResult(
                finalWav,
                File.Exists(residualMusic) ? residualMusic : null,
                hash,
                chain.ShortSummary());
        }

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        if (!ff.Ready)
        {
            throw new InvalidOperationException(ff.Summary);
        }

        string stageDir = Path.Combine(Path.GetTempPath(), "lowbeam_audiopipe_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageDir);
        try
        {
            string current = mediaPath;
            string? musicOut = null;

            // Stage 1: Optional De-Clip (0% GPU)
            if (chain.DeClip)
            {
                progress?.Invoke(10, "Repairing clipped peaks (adeclip)…");
                string declipped = Path.Combine(stageDir, "stage1_declip.wav");
                await RunSimpleFfmpegAsync(ff.FfmpegPath,
                    ["-hide_banner", "-loglevel", "error", "-y", "-i", current, "-vn", "-af", "adeclip", "-ac", "2", "-ar", "48000", "-c:a", "pcm_s24le", declipped],
                    ct).ConfigureAwait(false);
                current = declipped;
            }

            // Stage 2: Base Separation or SAM-Audio
            if (chain.BaseMode == "stem")
            {
                if (chain.StemEngine is "stem_fission_small" or "stem_fission_large")
                {
                    string model = chain.StemEngine == "stem_fission_large" ? "v1-Large" : "v1-Small";
                    string sepWav = Path.Combine(stageDir, "stage2_stem.wav");
                    string sepMusic = Path.Combine(stageDir, "stage2_music.wav");
                    await RunStemFissionAsync(current, model, sepWav, sepMusic, muxVideo: false, 0, null,
                        (p, m) => progress?.Invoke(15 + p * 0.40, m), ct).ConfigureAwait(false);
                    current = sepWav;
                    if (File.Exists(sepMusic))
                    {
                        File.Copy(sepMusic, residualMusic, overwrite: true);
                        musicOut = residualMusic;
                    }
                }
                else
                {
                    (string? voiceStem, string? reason) = await EnhanceCopyService.SeparateWholeFilmAsync(
                        current, 7200.0, ct, chain.StemEngine).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(voiceStem) || !File.Exists(voiceStem))
                    {
                        throw new InvalidOperationException(reason ?? "Could not separate stems.");
                    }
                    string musicStem = EnhanceCopyService.MusicOffMusicPath(current, chain.StemEngine);
                    current = voiceStem;
                    if (File.Exists(musicStem))
                    {
                        File.Copy(musicStem, residualMusic, overwrite: true);
                        musicOut = residualMusic;
                    }
                }
            }
            else if (chain.BaseMode == "sam_audio" && !string.IsNullOrWhiteSpace(chain.SamPrompt))
            {
                string samWav = await EnhanceCopyService.RunSamAudioAsync(
                    current, chain.SamPrompt, chain.SamAction == "keep", "base",
                    0.0, 0.0, true,
                    s => progress?.Invoke(45, s), ct).ConfigureAwait(false);
                current = samWav;
            }

            // Stage 3: De-Reverb (Meta dereverb-v1-Large or MossFormer2)
            if (chain.DeReverb == "stem_fission_dereverb")
            {
                string derevWav = Path.Combine(stageDir, "stage3_dereverb.wav");
                await RunStemFissionAsync(current, "dereverb-v1-Large", derevWav, null, muxVideo: false, 0, null,
                    (p, m) => progress?.Invoke(55 + p * 0.25, m), ct).ConfigureAwait(false);
                current = derevWav;
            }
            else if (chain.DeReverb == "mossformer2")
            {
                string mossWav = Path.Combine(stageDir, "stage3_moss.wav");
                await RunPythonScriptAsync(
                    LowbeamPaths.AudioPython,
                    [Path.Combine(LowbeamPaths.RepoRoot, "python", "mossformer_rescue.py"), "--input", current, "--output", mossWav],
                    "De-Reverb (MossFormer2)", Path.GetFileName(mediaPath),
                    (p, m) => progress?.Invoke(55 + p * 0.25, m), ct).ConfigureAwait(false);
                current = mossWav;
            }

            // Stage 4: Bandwidth Rescue (LavaSR v2 48 kHz)
            if (chain.BandwidthRescue)
            {
                string bweWav = Path.Combine(stageDir, "stage4_lavasr.wav");
                await RunPythonScriptAsync(
                    LowbeamPaths.AudioPython,
                    [LowbeamPaths.LavaSrScript, "--input", current, "--output", bweWav],
                    "48 kHz Voice Rescue (LavaSR)", Path.GetFileName(mediaPath),
                    (p, m) => progress?.Invoke(80 + p * 0.15, m), ct).ConfigureAwait(false);
                current = bweWav;
            }

            // Normalize final output to 48 kHz PCM WAV atomically in cache
            string partFinal = finalWav + ".part.wav";
            try
            {
                await RunSimpleFfmpegAsync(ff.FfmpegPath,
                    ["-hide_banner", "-loglevel", "error", "-y", "-i", current, "-vn", "-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le", partFinal],
                    ct).ConfigureAwait(false);
                File.Move(partFinal, finalWav, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(partFinal)) File.Delete(partFinal); } catch { }
            }

            LowbeamCacheManager.PruneToBudget();
            return new PreparedAudioResult(finalWav, musicOut, hash, chain.ShortSummary());
        }
        finally
        {
            // Immediately discard intermediate stage WAVs so multi-stage chains never bloat disk cache.
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    private static async Task RunSimpleFfmpegAsync(string ffmpegPath, string[] args, CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        GpuJobCoordinator.Shared.RegisterProcess(p.Id);
        try
        {
            Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            string err = (await errTask.ConfigureAwait(false)).Trim();
            if (p.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"ffmpeg exited {p.ExitCode}" : err);
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
        }
    }

    private static async Task RunPythonScriptAsync(
        string pyExe, string[] args, string title, string detail, Action<double, string>? progress, CancellationToken ct)
    {
        async Task RunCoreAsync(GpuJobContext? ctx, CancellationToken token)
        {
            ProcessStartInfo psi = new()
            {
                FileName = pyExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-I");
            foreach (string a in args) psi.ArgumentList.Add(a);
            using Process p = new() { StartInfo = psi };
            if (!p.Start()) throw new InvalidOperationException($"Could not start {title}.");
            if (ctx is not null) ctx.TrackProcess(p);
            else GpuJobCoordinator.Shared.RegisterProcess(p.Id);
            using CancellationTokenRegistration reg = token.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
            try
            {
                Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                while (await p.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                {
                    Match m = ProgressRegex().Match(line);
                    if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        string msg = m.Groups[2].Value.Trim();
                        ctx?.ReportProgress(pct, msg);
                        progress?.Invoke(pct, msg);
                    }
                }
                await p.WaitForExitAsync(token).ConfigureAwait(false);
                string err = (await errTask.ConfigureAwait(false)).Trim();
                if (p.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"{title} failed ({p.ExitCode})." : err);
            }
            finally
            {
                if (ctx is not null) ctx.UntrackProcess(p);
                else GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
            }
        }

        if (GpuJobCoordinator.Shared.IsCurrentFlowHoldingGate)
            await RunCoreAsync(null, ct).ConfigureAwait(false);
        else
            await GpuJobCoordinator.Shared.EnqueueAsync(title, detail, async (ctx, t) => { await RunCoreAsync(ctx, t).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
    }
}
