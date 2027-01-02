using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

internal sealed record ColorCastResult(double SuggestedTemp, double SuggestedTint, string Summary);

/// <summary>Detects pink/magenta/green/warm/cool color casts via gray-world analysis and builds matching FFmpeg export filters.</summary>
internal static class ColorCastAnalyzer
{
    internal static ColorCastResult AnalyzeBgraBytes(byte[] bgraPixels, int width, int height)
    {
        if (bgraPixels.Length < 4 || width <= 0 || height <= 0)
        {
            return new(0, 0, "Frame too small to analyze.");
        }

        double sumR = 0, sumG = 0, sumB = 0;
        long count = 0;
        int len = Math.Min(bgraPixels.Length, width * height * 4);
        for (int i = 0; i + 3 < len; i += 4)
        {
            byte b = bgraPixels[i];
            byte g = bgraPixels[i + 1];
            byte r = bgraPixels[i + 2];
            int maxC = Math.Max(r, Math.Max(g, b));
            int minC = Math.Min(r, Math.Min(g, b));
            if (maxC > 242 || minC < 14)
            {
                continue;
            }
            sumR += r;
            sumG += g;
            sumB += b;
            count++;
        }

        if (count < 64)
        {
            return new(0, 0, "Not enough midtone pixels to detect a color cast.");
        }

        double avgR = sumR / count;
        double avgG = sumG / count;
        double avgB = sumB / count;
        double gray = (avgR + avgG + avgB) / 3.0;
        if (gray < 1.0)
        {
            return new(0, 0, "Frame is too dark to detect a color cast.");
        }

        // Positive Tint = Magenta, Negative Tint = Green.
        // Positive Temp = Warm (more R, less B), Negative Temp = Cool (more B, less R).
        double rbDiff = (avgB - avgR) / gray;
        double temp = Math.Clamp(rbDiff * 140.0, -100.0, 100.0);

        double magentaExcess = (((avgR + avgB) * 0.5) - avgG) / gray;
        double tint = Math.Clamp(-magentaExcess * 190.0, -100.0, 100.0);

        temp = Math.Round(temp);
        tint = Math.Round(tint);

        string summary = Math.Abs(temp) < 4 && Math.Abs(tint) < 4
            ? "Color balance already looks neutral."
            : $"Auto-balanced: Temp {temp:+0;-0;0}, Tint {tint:+0;-0;0}";
        return new(temp, tint, summary);
    }

    internal static ColorCastResult AnalyzeBitmap(BitmapSource source)
    {
        FormatConvertedBitmap bgra = new(source, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] pixels = new byte[h * stride];
        bgra.CopyPixels(pixels, stride, 0);
        return AnalyzeBgraBytes(pixels, w, h);
    }

