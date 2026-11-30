using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Lowbeam.App;

/// <summary>
/// Extracts normalized amplitude peaks for Sound Mode waveform rendering by streaming mono 4 kHz PCM
/// from ffmpeg stdout without writing intermediate files to disk.
/// </summary>
internal static class WaveformService
{
    internal static async Task<double[]> ExtractPeaksAsync(
        string mediaPath,
        int bucketCount = 220,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath) || bucketCount <= 0)
        {
            return [];
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate(), cancellationToken).ConfigureAwait(false);
        if (!ffmpeg.Ready)
        {
            return [];
        }

        return await Task.Run(() => ExtractCore(ffmpeg.FfmpegPath, mediaPath, bucketCount, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private static double[] ExtractCore(string ffmpegPath, string mediaPath, int bucketCount, CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-i", mediaPath, "-vn", "-ac", "1", "-ar", "4000", "-f", "s16le", "pipe:1" })
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = new() { StartInfo = psi };
        if (!proc.Start())
        {
            return [];
        }

        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        });

        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        List<double> sampleBins = new(4096);
        byte[] buffer = new byte[8192];
        Stream stdout = proc.StandardOutput.BaseStream;
        const int strideSamples = 200; // 50 ms per raw bin at 4 kHz
        long sumSq = 0;
        int binCount = 0;

        while (!ct.IsCancellationRequested)
        {
            int read = stdout.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            int even = read & ~1;
            for (int i = 0; i < even; i += 2)
            {
                short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
                sumSq += (long)sample * sample;
                binCount++;
                if (binCount >= strideSamples)
                {
                    sampleBins.Add(Math.Sqrt(sumSq / (double)binCount) / 32768.0);
                    sumSq = 0;
                    binCount = 0;
                }
            }
        }

        if (binCount > 0)
        {
            sampleBins.Add(Math.Sqrt(sumSq / (double)binCount) / 32768.0);
        }

        proc.WaitForExit();
        _ = stderrTask.GetAwaiter().GetResult();

        if (sampleBins.Count == 0)
        {
            return [];
        }

        double[] peaks = new double[bucketCount];
        double globalMax = 0.0001;
        for (int b = 0; b < bucketCount; b++)
        {
            int start = b * sampleBins.Count / bucketCount;
            int end = Math.Max(start + 1, (b + 1) * sampleBins.Count / bucketCount);
            double peak = 0;
            for (int i = start; i < end && i < sampleBins.Count; i++)
            {
                if (sampleBins[i] > peak)
                {
                    peak = sampleBins[i];
                }
            }
            peaks[b] = peak;
            if (peak > globalMax)
            {
                globalMax = peak;
            }
        }

        for (int b = 0; b < bucketCount; b++)
        {
            peaks[b] = Math.Clamp(Math.Pow(peaks[b] / globalMax, 0.72), 0.06, 1.0);
        }

        return peaks;
    }
}
