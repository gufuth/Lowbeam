using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal enum VideoRepairMode
{
    QuickLossless,
    RebuildSyncAndAudio,
    FixSpeed,
    UntruncRescue
}

internal sealed record VideoDiagnosis(
    bool CanOpen,
    string Summary,
    VideoRepairMode RecommendedMode,
    string RecommendationReason,
    double VideoDurationSec,
    double AudioDurationSec,
    string AudioCodec,
    double? MeanVolumeDb,
    double SuggestedSpeedFactor);

/// <summary>Non-destructive repair for corrupted, sped-up, out-of-sync, or truncated videos.</summary>
internal static class VideoRepairService
{
    internal static string? FindUntruncExe()
    {
        string[] candidates =
        [
            Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Untrunc", "untrunc_x64", "untrunc.exe"),
            Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Untrunc", "untrunc.exe"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static string BuildAtempoChain(double speedFactor)
    {
        double s = Math.Clamp(speedFactor, 0.25, 4.0);
        List<string> stages = [];
        while (s < 0.5)
        {
            stages.Add("atempo=0.5");
            s /= 0.5;
        }
        while (s > 2.0)
        {
            stages.Add("atempo=2.0");
            s /= 2.0;
        }
        stages.Add($"atempo={s.ToString("0.0###", CultureInfo.InvariantCulture)}");
        return string.Join(',', stages);
    }

    internal static async Task<VideoDiagnosis> DiagnoseAsync(string ffmpegPath, string mediaPath, CancellationToken ct)
    {
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpegPath) ?? string.Empty, "ffprobe.exe");
        if (!File.Exists(ffprobe)) ffprobe = "ffprobe";

        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = ffprobe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string a in new[]
            {
                "-v", "error", "-show_entries",
                "format=duration:stream=index,codec_type,codec_name,width,height,r_frame_rate,duration",
                "-of", "json", mediaPath
            })
            {
                psi.ArgumentList.Add(a);
            }

            using Process? p = Process.Start(psi);
            if (p is null)
            {
                return new(false, "Could not inspect file.", VideoRepairMode.UntruncRescue,
                    "File inspector could not start — try Rescue unplayable file if it won't open.", 0, 0, string.Empty, null, 1.0);
            }

            Task<string> outTask = p.StandardOutput.ReadToEndAsync(ct);
            _ = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            string json = await outTask.ConfigureAwait(false);
            if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            {
                return new(false, "Unreadable container or missing header.", VideoRepairMode.UntruncRescue,
                    "Video header is unreadable or cut off — Rescue unplayable file (untrunc) is recommended.", 0, 0, string.Empty, null, 1.0);
            }

            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("streams", out JsonElement streams))
            {
                return new(false, "No media streams found.", VideoRepairMode.UntruncRescue,
                    "Video header is unreadable or cut off — Rescue unplayable file (untrunc) is recommended.", 0, 0, string.Empty, null, 1.0);
            }

            double fmtDur = 0;
            if (doc.RootElement.TryGetProperty("format", out JsonElement fmt) &&
                fmt.TryGetProperty("duration", out JsonElement fdEl) &&
                double.TryParse(fdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fd))
            {
                fmtDur = fd;
            }

            string vCodec = string.Empty, aCodec = string.Empty, vFps = string.Empty;
            int w = 0, h = 0;
            double vDur = 0, aDur = 0;
            bool hasVideo = false, hasAudio = false;

            foreach (JsonElement st in streams.EnumerateArray())
            {
                string type = st.TryGetProperty("codec_type", out JsonElement ctEl) ? ctEl.GetString() ?? string.Empty : string.Empty;
                string codec = st.TryGetProperty("codec_name", out JsonElement cnEl) ? cnEl.GetString() ?? string.Empty : string.Empty;
                double dur = 0;
                if (st.TryGetProperty("duration", out JsonElement dEl) &&
                    double.TryParse(dEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDur))
                {
                    dur = parsedDur;
                }

                if (type == "video" && !hasVideo)
                {
                    hasVideo = true;
                    vCodec = codec;
                    vDur = dur > 0 ? dur : fmtDur;
                    if (st.TryGetProperty("width", out JsonElement wEl)) wEl.TryGetInt32(out w);
                    if (st.TryGetProperty("height", out JsonElement hEl)) hEl.TryGetInt32(out h);
                    if (st.TryGetProperty("r_frame_rate", out JsonElement fEl)) vFps = fEl.GetString() ?? string.Empty;
                }
                else if (type == "audio" && !hasAudio)
                {
                    hasAudio = true;
                    aCodec = codec;
                    aDur = dur > 0 ? dur : fmtDur;
                }
            }

