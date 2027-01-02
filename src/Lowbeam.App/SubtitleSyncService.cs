using System.Diagnostics;
using System.IO;
using System.Text;

namespace Lowbeam.App;

/// <summary>
/// Automatic language-agnostic subtitle synchronization powered by Rust alass-cli.exe.
/// Handles sidecar .srt/.vtt/.ass AND embedded MKV/MP4 subtitle streams, consumes cleaned
/// speech audio from AudioPipelineService when available, and always writes a non-destructive
/// &lt;stem&gt;.synced.srt copy beside the video.
/// </summary>
internal static class SubtitleSyncService
{
    internal static string? FindAlassExe()
    {
        string[] candidates =
        [
            Path.Combine(LowbeamPaths.RepoRoot, "tools", "alass", "alass-cli.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "alass", "alass-cli.exe"),
            Path.Combine(LowbeamPaths.AppDataRoot, "Components", "alass", "alass-cli.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static async Task<string> AutoSyncSubtitleAsync(
        string mediaPath,
        string? existingSubtitlePath,
        int? embeddedSubtitleStreamIndex,
        string? preCleanedAudioWavPath,
        Action<string>? status,
        CancellationToken ct)
    {
        string alassExe = FindAlassExe()
            ?? throw new FileNotFoundException("alass-cli.exe was not found under tools\\alass.");

        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        if (!ff.Ready)
        {
            throw new InvalidOperationException(ff.Summary);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "lowbeam_alass_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dir = Path.GetDirectoryName(mediaPath) ?? tempDir;
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string target = Path.Combine(dir, $"{stem}.synced.srt");
        for (int n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(dir, $"{stem}.synced ({n}).srt");
        }
        string partTarget = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.srt");

        try
        {
            // 1. Prepare reference audio (use active cleaned voice WAV if available, else extract 16 kHz mono WAV)
            string refAudio;
            if (!string.IsNullOrWhiteSpace(preCleanedAudioWavPath) && File.Exists(preCleanedAudioWavPath))
            {
                status?.Invoke("Using cleaned voice audio for subtitle alignment…");
                refAudio = preCleanedAudioWavPath;
            }
            else
            {
                status?.Invoke("Extracting speech track for alignment…");
                refAudio = Path.Combine(tempDir, "ref_audio.wav");
                await RunProcessCheckedAsync(ff.FfmpegPath,
                    ["-hide_banner", "-loglevel", "error", "-y", "-i", mediaPath, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", refAudio],
                    ct).ConfigureAwait(false);
            }

            // 2. Prepare input SRT (convert .vtt/.ass or extract embedded subtitle track via FFmpeg)
            string inputSrt = Path.Combine(tempDir, "input.srt");
            if (!string.IsNullOrWhiteSpace(existingSubtitlePath) && File.Exists(existingSubtitlePath))
            {
                string ext = Path.GetExtension(existingSubtitlePath).ToLowerInvariant();
                if (ext == ".srt")
                {
                    File.Copy(existingSubtitlePath, inputSrt, overwrite: true);
                }
                else if (ext == ".vtt")
                {
                    TimedTextDocument doc = TimedTextService.Load(existingSubtitlePath);
                    File.WriteAllText(inputSrt, LocalLlmTranslationService.BuildSrt(doc.Cues), new UTF8Encoding(false));
                }
                else
                {
                    await RunProcessCheckedAsync(ff.FfmpegPath,
                        ["-hide_banner", "-loglevel", "error", "-y", "-i", existingSubtitlePath, "-c:s", "srt", inputSrt],
                        ct).ConfigureAwait(false);
                }
            }
            else
            {
                status?.Invoke("Extracting embedded subtitle stream…");
                int subIdx = Math.Max(0, embeddedSubtitleStreamIndex ?? 0);
                await RunProcessCheckedAsync(ff.FfmpegPath,
                    ["-hide_banner", "-loglevel", "error", "-y", "-i", mediaPath, "-map", $"0:s:{subIdx}", "-c:s", "srt", inputSrt],
                    ct).ConfigureAwait(false);
            }

            if (!File.Exists(inputSrt) || new FileInfo(inputSrt).Length < 10)
            {
                throw new InvalidDataException("No subtitle file or embedded subtitle track was found to sync.");
            }

            // 3. Run alass-cli (handles both linear offset AND non-linear commercial/scene cuts!)
            status?.Invoke("Aligning subtitles to speech with alass…");
            string syncedTmp = Path.Combine(tempDir, "synced.srt");
            await RunProcessCheckedAsync(alassExe, [refAudio, inputSrt, syncedTmp], ct).ConfigureAwait(false);

            if (!File.Exists(syncedTmp) || new FileInfo(syncedTmp).Length < 10)
            {
                throw new InvalidDataException("alass did not produce a synced subtitle file.");
            }

            File.Copy(syncedTmp, partTarget, overwrite: true);
            File.Move(partTarget, target, overwrite: false);
            LowbeamLog.Job("SubtitleSync", $"Synced {Path.GetFileName(mediaPath)} -> {Path.GetFileName(target)} (cleanedAudio={!string.IsNullOrWhiteSpace(preCleanedAudioWavPath)})");
            return target;
        }
        finally
        {
            try { if (File.Exists(partTarget)) File.Delete(partTarget); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task RunProcessCheckedAsync(string exe, string[] args, CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(exe)}.");
        GpuJobCoordinator.Shared.RegisterProcess(p.Id);
        try
        {
            Task<string> outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            string stdout = (await outTask.ConfigureAwait(false)).Trim();
            string stderr = (await errTask.ConfigureAwait(false)).Trim();
            if (p.ExitCode != 0)
            {
                string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                    ? $"{Path.GetFileName(exe)} exited with code {p.ExitCode}."
                    : detail);
            }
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
}
