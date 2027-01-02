using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal sealed record VmafShrinkResult(string OutputPath, string Summary);

/// <summary>
/// Perceptual Video Shrinker backed by python/vmaf_shrink.py (FFmpeg libvmaf + Ada av1_nvenc UHQ 10-bit).
/// </summary>
internal static partial class VmafShrinkService
{
    [GeneratedRegex(@"PROGRESS\s+(\d{1,3})\|(.*)$", RegexOptions.Compiled)]
    private static partial Regex ProgressRegex();

    internal static async Task<VmafShrinkResult> ShrinkAsync(
        string mediaPath,
        double targetVmaf,
        string? lookFilter,
        Action<double, string>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(mediaPath))
        {
            throw new FileNotFoundException("Video file not found.", mediaPath);
        }
        string script = LowbeamPaths.VmafShrinkScript;
        if (!File.Exists(script))
        {
            throw new FileNotFoundException("vmaf_shrink.py is missing.", script);
        }
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        if (!ff.Ready)
        {
            throw new InvalidOperationException(ff.Summary);
        }

        string dir = Path.GetDirectoryName(mediaPath)!;
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string tag = $"shrunk-vmaf{Math.Round(targetVmaf):0}";
        string output = Path.Combine(dir, $"{stem} ({tag}).mp4");
        for (int n = 2; File.Exists(output); n++)
        {
            output = Path.Combine(dir, $"{stem} ({tag} {n}).mp4");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            $"Shrink video (VMAF {Math.Round(targetVmaf):0})",
            Path.GetFileName(mediaPath),
            async (ctx, token) =>
            {
                string pyExe = File.Exists(LowbeamPaths.VisionPython) ? LowbeamPaths.VisionPython : "python";
                ProcessStartInfo psi = new()
                {
                    FileName = pyExe,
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
                psi.ArgumentList.Add(output);
                psi.ArgumentList.Add("--target-vmaf");
                psi.ArgumentList.Add(targetVmaf.ToString("0.#", CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("--ffmpeg");
                psi.ArgumentList.Add(ff.FfmpegPath);
                psi.ArgumentList.Add("--ffprobe");
                psi.ArgumentList.Add(ff.FfprobePath);
                if (!string.IsNullOrWhiteSpace(lookFilter) && lookFilter != "null")
                {
                    psi.ArgumentList.Add("--vf");
                    psi.ArgumentList.Add(lookFilter);
                }

                using Process p = new() { StartInfo = psi };
                if (!p.Start())
                {
                    throw new InvalidOperationException("Could not start vmaf_shrink.py.");
                }
                ctx.TrackProcess(p);
                using CancellationTokenRegistration reg = token.Register(() =>
                {
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                });
                string summary = $"Saved shrunk copy: {Path.GetFileName(output)}";
                try
                {
                    Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                    while (await p.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                    {
                        if (line.StartsWith("SUMMARY|", StringComparison.Ordinal))
                        {
                            summary = line["SUMMARY|".Length..].Trim();
                            continue;
                        }
                        Match m = ProgressRegex().Match(line);
                        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                        {
                            string msg = m.Groups[2].Value.Trim();
                            ctx.ReportProgress(pct, msg);
                            progress?.Invoke(pct, msg);
                        }
                    }
                    await p.WaitForExitAsync(token).ConfigureAwait(false);
                    string err = (await errTask.ConfigureAwait(false)).Trim();
                    if (p.ExitCode != 0 || !File.Exists(output))
                    {
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"VMAF shrink failed ({p.ExitCode})." : err);
                    }
                    return new VmafShrinkResult(output, summary);
                }
                finally
                {
                    ctx.UntrackProcess(p);
                }
            },
            ct,
            r => r.OutputPath).ConfigureAwait(false);
    }
}
