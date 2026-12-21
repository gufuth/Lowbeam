using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Lowbeam.App;

internal enum WaveformSegmentKind
{
    Silence = 0,
    Speech = 1,
    Music = 2
}

internal sealed record WaveformData(double[] Peaks, WaveformSegmentKind[] Kinds);

/// <summary>
/// Extracts normalized amplitude peaks and speech/music/silence segment kinds for Sound Mode waveform rendering
/// by streaming mono 4 kHz PCM from ffmpeg stdout without writing intermediate files to disk.
/// </summary>
internal static class WaveformService
{
    internal static async Task<double[]> ExtractPeaksAsync(
        string mediaPath,
        int bucketCount = 220,
        CancellationToken cancellationToken = default)
    {
        WaveformData data = await ExtractWaveformDataAsync(mediaPath, bucketCount, cancellationToken).ConfigureAwait(false);
        return data.Peaks;
    }

    internal static async Task<WaveformData> ExtractWaveformDataAsync(
        string mediaPath,
        int bucketCount = 220,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath) || bucketCount <= 0)
        {
            return new WaveformData([], []);
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate(), cancellationToken).ConfigureAwait(false);
        if (!ffmpeg.Ready)
        {
            return new WaveformData([], []);
        }

        return await Task.Run(() => ExtractCore(ffmpeg.FfmpegPath, mediaPath, bucketCount, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private static WaveformData ExtractCore(string ffmpegPath, string mediaPath, int bucketCount, CancellationToken ct)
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
            return new WaveformData([], []);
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
        List<double> zcrBins = new(4096);
        byte[] buffer = new byte[8192];
        Stream stdout = proc.StandardOutput.BaseStream;
        const int strideSamples = 200; // 50 ms per raw bin at 4 kHz
        long sumSq = 0;
        int binCount = 0;
        int zcrCount = 0;
        short prevSample = 0;

        int carry = 0;
        while (!ct.IsCancellationRequested)
        {
            int read = stdout.Read(buffer, carry, buffer.Length - carry);
            if (read <= 0)
            {
                break;
            }

            int totalBytes = carry + read;
            int even = totalBytes & ~1;
            for (int i = 0; i < even; i += 2)
            {
                short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
                if ((sample >= 0 && prevSample < 0) || (sample < 0 && prevSample >= 0))
                {
                    zcrCount++;
                }
                prevSample = sample;
                sumSq += (long)sample * sample;
                binCount++;
                if (binCount >= strideSamples)
                {
                    sampleBins.Add(Math.Sqrt(sumSq / (double)binCount) / 32768.0);
                    zcrBins.Add(zcrCount / (double)binCount);
                    sumSq = 0;
                    binCount = 0;
                    zcrCount = 0;
                }
            }
            carry = totalBytes - even;
            if (carry == 1)
            {
                buffer[0] = buffer[even];
            }
        }

        if (binCount > 0)
        {
            sampleBins.Add(Math.Sqrt(sumSq / (double)binCount) / 32768.0);
            zcrBins.Add(zcrCount / (double)binCount);
        }

        proc.WaitForExit();
        _ = stderrTask.GetAwaiter().GetResult();

        if (sampleBins.Count == 0)
        {
            return new WaveformData([], []);
        }

        double[] peaks = new double[bucketCount];
        WaveformSegmentKind[] kinds = new WaveformSegmentKind[bucketCount];
        double globalMax = 0.0001;
        double[] rawRms = new double[bucketCount];
        double[] avgZcr = new double[bucketCount];
        double[] modDepth = new double[bucketCount];

        for (int b = 0; b < bucketCount; b++)
        {
            int start = b * sampleBins.Count / bucketCount;
            int end = Math.Max(start + 1, (b + 1) * sampleBins.Count / bucketCount);
            double peak = 0;
            double sumR = 0;
            double minR = double.MaxValue;
            double sumZ = 0;
            int n = 0;
            for (int i = start; i < end && i < sampleBins.Count; i++)
            {
                double v = sampleBins[i];
                if (v > peak) peak = v;
                if (v < minR) minR = v;
                sumR += v;
                sumZ += zcrBins[i];
                n++;
            }
            peaks[b] = peak;
            rawRms[b] = n > 0 ? sumR / n : 0;
            avgZcr[b] = n > 0 ? sumZ / n : 0;
            modDepth[b] = peak > 1e-5 ? (peak - (minR == double.MaxValue ? 0 : minR)) / peak : 0;
            if (peak > globalMax)
            {
                globalMax = peak;
            }
        }

        const double silenceFloor = 0.0056; // approx -45 dBFS
        for (int b = 0; b < bucketCount; b++)
        {
            double rms = rawRms[b];
            double rel = peaks[b] / globalMax;
            if (rms < silenceFloor && rel < 0.07)
            {
                kinds[b] = WaveformSegmentKind.Silence;
            }
            else
            {
                // Speech exhibits stronger short-term syllable modulation or mid-band ZCR than sustained music pads.
                bool looksLikeSpeech = modDepth[b] >= 0.28 || (avgZcr[b] is >= 0.08 and <= 0.42);
                kinds[b] = looksLikeSpeech ? WaveformSegmentKind.Speech : WaveformSegmentKind.Music;
            }
            peaks[b] = Math.Clamp(Math.Pow(rel, 0.72), 0.06, 1.0);
        }

        return new WaveformData(peaks, kinds);
    }
}