    internal static async Task<ColorCastResult> AnalyzeVideoFrameAsync(
        string ffmpegPath, string mediaPath, double posSeconds, CancellationToken ct)
    {
        string tempPng = Path.Combine(Path.GetTempPath(), $"lowbeam_cast_{Guid.NewGuid():N}.png");
        try
        {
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
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(Math.Max(0, posSeconds).ToString("0.###", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mediaPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale=320:-2");
            psi.ArgumentList.Add(tempPng);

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
            _ = await errTask.ConfigureAwait(false);
            if (!File.Exists(tempPng))
            {
                throw new InvalidDataException("Could not read a video frame for color analysis.");
            }

            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(tempPng, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return AnalyzeBitmap(bmp);
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch (IOException) { }
        }
    }

    internal static string BuildFfmpegFilter(
        PictureLook look,
        string? lutPath = null,
        double lutStrength = 100.0,
        bool deflicker = false,
        bool deinterlace = false,
        bool ivtc = false)
    {
        List<string> filters = [];
        if (ivtc)
        {
            filters.Add("fieldmatch,decimate");
        }
        else if (deinterlace)
        {
            filters.Add("bwdif=mode=0:parity=-1:deint=all");
        }
        if (deflicker)
        {
            filters.Add("deflicker=mode=am:size=5");
        }
        if (Math.Abs(look.Temp) > 0.5 || Math.Abs(look.Tint) > 0.5)
        {
            double temp = Math.Clamp(look.Temp / 100.0, -1.0, 1.0);
            double tint = Math.Clamp(look.Tint / 100.0, -1.0, 1.0);
            double rs = Math.Clamp(temp * 0.28 + tint * 0.14, -0.5, 0.5);
            double gs = Math.Clamp(-tint * 0.24, -0.5, 0.5);
            double bs = Math.Clamp(-temp * 0.28 + tint * 0.14, -0.5, 0.5);
            filters.Add(FormattableString.Invariant(
                $"colorbalance=rs={rs:0.###}:gs={gs:0.###}:bs={bs:0.###}:rm={rs:0.###}:gm={gs:0.###}:bm={bs:0.###}"));
        }

        if (Math.Abs(look.Brightness) > 0.5 || Math.Abs(look.Contrast) > 0.5 || Math.Abs(look.Colour) > 0.5 || look.Shadows > 0.5)
        {
            double bright = Math.Clamp(look.Brightness / 100.0 * 0.28, -0.5, 0.5);
            double cont = Math.Clamp(1.0 + look.Contrast / 100.0 * 0.70, 0.3, 2.0);
            double sat = Math.Clamp(1.0 + look.Colour / 100.0 * 0.90, 0.0, 2.5);
            double gamma = Math.Clamp(1.0 + Math.Pow(Math.Max(0, look.Shadows) / 100.0, 0.9) * 0.35, 0.5, 2.0);
            filters.Add(FormattableString.Invariant(
                $"eq=brightness={bright:0.###}:contrast={cont:0.###}:saturation={sat:0.###}:gamma={gamma:0.###}"));
        }

        if (Math.Abs(look.Hue) > 0.5)
        {
            filters.Add(FormattableString.Invariant($"hue=h={look.Hue:0.##}"));
        }

        if (look.Banding > 0.5)
        {
            double band = Math.Clamp(look.Banding / 100.0, 0.0, 1.0);
            float thr = (float)(0.015 + 0.055 * band);
            filters.Add(FormattableString.Invariant($"deband=1thr={thr:0.###}:2thr={thr:0.###}:3thr={thr:0.###}:range=16"));
        }

        if (look.Grain > 0.5)
        {
            double lumaSpatial = Math.Clamp(look.Grain / 100.0 * 7.5, 0.5, 8.0);
            double chromaSpatial = lumaSpatial * 0.75;
            filters.Add(FormattableString.Invariant($"hqdn3d={lumaSpatial:0.##}:{chromaSpatial:0.##}:4:3"));
        }

        if (look.Sharp > 0.5 || look.Clarity > 0.5)
        {
            double amt = Math.Clamp((look.Sharp * 0.012) + (look.Clarity * 0.008), 0.1, 1.8);
            filters.Add(FormattableString.Invariant($"unsharp=5:5:{amt:0.##}:5:5:0.0"));
        }

        if (!string.IsNullOrWhiteSpace(lutPath) && File.Exists(lutPath) && lutStrength > 0.5)
        {
            string blended = LutCubeBlender.PrepareBlendedCube(lutPath, lutStrength);
            filters.Add($"lut3d='{LutCubeBlender.EscapeForFfmpegFilter(blended)}'");
        }

        return filters.Count == 0 ? "null" : string.Join(',', filters);
    }

    internal static async Task<string> ExportColorFixedVideoAsync(
        string ffmpegPath,
        string mediaPath,
        PictureLook look,
        CancellationToken ct,
        string? lutPath = null,
        double lutStrength = 100.0,
        bool deflicker = false,
        bool deinterlace = false,
        bool ivtc = false)
    {
        string vf = BuildFfmpegFilter(look, lutPath, lutStrength, deflicker, deinterlace, ivtc);
        if (vf == "null")
        {
            throw new InvalidOperationException("Adjust a color, light, LUT, grain, or sharpness control first.");
        }

        return await GpuJobCoordinator.Shared.EnqueueAsync(
            "Export color-fixed copy",
            Path.GetFileName(mediaPath),
            async (ctx, jobCt) =>
            {
                string dir = Path.GetDirectoryName(mediaPath)!;
                string stem = Path.GetFileNameWithoutExtension(mediaPath);
                string target = Path.Combine(dir, $"{stem} (color fixed).mp4");
                for (int n = 2; File.Exists(target); n++)
                {
                    target = Path.Combine(dir, $"{stem} (color fixed {n}).mp4");
                }
                string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");

                async Task<int> RunEncodeAsync(bool nvenc)
                {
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
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(mediaPath);
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("0:v:0");
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("0:a?");
                    psi.ArgumentList.Add("-vf");
                    psi.ArgumentList.Add(vf);
                    string[] codecArgs = nvenc
                        ? ["-c:v", "h264_nvenc", "-preset", "p5", "-cq", "17", "-pix_fmt", "yuv420p", "-c:a", "copy", "-movflags", "+faststart", temp]
                        : ["-c:v", "libx264", "-crf", "16", "-preset", "medium", "-pix_fmt", "yuv420p", "-c:a", "copy", "-movflags", "+faststart", temp];
                    foreach (string a in codecArgs)
                    {
                        psi.ArgumentList.Add(a);
                    }

                    using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
                    ctx.TrackProcess(p);
                    Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                    try
                    {
                        await p.WaitForExitAsync(jobCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                        throw;
                    }
                    finally
                    {
                        ctx.UntrackProcess(p);
                    }
                    _ = await errTask.ConfigureAwait(false);
                    return p.ExitCode;
                }

                try
                {
                    ctx.ReportProgress(20, "Encoding color-fixed copy (NVENC)…");
                    int code = await RunEncodeAsync(nvenc: true).ConfigureAwait(false);
                    if (code != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                        ctx.ReportProgress(35, "Encoding color-fixed copy (CPU fallback)…");
                        code = await RunEncodeAsync(nvenc: false).ConfigureAwait(false);
                    }
                    if (code != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
                    {
                        throw new InvalidDataException("Color-fixed export failed.");
                    }
                    ctx.ReportProgress(95, "Finalizing copy…");
                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                }
            },
            ct,
            p => p).ConfigureAwait(false);
    }
}
