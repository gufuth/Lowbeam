using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>
/// Quick snippet tools on the player bar: mark where a piece starts and ends (I and O),
/// play just that piece, or trim it out into its own file next to the original.
/// </summary>
public partial class MainWindow
{
    private long? _clipIn;
    private long? _clipOut;
    private string? _clipMedia;
    private DispatcherTimer? _clipWatch;
    private bool _clipSavingNow;
    private long[] _clipKeyframesMs = [];
    private string? _clipKeyframesMedia;
    private CancellationTokenSource? _clipKeyframeCts;

    internal static long[] ParsePacketKeyframesMs(string ffprobeCsv)
    {
        List<long> list = [];
        foreach (string rawLine in ffprobeCsv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int comma = rawLine.IndexOf(',');
            if (comma <= 0 || comma >= rawLine.Length - 1) continue;
            // Flags field begins with 'K' for keyframe packets.
            if (!rawLine.AsSpan(comma + 1).Contains('K')) continue;
            if (double.TryParse(rawLine.AsSpan(0, comma).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec >= 0)
            {
                list.Add((long)Math.Round(sec * 1000.0));
            }
        }
        list.Sort();
        List<long> dedup = new(list.Count);
        foreach (long ms in list)
        {
            if (dedup.Count == 0 || ms > dedup[^1]) dedup.Add(ms);
        }
        return dedup.ToArray();
    }

    internal static long FindNearestPriorKeyframeMs(IReadOnlyList<long> keyframesMs, long targetMs)
    {
        if (keyframesMs.Count == 0 || targetMs <= 0) return Math.Max(0, targetMs);
        long best = 0;
        for (int i = 0; i < keyframesMs.Count; i++)
        {
            if (keyframesMs[i] <= targetMs)
            {
                best = keyframesMs[i];
            }
            else
            {
                break;
            }
        }
        return best;
    }

    internal static async Task<long[]> ProbeKeyframesAsync(string ffprobePath, string mediaPath, CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in new[]
        {
            "-v", "error", "-select_streams", "v:0",
            "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", mediaPath
        })
        {
            psi.ArgumentList.Add(a);
        }

        using Process p = new() { StartInfo = psi };
        if (!p.Start()) return [];
        using CancellationTokenRegistration reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
        string stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        _ = await errTask.ConfigureAwait(false);
        return p.ExitCode == 0 ? ParsePacketKeyframesMs(stdout) : [];
    }

