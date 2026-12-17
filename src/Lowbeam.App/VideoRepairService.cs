using System.Diagnostics;
using System.IO;

namespace Lowbeam.App;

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

    internal static async Task<string> RepairTimestampsAndSyncAsync(
        string ffmpegPath,
        string corruptedPath,
        bool fixSpeedAndAudio,
        Action<string>? status,
        CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(corruptedPath)!;
        string stem = Path.GetFileNameWithoutExtension(corruptedPath);
        string target = Path.Combine(dir, $"{stem} (repaired).mp4");
        for (int n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(dir, $"{stem} (repaired {n}).mp4");
        }
        string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");

        try
        {
            status?.Invoke(fixSpeedAndAudio
                ? "Rebuilding timestamps, frame pacing, and audio sync…"
                : "Remuxing container and rebuilding timestamps (lossless)…");

            ProcessStartInfo psi = new()
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-fflags");
            psi.ArgumentList.Add("+genpts+discardcorrupt");
            psi.ArgumentList.Add("-err_detect");
            psi.ArgumentList.Add("ignore_err");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(corruptedPath);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0?");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a:0?");
            string[] modeArgs = fixSpeedAndAudio
                ? [
                    "-fps_mode", "cfr",
                    "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                    "-af", "aresample=async=1:first_pts=0",
                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                ]
                : ["-c", "copy", "-movflags", "+faststart", temp];
            foreach (string a in modeArgs)
            {
                psi.ArgumentList.Add(a);
            }

            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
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
            string err = (await errTask.ConfigureAwait(false)).Trim();

            if ((p.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024) && fixSpeedAndAudio)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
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
                    "-i", corruptedPath, "-map", "0:v:0?", "-map", "0:a:0?",
                    "-fps_mode", "cfr", "-c:v", "libx264", "-crf", "18", "-preset", "fast", "-pix_fmt", "yuv420p",
                    "-af", "aresample=async=1:first_pts=0", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp
                })
                {
                    fallback.ArgumentList.Add(a);
                }
                using Process p2 = Process.Start(fallback) ?? throw new InvalidOperationException("Could not start ffmpeg fallback.");
                Task<string> err2Task = p2.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    await p2.WaitForExitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { if (!p2.HasExited) p2.Kill(entireProcessTree: true); } catch { }
                    throw;
                }
                err = (await err2Task.ConfigureAwait(false)).Trim();
                if (p2.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                {
                    throw new InvalidDataException(string.IsNullOrWhiteSpace(err) ? "Video repair failed." : err);
                }
            }
            else if (p.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
            {
                throw new InvalidDataException(string.IsNullOrWhiteSpace(err) ? "Container remux failed — try Re-pace / untrunc." : err);
            }

            File.Move(temp, target, overwrite: false);
            return target;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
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
            string outText = await outTask.ConfigureAwait(false);
            string errText = await errTask.ConfigureAwait(false);

            string? fixedFile = FindRecoveredFile(workDir, stagedCorrupt);
            if (fixedFile is null)
            {
                throw new InvalidDataException(string.IsNullOrWhiteSpace(errText)
                    ? $"untrunc could not recover the file. {outText}".Trim()
                    : errText.Trim());
            }

            File.Move(fixedFile, target, overwrite: false);
            return target;
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch (IOException) { }
        }
    }

    internal static string? FindRecoveredFile(string workDir, string stagedCorruptPath) =>
        Directory.EnumerateFiles(workDir, "*_fixed*")
            .FirstOrDefault(f =>
                !string.Equals(f, stagedCorruptPath, StringComparison.OrdinalIgnoreCase) &&
                new FileInfo(f).Length > 1024);
}