            if (!hasVideo)
            {
                return new(false, "No readable video stream.", VideoRepairMode.UntruncRescue,
                    "Video header is unreadable or cut off — Rescue unplayable file (untrunc) is recommended.", 0, aDur, aCodec, null, 1.0);
            }

            double? meanDb = hasAudio ? await ProbeMeanVolumeDbAsync(ffmpegPath, mediaPath, ct).ConfigureAwait(false) : null;
            string summary = $"{vCodec.ToUpperInvariant()} {w}×{h}" +
                (hasAudio ? $" · {aCodec} audio" + (meanDb is double db ? $" ({db:0.0} dB)" : string.Empty) : " · no audio");

            if (vDur > 1.0 && aDur > 1.0)
            {
                double ratio = vDur / aDur;
                if (ratio < 0.85 || ratio > 1.15)
                {
                    double factor = Math.Clamp(ratio, 0.25, 4.0);
                    return new(true, summary, VideoRepairMode.FixSpeed,
                        $"Video ({vDur:0.0}s) and audio ({aDur:0.0}s) lengths don't match — Fix wrong playback speed ({factor:0.##}×) is recommended.",
                        vDur, aDur, aCodec, meanDb, factor);
                }
            }

            bool weirdAudio = hasAudio && (aCodec is "truehd" or "mlp" or "dts" or "ac3" or "eac3" || aCodec.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase));
            bool quietAudio = meanDb is double mdb && mdb < -30.0;
            if (weirdAudio || quietAudio)
            {
                string reason = weirdAudio && quietAudio
                    ? $"Unusual {aCodec} audio in MP4 and very quiet ({meanDb:0.0} dB) — Rebuild sound & sync + Boost volume is recommended."
                    : weirdAudio
                        ? $"Unusual {aCodec} audio in MP4 can fail in players — Rebuild sound & sync (clean AAC) is recommended."
                        : $"Audio is very quiet ({meanDb:0.0} dB) — Rebuild sound & sync + Boost volume is recommended.";
                return new(true, summary, VideoRepairMode.RebuildSyncAndAudio, reason, vDur, aDur, aCodec, meanDb, 1.0);
            }

            return new(true, summary, VideoRepairMode.QuickLossless,
                "File streams look intact — try Quick fix (~2s, zero quality loss) first for freezes or scrubbing glitches.",
                vDur, aDur, aCodec, meanDb, 1.0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new(false, "Could not inspect file.", VideoRepairMode.UntruncRescue,
                "Video header is unreadable — Rescue unplayable file (untrunc) is recommended.", 0, 0, string.Empty, null, 1.0);
        }
    }

    private static async Task<double?> ProbeMeanVolumeDbAsync(string ffmpegPath, string mediaPath, CancellationToken ct)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (string a in new[] { "-hide_banner", "-nostats", "-t", "10", "-i", mediaPath, "-vn", "-af", "volumedetect", "-f", "null", "NUL" })
            {
                psi.ArgumentList.Add(a);
            }
            using Process? p = Process.Start(psi);
            if (p is null) return null;
            string err = await p.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            Match m = Regex.Match(err, @"mean_volume:\s*([+-]?\d+(?:\.\d+)?)\s*dB");
            return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double db)
                ? db
                : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<string> RepairTimestampsAndSyncAsync(
        string ffmpegPath,
        string corruptedPath,
        bool fixSpeedAndAudio,
        Action<string>? status,
        CancellationToken ct,
        double speedFactor = 1.0,
        bool boostQuietAudio = false,
        bool adjustAudioSpeed = true,
        bool deinterlace = false,
        bool ivtc = false,
        bool deClip = false)
    {
        string dir = Path.GetDirectoryName(corruptedPath)!;
        string stem = Path.GetFileNameWithoutExtension(corruptedPath);
        string target = Path.Combine(dir, $"{stem} (repaired).mp4");
        for (int n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(dir, $"{stem} (repaired {n}).mp4");
        }
        string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");

        bool changeSpeed = Math.Abs(speedFactor - 1.0) > 0.02;
        bool reencode = fixSpeedAndAudio || changeSpeed || boostQuietAudio || deinterlace || ivtc || deClip;

        async Task<string> RunRepairCoreAsync(GpuJobContext? ctx, CancellationToken token)
        {
            try
            {
                string startMsg = changeSpeed
                    ? $"Re-timing video speed ({speedFactor:0.##}×) and rebuilding sound…"
                    : reencode
                        ? "Rebuilding timestamps, frame pacing, and clean 2-pass audio…"
                        : "Remuxing container and rebuilding timestamps (lossless)…";
                status?.Invoke(startMsg);
                ctx?.ReportProgress(10, startMsg);

                List<string> afParts = ["aresample=async=1:first_pts=0"];
                if (changeSpeed && adjustAudioSpeed)
                {
                    afParts.Add(BuildAtempoChain(speedFactor));
                }
                if (boostQuietAudio)
                {
                    status?.Invoke("Measuring loudness (EBU R128 Pass 1/2)…");
                    ctx?.ReportProgress(18, "Measuring loudness (EBU R128 Pass 1/2)…");
                    string twoPass = await AudioPipelineService.BuildTwoPassLoudnormFilterAsync(
                        ffmpegPath, corruptedPath, includeDeClip: deClip, includeHighpass: true, ct: token).ConfigureAwait(false);
                    afParts.Add(twoPass);
                }
                else if (deClip)
                {
                    afParts.Add("adeclip");
                }
                string afChain = string.Join(',', afParts);
                List<string> vfParts = [];
                if (ivtc)
                {
                    vfParts.Add("fieldmatch,decimate");
                }
                else if (deinterlace)
                {
                    vfParts.Add("bwdif=mode=0:parity=-1:deint=all");
                }
                if (changeSpeed)
                {
                    vfParts.Add($"setpts={(1.0 / Math.Clamp(speedFactor, 0.25, 4.0)).ToString("0.####", CultureInfo.InvariantCulture)}*PTS");
                }
                if (reencode)
                {
                    // yuv420p needs even width and height; odd sizes (e.g. 161x120) otherwise fail.
                    vfParts.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
                }
                string vfChain = string.Join(',', vfParts);

                ProcessStartInfo psi = new()
                {
                    FileName = ffmpegPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                foreach (string a in new[]
                {
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err",
                    "-i", corruptedPath, "-map", "0:v:0?", "-map", "0:a:0?"
                })
                {
                    psi.ArgumentList.Add(a);
                }

                if (reencode)
                {
                    if (!string.IsNullOrEmpty(vfChain))
                    {
                        psi.ArgumentList.Add("-vf");
                        psi.ArgumentList.Add(vfChain);
                    }
                    foreach (string a in new[]
                    {
                        "-fps_mode", "cfr",
                        "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                        "-af", afChain,
                        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                    })
                    {
                        psi.ArgumentList.Add(a);
                    }
                }
                else
                {
                    foreach (string a in new[] { "-c", "copy", "-movflags", "+faststart", temp })
                    {
                        psi.ArgumentList.Add(a);
                    }
                }

                int primaryCode;
                string err;
                using (Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg."))
                {
                    if (ctx is not null) ctx.TrackProcess(p);
                    else GpuJobCoordinator.Shared.RegisterProcess(p.Id);
                    Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                    try
                    {
                        await p.WaitForExitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                        throw;
                    }
                    finally
                    {
                        if (ctx is not null) ctx.UntrackProcess(p);
                        else GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
                    }
                    primaryCode = p.ExitCode;
                    err = (await errTask.ConfigureAwait(false)).Trim();
                }

                if ((primaryCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024) && reencode)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                    ctx?.ReportProgress(55, "Falling back to CPU H.264 repair…");
                    ProcessStartInfo fallback = new()
                    {
                        FileName = ffmpegPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true
                    };
                    foreach (string a in new[]
                    {
                        "-hide_banner", "-loglevel", "error", "-y",
                        "-fflags", "+genpts+discardcorrupt", "-err_detect", "ignore_err",
                        "-i", corruptedPath, "-map", "0:v:0?", "-map", "0:a:0?"
                    })
                    {
                        fallback.ArgumentList.Add(a);
                    }
                    if (!string.IsNullOrEmpty(vfChain))
                    {
                        fallback.ArgumentList.Add("-vf");
                        fallback.ArgumentList.Add(vfChain);
                    }
                    foreach (string a in new[]
                    {
                        "-fps_mode", "cfr", "-c:v", "libx264", "-crf", "18", "-preset", "fast", "-pix_fmt", "yuv420p",
                        "-af", afChain, "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                    })
                    {
                        fallback.ArgumentList.Add(a);
                    }
                    using Process p2 = Process.Start(fallback) ?? throw new InvalidOperationException("Could not start ffmpeg fallback.");
                    if (ctx is not null) ctx.TrackProcess(p2);
                    else GpuJobCoordinator.Shared.RegisterProcess(p2.Id);
                    Task<string> err2Task = p2.StandardError.ReadToEndAsync(CancellationToken.None);
                    try
                    {
                        await p2.WaitForExitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!p2.HasExited) p2.Kill(entireProcessTree: true); } catch { }
                        throw;
                    }
                    finally
                    {
                        if (ctx is not null) ctx.UntrackProcess(p2);
                        else GpuJobCoordinator.Shared.UnregisterProcess(p2.Id);
                    }
                    err = (await err2Task.ConfigureAwait(false)).Trim();
                    if (p2.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException(string.IsNullOrWhiteSpace(err) ? "Video repair failed." : err);
                    }
                }
                else if (primaryCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                {
                    throw new InvalidDataException(string.IsNullOrWhiteSpace(err) ? "Container remux failed — try Rebuild sound & sync or Rescue." : err);
                }

                File.Move(temp, target, overwrite: false);
                return target;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            }
        }

        if (reencode && !GpuJobCoordinator.Shared.IsCurrentFlowHoldingGate)
        {
            return await GpuJobCoordinator.Shared.EnqueueAsync(
                "Repair video",
                Path.GetFileName(corruptedPath),
                (ctx, token) => RunRepairCoreAsync(ctx, token),
                ct,
                r => r).ConfigureAwait(false);
        }

        return await RunRepairCoreAsync(null, ct).ConfigureAwait(false);
    }

    internal static async Task<string> RepairTruncatedWithUntruncAsync(
        string corruptedPath,
        string referenceHealthyPath,
        Action<string>? status,
        CancellationToken ct)
    {
        string untruncExe = FindUntruncExe()
            ?? throw new InvalidOperationException("untrunc.exe is not installed under %LOCALAPPDATA%\\Lowbeam\\Components\\Untrunc.");

        string dir = Path.GetDirectoryName(corruptedPath)!;
        string stem = Path.GetFileNameWithoutExtension(corruptedPath);
        string ext = Path.GetExtension(corruptedPath);
        string target = Path.Combine(dir, $"{stem} (recovered){ext}");
        for (int n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(dir, $"{stem} (recovered {n}){ext}");
        }

        string workDir = Path.Combine(Path.GetTempPath(), "lowbeam_untrunc_" + Guid.NewGuid().ToString("N"));
        string partTarget = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part" + ext);
        Directory.CreateDirectory(workDir);
        try
        {
            status?.Invoke("Copying corrupted file to staging folder (original untouched)…");
            string stagedCorrupt = Path.Combine(workDir, Path.GetFileName(corruptedPath));
            File.Copy(corruptedPath, stagedCorrupt, overwrite: true);

            status?.Invoke("Rebuilding MP4/MOV moov atom with untrunc…");
            ProcessStartInfo psi = new()
            {
                FileName = untruncExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = workDir
            };
            psi.ArgumentList.Add(referenceHealthyPath);
            psi.ArgumentList.Add(stagedCorrupt);

            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start untrunc.exe.");
            GpuJobCoordinator.Shared.RegisterProcess(p.Id);
            Task<string> outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await p.WaitForExitAsync(ct).ConfigureAwait(false);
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
            string outText = await outTask.ConfigureAwait(false);
            string errText = await errTask.ConfigureAwait(false);

            string? fixedFile = FindRecoveredFile(workDir, stagedCorrupt);
            if (fixedFile is null)
            {
                throw new InvalidDataException(string.IsNullOrWhiteSpace(errText)
                    ? $"untrunc could not recover the file. {outText}".Trim()
                    : errText.Trim());
            }

            // Stage onto destination volume before atomic rename to avoid cross-volume partial copies.
            File.Copy(fixedFile, partTarget, overwrite: true);
            File.Move(partTarget, target, overwrite: false);
            return target;
        }
        finally
        {
            try { if (File.Exists(partTarget)) File.Delete(partTarget); } catch (IOException) { }
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch (IOException) { }
        }
    }

    internal static string? FindRecoveredFile(string workDir, string stagedCorruptPath) =>
        Directory.EnumerateFiles(workDir, "*_fixed*")
            .FirstOrDefault(f =>
                !string.Equals(f, stagedCorruptPath, StringComparison.OrdinalIgnoreCase) &&
                new FileInfo(f).Length > 1024);
}