    private async Task LoadClipKeyframesAsync(string mediaPath)
    {
        if (MediaRegistry.IsAudio(mediaPath) || string.Equals(_clipKeyframesMedia, mediaPath, StringComparison.OrdinalIgnoreCase))
        {
            DrawClipKeyframeTicks();
            return;
        }
        CancellationTokenSource? prev = Interlocked.Exchange(ref _clipKeyframeCts, new CancellationTokenSource());
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        CancellationToken ct = _clipKeyframeCts!.Token;
        try
        {
            FfmpegRuntimeValidation ff = await Task.Run(() => FfmpegRuntimeValidator.Validate(), ct);
            if (!ff.Ready) return;
            long[] kf = await ProbeKeyframesAsync(ff.FfprobePath, mediaPath, ct);
            if (!ct.IsCancellationRequested && string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
            {
                _clipKeyframesMs = kf;
                _clipKeyframesMedia = mediaPath;
                DrawClipKeyframeTicks();
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static readonly System.Windows.Media.Brush KeyframeTickBrush = CreateFrozenKeyframeBrush();
    private bool _syncingClipPreset;

    private static System.Windows.Media.Brush CreateFrozenKeyframeBrush()
    {
        System.Windows.Media.SolidColorBrush b = new(System.Windows.Media.Color.FromArgb(0x99, 0x5E, 0xA8, 0xDC));
        b.Freeze();
        return b;
    }

    private void ClipExportPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingClipPreset || CutExactBox is null || ClipExportPresetCombo?.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _syncingClipPreset = true;
        try { CutExactBox.IsChecked = tag != "copy"; }
        finally { _syncingClipPreset = false; }
    }

    private void CutExactBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingClipPreset || ClipExportPresetCombo is null) return;
        _syncingClipPreset = true;
        try
        {
            string wantTag = CutExactBox.IsChecked == true ? "h264_nvenc" : "copy";
            foreach (ComboBoxItem item in ClipExportPresetCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, wantTag, StringComparison.Ordinal))
                {
                    ClipExportPresetCombo.SelectedItem = item;
                    break;
                }
            }
        }
        finally { _syncingClipPreset = false; }
    }

    private void DrawClipKeyframeTicks()
    {
        if (ClipKeyframeCanvas is null) return;
        ClipKeyframeCanvas.Children.Clear();
        double max = TimelineSlider?.Maximum ?? 0;
        double width = ClipKeyframeCanvas.ActualWidth;
        if (ClipPanel?.Visibility != Visibility.Visible || _clipKeyframesMs.Length == 0 || max <= 0 || width <= 8)
        {
            ClipKeyframeCanvas.Visibility = Visibility.Collapsed;
            return;
        }
        ClipKeyframeCanvas.Visibility = Visibility.Visible;
        int stride = Math.Max(1, _clipKeyframesMs.Length / 180);
        for (int i = 0; i < _clipKeyframesMs.Length; i += stride)
        {
            double x = Math.Clamp(_clipKeyframesMs[i] / max, 0, 1) * width;
            System.Windows.Shapes.Rectangle r = new() { Width = 1.5, Height = 6, Fill = KeyframeTickBrush };
            Canvas.SetLeft(r, x);
            Canvas.SetTop(r, 17);
            ClipKeyframeCanvas.Children.Add(r);
        }
    }

    private bool ClipReady()
    {
        if (_ownedMediaPath is null || _lastReport?.Status != ProbeStatus.Ready)
        {
            ActionStatusText.Text = "Open a video first";
            return false;
        }

        if (!string.Equals(_clipMedia, _ownedMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            _clipMedia = _ownedMediaPath;
            _clipIn = null;
            _clipOut = null;
            if (ClipPanel.Visibility == Visibility.Visible) { UpdateClipUi(); }
        }

        return true;
    }

    private static string ClipTime(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    private void ClipStatus()
    {
        string a = _clipIn is long i ? ClipTime(i) : "start";
        string b = _clipOut is long o ? ClipTime(o) : "end";
        ActionStatusText.Text = $"Snippet {a} to {b}";
        UpdateClipUi();
        SyncEnhanceRangeUi();
    }

    private void ClipMarkIn()
    {
        if (!ClipReady()) { return; }
        long now = (long)TimelineSlider.Value;
        _clipIn = now;
        if (_clipOut is long o && o <= now) { _clipOut = null; }
        _videoEnhanceScope = EnhanceScopeMode.MarkedRange;
        _audioEnhanceScope = EnhanceScopeMode.MarkedRange;
        ClipStatus();
    }

    private void ClipMarkOut()
    {
        if (!ClipReady()) { return; }
        long now = (long)TimelineSlider.Value;
        if (_clipIn is long i && now <= i)
        {
            ActionStatusText.Text = "Pick an end after the start";
            return;
        }

        _clipOut = now;
        _videoEnhanceScope = EnhanceScopeMode.MarkedRange;
        _audioEnhanceScope = EnhanceScopeMode.MarkedRange;
        ClipStatus();
    }

    private void ClipClear()
    {
        _clipIn = null;
        _clipOut = null;
        _clipWatch?.Stop();
        if (!string.Equals(_clipKeyframesMedia, _ownedMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            CancellationTokenSource? old = Interlocked.Exchange(ref _clipKeyframeCts, null);
            if (old is not null) { try { old.Cancel(); } catch { } old.Dispose(); }
            _clipKeyframesMs = [];
            _clipKeyframesMedia = null;
        }
        if (_videoEnhanceScope == EnhanceScopeMode.MarkedRange) _videoEnhanceScope = EnhanceScopeMode.Preview10s;
        if (_audioEnhanceScope == EnhanceScopeMode.MarkedRange) _audioEnhanceScope = EnhanceScopeMode.WholeVideo;
        ActionStatusText.Text = "Snippet cleared";
        if (ClipPanel.Visibility == Visibility.Visible) { UpdateClipUi(); }
        PositionClipMarks();
        DrawClipKeyframeTicks();
        SyncEnhanceRangeUi();
    }

    private (long Start, long End)? ClipRange()
    {
        if (!ClipReady()) { return null; }
        long start = _clipIn ?? 0;
        long end = _clipOut ?? (long)TimelineSlider.Maximum;
        if (end - start < 500)
        {
            ActionStatusText.Text = "Set a start (I) and an end (O) first, at least half a second apart";
            return null;
        }

        return (start, end);
    }

    private async void ClipPlay()
    {
        if (ClipRange() is not { } range) { return; }
        await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, range.Start));
        await ExecuteControlAsync(new ControlRequest(ControlKind.Play, 2));
        ActionStatusText.Text = $"Playing {ClipTime(range.Start)} to {ClipTime(range.End)}";
        _clipWatch ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _clipWatch.Stop();
        _clipWatch.Tick -= ClipWatchTick;
        _clipWatch.Tick += ClipWatchTick;
        _clipWatchEnd = range.End;
        _clipWatch.Start();
    }

    private long _clipWatchEnd;
    private bool _clipStopping;

    private async void ClipWatchTick(object? sender, EventArgs e)
    {
        if (_clipStopping) { return; }
        if (!string.Equals(_clipMedia, _ownedMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            _clipWatch?.Stop();
            return;
        }

        if ((long)TimelineSlider.Value >= _clipWatchEnd)
        {
            _clipStopping = true;
            _clipWatch?.Stop();
            try
            {
                await ExecuteControlAsync(new ControlRequest(ControlKind.Pause, 1));
                ActionStatusText.Text = "Snippet finished";
            }
            finally
            {
                _clipStopping = false;
            }
        }
    }

    private async void ClipSave()
    {
        if (_clipSavingNow || ClipRange() is not { } range) { return; }
        string? media = _ownedMediaPath;
        if (media is null) { return; }
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        if (!ffmpeg.Ready)
        {
            ActionStatusText.Text = "Trimming needs the video tools, which are not ready";
            return;
        }

        string folder = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string label = $"{ClipTime(range.Start)}-{ClipTime(range.End)}".Replace(':', '.');
        bool audioOnly = MediaRegistry.IsAudio(media);
        string outExt = audioOnly ? Path.GetExtension(media) : ".mp4";
        if (string.IsNullOrEmpty(outExt)) { outExt = audioOnly ? ".m4a" : ".mp4"; }
        string output = Path.Combine(folder, $"{stem} trim {label}{outExt}");
        for (int copy = 2; File.Exists(output); copy++)
        {
            output = Path.Combine(folder, $"{stem} trim {label} ({copy}){outExt}");
        }

        _clipSavingNow = true;
        ActionStatusText.Text = "Trimming…";
        try
        {
            string presetTag = (ClipExportPresetCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? (CutExactBox.IsChecked == true ? "h264_nvenc" : "copy");
            bool exact = presetTag != "copy";
            long[] keyframesForMedia = string.Equals(_clipKeyframesMedia, media, StringComparison.OrdinalIgnoreCase)
                ? _clipKeyframesMs
                : [];
            if (!exact && !audioOnly && keyframesForMedia.Length == 0)
            {
                keyframesForMedia = await ProbeKeyframesAsync(ffmpeg.FfprobePath, media, CancellationToken.None);
                if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
                {
                    _clipKeyframesMs = keyframesForMedia;
                    _clipKeyframesMedia = media;
                }
            }
            long effectiveStartMs = !exact && !audioOnly && keyframesForMedia.Length > 0
                ? FindNearestPriorKeyframeMs(keyframesForMedia, range.Start)
                : range.Start;
            double clipSeconds = Math.Max(0.5, (range.End - effectiveStartMs) / 1000d);
            string ssArg = (effectiveStartMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            string tArg = clipSeconds.ToString("0.###", CultureInfo.InvariantCulture);

            int exitCode = await GpuJobCoordinator.Shared.EnqueueAsync(
                "Trim clip",
                Path.GetFileName(media),
                async (ctx, ct) =>
                {
                    if (audioOnly)
                    {
                        string[] args =
                        [
                            "-hide_banner", "-loglevel", "error", "-stats", "-n",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-vn", "-c:a", "copy", output
                        ];
                        return await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                            ctx, ffmpeg.FfmpegPath, args, clipSeconds, "Trimming…", ct);
                    }
                    if (!exact)
                    {
                        string[] args =
                        [
                            "-hide_banner", "-loglevel", "error", "-stats", "-n",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", output
                        ];
                        return await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                            ctx, ffmpeg.FfmpegPath, args, clipSeconds, "Lossless keyframe trim…", ct);
                    }

                    string[] nvencArgs = presetTag == "av1_nvenc"
                        ? [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                            "-c:v", "av1_nvenc", "-preset", "p5", "-cq", "24", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output
                        ]
                        : [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                            "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output
                        ];
                    int rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, nvencArgs, clipSeconds,
                        presetTag == "av1_nvenc" ? "Encoding AV1 (NVENC)…" : "Encoding H.264 (NVENC)…", ct);
                    if (rc != 0 && !ct.IsCancellationRequested)
                    {
                        if (File.Exists(output)) { File.Delete(output); }
                        string[] cpuArgs =
                        [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output
                        ];
                        rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                            ctx, ffmpeg.FfmpegPath, cpuArgs, clipSeconds, "Encoding H.264 (CPU)…", ct);
                    }
                    return rc;
                });

            if (exitCode != 0 || !File.Exists(output))
            {
                if (File.Exists(output)) { File.Delete(output); }
                ActionStatusText.Text = "Trim failed. Your video was not changed.";
                return;
            }

            ActionStatusText.Text = $"Trimmed: {Path.GetFileName(output)}";
            MessageBox.Show(this, $"Saved next to your video:\n{output}", "Trim done", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            if (File.Exists(output)) { File.Delete(output); }
            ActionStatusText.Text = "Trim cancelled. Your video was not changed.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ActionStatusText.Text = "Trim failed. Your video was not changed.";
        }
        finally
        {
            _clipSavingNow = false;
        }
    }

    private bool _clipHooked;

    /// <summary>Opens the snippet strip, or closes it again when it is already open.</summary>
    private void ClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClipPanel.Visibility == Visibility.Visible)
        {
            ClipClose_Click(sender, e);
            return;
        }

        if (!ClipReady()) { return; }
        UpdateClipUi();
    }

    private void ClipSetIn_Click(object sender, RoutedEventArgs e) => ClipMarkIn();

    private void ClipSetOut_Click(object sender, RoutedEventArgs e) => ClipMarkOut();

    private void ClipPlay_Click(object sender, RoutedEventArgs e) => ClipPlay();

    private void ClipSave_Click(object sender, RoutedEventArgs e) => ClipSave();

    private void ClipClose_Click(object sender, RoutedEventArgs e)
    {
        // Hide the trim strip but keep the I/O markers: the AI tools still use them.
        ClipPanel.Visibility = Visibility.Collapsed;
        ApplyTransportHeight();
        PositionClipMarks();
        DrawClipKeyframeTicks();
    }

    /// <summary>Bottom bar height: the normal 96 px, plus room for the trim strip when it is open.</summary>
    internal double TransportRowHeight => 96 + (ClipPanel?.Visibility == Visibility.Visible ? 48 : 0);

    private void ApplyTransportHeight()
    {
        if (TransportRow is null || _activeMode == AppMode.Pictures || _fullscreen)
        {
            return;
        }
        TransportRow.Height = new GridLength(TransportRowHeight);
    }

    private void EnsureClipHooks()
    {
        if (_clipHooked) { return; }
        _clipHooked = true;
        TimelineSlider.SizeChanged += (_, _) => { PositionClipMarks(); DrawClipKeyframeTicks(); };
        if (ClipKeyframeCanvas is not null)
        {
            ClipKeyframeCanvas.SizeChanged += (_, _) => DrawClipKeyframeTicks();
        }
        TimelineSlider.ValueChanged += (_, _) =>
        {
            if (ClipPanel.Visibility == Visibility.Visible) { PositionClipMarks(); }
        };
    }

    /// <summary>Shows the strip and the start/end flags on the seek bar, and tells the viewer what to do next.</summary>
    private void UpdateClipUi()
    {
        EnsureClipHooks();
        ClipPanel.Visibility = Visibility.Visible;
        ApplyTransportHeight();
        ClipInText.Text = _clipIn is long i ? ClipTime(i) : "not set";
        ClipOutText.Text = _clipOut is long o ? ClipTime(o) : "not set";
        ClipHintText.Text = (_clipIn, _clipOut) switch
        {
            (null, null) => "Step 1: play or drag the bar to where the snippet should start, then press Set start.",
            (long, null) => "Step 2: move to where it should end, then press Set end. (No end set means the end of the video.)",
            (long a, long b) => $"Snippet is {ClipTime(b - a)} long. Play it to check, then save it as a new file.",
            _ => "Mark an end, or press Set start to begin again."
        };
        ClipPlayButton.IsEnabled = _clipIn is not null || _clipOut is not null;
        ClipSaveButton.IsEnabled = _clipIn is not null || _clipOut is not null;
        PositionClipMarks();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, DrawClipKeyframeTicks);
        if (_ownedMediaPath is { } mp)
        {
            _ = LoadClipKeyframesAsync(mp);
        }
    }

    private void PositionClipMarks()
    {
        double max = TimelineSlider.Maximum;
        double width = ClipMarks.ActualWidth;
        if (_clipIn is null && _clipOut is null || max <= 0 || width <= 8)
        {
            ClipMarks.Visibility = Visibility.Collapsed;
            return;
        }

        ClipMarks.Visibility = Visibility.Visible;
        const double thumb = 4;
        double X(long ms) => (Math.Clamp(ms / max, 0, 1) * (width - thumb)) + (thumb / 2);
        double start = _clipIn is long i ? X(i) : X(0);
        double end = _clipOut is long o ? X(o) : X((long)max);
        ClipInFlag.Visibility = _clipIn is null ? Visibility.Collapsed : Visibility.Visible;
        ClipOutFlag.Visibility = _clipOut is null ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Controls.Canvas.SetLeft(ClipInFlag, start - 1.5);
        System.Windows.Controls.Canvas.SetLeft(ClipOutFlag, end - ClipOutFlag.Width + 1.5);
        System.Windows.Controls.Canvas.SetLeft(ClipBand, Math.Min(start, end));
        ClipBand.Width = Math.Max(0, Math.Abs(end - start));
    }
}
