using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private readonly List<(long StartMs, long EndMs)> _clipSegments = [];
    private bool _clipRemoveMiddleMode;
    private DispatcherTimer? _clipWatch;
    private bool _clipSavingNow;
    private long[] _clipKeyframesMs = [];
    private string? _clipKeyframesMedia;
    private CancellationTokenSource? _clipKeyframeCts;
    private long[] _chapterTimestampsMs = [];

    internal static IReadOnlyList<(long StartMs, long EndMs)> ComputeEffectiveSegments(
        IReadOnlyList<(long StartMs, long EndMs)> marked,
        bool removeMiddle,
        long durationMs)
    {
        if (durationMs <= 0) return [];
        List<(long StartMs, long EndMs)> clean = marked
            .Select(s => (Math.Clamp(Math.Min(s.StartMs, s.EndMs), 0, durationMs), Math.Clamp(Math.Max(s.StartMs, s.EndMs), 0, durationMs)))
            .Where(s => s.Item2 - s.Item1 >= 250)
            .OrderBy(s => s.Item1)
            .ToList();
        if (clean.Count == 0) return [];

        // Merge overlapping/adjacent marked segments
        List<(long StartMs, long EndMs)> merged = [clean[0]];
        for (int i = 1; i < clean.Count; i++)
        {
            var prev = merged[^1];
            if (clean[i].StartMs <= prev.EndMs + 100)
                merged[^1] = (prev.StartMs, Math.Max(prev.EndMs, clean[i].EndMs));
            else
                merged.Add(clean[i]);
        }

        if (!removeMiddle) return merged;

        // Invert marked segments: keep everything OUTSIDE the marked cut-out ranges
        List<(long StartMs, long EndMs)> kept = [];
        long cursor = 0;
        foreach ((long s, long e) in merged)
        {
            if (s - cursor >= 250) kept.Add((cursor, s));
            cursor = Math.Max(cursor, e);
        }
        if (durationMs - cursor >= 250) kept.Add((cursor, durationMs));
        return kept;
    }

    private void ClipAddSegment_Click(object sender, RoutedEventArgs e)
    {
        if (ClipRange() is not { } r) return;
        _clipSegments.Add((r.Start, r.End));
        _clipIn = null;
        _clipOut = null;
        ActionStatusText.Text = _clipRemoveMiddleMode
            ? $"Marked {_clipSegments.Count} middle section(s) to cut out"
            : $"Added segment #{_clipSegments.Count} ({ClipTime(r.Start)}–{ClipTime(r.End)})";
        UpdateClipUi(skipKeyframeReload: true);
        SyncEnhanceRangeUi();
    }

    private void ClipClearSegments_Click(object sender, RoutedEventArgs e)
    {
        _clipSegments.Clear();
        ActionStatusText.Text = "Cleared saved segments";
        UpdateClipUi(skipKeyframeReload: true);
    }

    private void ClipCutMode_Click(object sender, RoutedEventArgs e)
    {
        _clipRemoveMiddleMode = ClipRemoveMiddleToggle?.IsChecked == true;
        ActionStatusText.Text = _clipRemoveMiddleMode
            ? "Cut Mode: Remove Middle (marked range(s) will be cut out)"
            : "Cut Mode: Keep Marked (marked range(s) will be kept)";
        UpdateClipUi(skipKeyframeReload: true);
    }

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
    private static readonly System.Windows.Media.Brush ChapterTickBrush = CreateFrozenChapterBrush();
    private bool _syncingClipPreset;

    private static System.Windows.Media.Brush CreateFrozenKeyframeBrush()
    {
        System.Windows.Media.SolidColorBrush b = new(System.Windows.Media.Color.FromArgb(0x99, 0x5E, 0xA8, 0xDC));
        b.Freeze();
        return b;
    }

    private static System.Windows.Media.Brush CreateFrozenChapterBrush()
    {
        System.Windows.Media.SolidColorBrush b = new(System.Windows.Media.Color.FromArgb(0xE0, 0xE6, 0xBC, 0x6A));
        b.Freeze();
        return b;
    }

    internal static long? FindNextKeyframeAfterMs(IReadOnlyList<long> keyframesMs, long targetMs)
    {
        for (int i = 0; i < keyframesMs.Count; i++)
        {
            if (keyframesMs[i] > targetMs)
            {
                return keyframesMs[i];
            }
        }
        return null;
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
        string? curTag = (ClipExportPresetCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        // Preserve specialized presets (smart_cut, av1_nvenc, gif, webp) when user didn't pick copy/h264 directly.
        if (CutExactBox.IsChecked == true && curTag is "smart_cut" or "av1_nvenc" or "gif" or "webp") return;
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
        bool showKf = ClipPanel?.Visibility == Visibility.Visible && _clipKeyframesMs.Length > 0;
        bool showCh = _chapterTimestampsMs.Length > 0;
        if ((!showKf && !showCh) || max <= 0 || width <= 8)
        {
            ClipKeyframeCanvas.Visibility = Visibility.Collapsed;
            return;
        }
        ClipKeyframeCanvas.Visibility = Visibility.Visible;
        if (showKf)
        {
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
        if (showCh)
        {
            for (int i = 0; i < _chapterTimestampsMs.Length; i++)
            {
                double x = Math.Clamp(_chapterTimestampsMs[i] / max, 0, 1) * width;
                System.Windows.Shapes.Rectangle r = new() { Width = 2.0, Height = 10, Fill = ChapterTickBrush };
                Canvas.SetLeft(r, x);
                Canvas.SetTop(r, 2);
                ClipKeyframeCanvas.Children.Add(r);
            }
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
        _clipSegments.Clear();
        _clipRemoveMiddleMode = false;
        if (ClipRemoveMiddleToggle is not null) ClipRemoveMiddleToggle.IsChecked = false;
        _clipWatch?.Stop();
        if (ClipLoopToggle is not null) ClipLoopToggle.IsChecked = false;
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
        SyncClipButtonTint();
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
        bool looping = ClipLoopToggle?.IsChecked == true;
        ActionStatusText.Text = looping
            ? $"A–B Loop: {ClipTime(range.Start)} → {ClipTime(range.End)}"
            : $"Playing {ClipTime(range.Start)} to {ClipTime(range.End)}";
        _clipWatch ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _clipWatch.Stop();
        _clipWatch.Tick -= ClipWatchTick;
        _clipWatch.Tick += ClipWatchTick;
        _clipWatchStart = range.Start;
        _clipWatchEnd = range.End;
        _clipWatch.Start();
    }

    private long _clipWatchStart;
    private long _clipWatchEnd;
    private bool _clipStopping;

    private void ClipLoopToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = ClipLoopToggle?.IsChecked == true;
        if (on)
        {
            ClipPlay();
        }
        else
        {
            _clipWatch?.Stop();
            ActionStatusText.Text = "A–B Loop off";
        }
    }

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
            try
            {
                if (ClipLoopToggle?.IsChecked == true)
                {
                    long loopStart = _clipIn ?? _clipWatchStart;
                    _clipWatchEnd = _clipOut ?? _clipWatchEnd;
                    if (_embedded && _engine is { HasMedia: true })
                    {
                        _seekRestartGenAtCommit = _engine.PlaybackRestartGeneration;
                        _pendingSeekTargetMs = loopStart;
                        _seekIssuedAtMs = Environment.TickCount64;
                        _seekGraceUntilMs = _seekIssuedAtMs + 450;
                        _engine.Seek(loopStart);
                        _engine.Play();
                        _syncingControls = true;
                        try { TimelineSlider.Value = loopStart; }
                        finally { _syncingControls = false; }
                        CurrentTimeText.Text = FormatTime(loopStart);
                    }
                    else
                    {
                        await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, loopStart));
                        await ExecuteControlAsync(new ControlRequest(ControlKind.Play, 2));
                    }
                }
                else
                {
                    _clipWatch?.Stop();
                    await ExecuteControlAsync(new ControlRequest(ControlKind.Pause, 1));
                    ActionStatusText.Text = "Snippet finished";
                }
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

        string presetTag = (ClipExportPresetCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? (CutExactBox.IsChecked == true ? "h264_nvenc" : "copy");
        if (presetTag == "vmaf_shrink")
        {
            VmafShrinkRun_Click(ClipSaveButton, new RoutedEventArgs());
            return;
        }

        // Multi-segment Keep or Remove-Middle mode
        if (_clipSegments.Count > 0 || _clipRemoveMiddleMode)
        {
            List<(long StartMs, long EndMs)> rawMarked = [.. _clipSegments];
            if (_clipIn is not null || _clipOut is not null)
            {
                rawMarked.Add((range.Start, range.End));
            }
            long totalMs = (long)Math.Max(1, TimelineSlider.Maximum);
            IReadOnlyList<(long StartMs, long EndMs)> keepSegs = ComputeEffectiveSegments(rawMarked, _clipRemoveMiddleMode, totalMs);
            if (keepSegs.Count == 0)
            {
                ActionStatusText.Text = "Nothing left to keep after removing those sections.";
                return;
            }
            if (keepSegs.Count > 1 || _clipRemoveMiddleMode)
            {
                await SaveMultiSegmentClipAsync(ffmpeg, media, keepSegs, presetTag);
                return;
            }
            range = keepSegs[0];
        }

        string folder = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string label = $"{ClipTime(range.Start)}-{ClipTime(range.End)}".Replace(':', '.');
        bool audioOnly = MediaRegistry.IsAudio(media);
        string outExt = audioOnly
            ? Path.GetExtension(media)
            : presetTag switch
            {
                "gif" => ".gif",
                "webp" => ".webp",
                _ => ".mp4"
            };
        if (string.IsNullOrEmpty(outExt)) { outExt = audioOnly ? ".m4a" : ".mp4"; }
        string output = Path.Combine(folder, $"{stem} trim {label}{outExt}");
        for (int copy = 2; File.Exists(output); copy++)
        {
            output = Path.Combine(folder, $"{stem} trim {label} ({copy}){outExt}");
        }

        _clipSavingNow = true;
        string lookVf = (!audioOnly && ClipIncludeLookCheck?.IsChecked == true && HasActiveLookAdjustments)
            ? ColorCastAnalyzer.BuildFfmpegFilter(CurrentLook, _activeLutPath, _activeLutStrength)
            : "null";
        bool applyLook = lookVf != "null";
        if (applyLook && presetTag is "copy" or "smart_cut")
        {
            // Applying live Look color fixes requires a fast GPU encode pass rather than raw bitstream copy.
            presetTag = "h264_nvenc";
        }
        string videoVf = applyLook
            ? $"{lookVf},scale=trunc(iw/2)*2:trunc(ih/2)*2"
            : "scale=trunc(iw/2)*2:trunc(ih/2)*2";

        ActionStatusText.Text = presetTag switch
        {
            "smart_cut" => "Smart Cutting (exact start + lossless body)…",
            "gif" => "Making looping GIF…",
            "webp" => "Making looping WebP…",
            _ => applyLook ? "Trimming with Look color fixes…" : "Trimming…"
        };
        string? extraSaveNote = null;
        try
        {
            bool exact = presetTag != "copy";
            long[] keyframesForMedia = string.Equals(_clipKeyframesMedia, media, StringComparison.OrdinalIgnoreCase)
                ? _clipKeyframesMs
                : [];
            if ((!exact || presetTag == "smart_cut") && !audioOnly && keyframesForMedia.Length == 0)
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
            if (!exact && !audioOnly && effectiveStartMs + 150 < range.Start)
            {
                extraSaveNote = $"snapped start to keyframe {ClipTime(effectiveStartMs)}";
            }
            double clipSeconds = Math.Max(0.5, (range.End - effectiveStartMs) / 1000d);
            string ssArg = (effectiveStartMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            string tArg = clipSeconds.ToString("0.###", CultureInfo.InvariantCulture);

            int exitCode;
            if (audioOnly || !exact)
            {
                // Instant lossless copy trim uses 0% GPU — stage to .part and move atomically so it never blocks behind AI GPU jobs or leaves partial files.
                string partOutput = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(output) + ".part" + outExt);
                try
                {
                    if (File.Exists(partOutput)) { File.Delete(partOutput); }
                    string[] copyArgs = audioOnly
                        ? [
                            "-hide_banner", "-loglevel", "error", "-y",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-vn", "-c:a", "copy", partOutput
                        ]
                        : [
                            "-hide_banner", "-loglevel", "error", "-y",
                            "-ss", ssArg, "-i", media, "-t", tArg,
                            "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", partOutput
                        ];
                    exitCode = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, copyArgs);
                    if (exitCode == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
                    {
                        File.Move(partOutput, output, overwrite: false);
                    }
                    else
                    {
                        exitCode = exitCode == 0 ? 1 : exitCode;
                    }
                }
                finally
                {
                    try { if (File.Exists(partOutput)) File.Delete(partOutput); } catch { }
                }
            }
            else if (presetTag is "gif" or "webp")
            {
                // GIF / Animated WebP export uses 0% GPU — stage via .part so it never blocks behind heavy GPU jobs.
                string partOutput = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(output) + ".part" + outExt);
                try
                {
                    if (File.Exists(partOutput)) { File.Delete(partOutput); }
                    string gifVf = applyLook
                        ? $"{lookVf},fps=15,scale='min(720,iw)':-1:flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3"
                        : "fps=15,scale='min(720,iw)':-1:flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3";
                    string webpVf = applyLook
                        ? $"{lookVf},fps=15,scale='min(720,iw)':-1:flags=lanczos"
                        : "fps=15,scale='min(720,iw)':-1:flags=lanczos";
                    string[] animArgs = presetTag == "gif"
                        ? [
                            "-hide_banner", "-loglevel", "error", "-y",
                            "-ss", ssArg, "-t", tArg, "-i", media,
                            "-vf", gifVf,
                            "-loop", "0", partOutput
                        ]
                        : [
                            "-hide_banner", "-loglevel", "error", "-y",
                            "-ss", ssArg, "-t", tArg, "-i", media,
                            "-vcodec", "libwebp",
                            "-vf", webpVf,
                            "-lossless", "0", "-compression_level", "4", "-q:v", "75", "-loop", "0", "-an",
                            partOutput
                        ];
                    exitCode = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, animArgs);
                    if (exitCode == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
                    {
                        File.Move(partOutput, output, overwrite: false);
                    }
                    else
                    {
                        exitCode = exitCode == 0 ? 1 : exitCode;
                    }
                }
                finally
                {
                    try { if (File.Exists(partOutput)) File.Delete(partOutput); } catch { }
                }
            }
            else if (presetTag == "smart_cut")
            {
                // LosslessCut-style Smart Cut: re-encode ONLY the short [Start..nextKeyframe] GOP boundary,
                // stream-copy the entire remaining [nextKeyframe..End] body losslessly, and concat cleanly.
                exitCode = await RunSmartCutAsync(ffmpeg, media, range.Start, range.End, keyframesForMedia, output);
                if (exitCode == 0)
                {
                    extraSaveNote = "Smart Cut: frame-exact start + lossless body";
                }
            }
            else
            {
                string partOutput = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(output) + ".part" + outExt);
                try
                {
                    if (File.Exists(partOutput)) { File.Delete(partOutput); }
                    exitCode = await GpuJobCoordinator.Shared.EnqueueAsync(
                        "Trim clip",
                        Path.GetFileName(media),
                        async (ctx, ct) =>
                        {
                            string[] nvencArgs = presetTag == "av1_nvenc"
                                ? [
                                    "-hide_banner", "-loglevel", "error", "-stats", "-y",
                                    "-ss", ssArg, "-i", media, "-t", tArg,
                                    "-vf", videoVf,
                                    "-c:v", "av1_nvenc", "-preset", "p7", "-tune", "uhq", "-multipass", "fullres",
                                    "-spatial-aq", "1", "-aq-strength", "8", "-rc", "vbr", "-cq", "24", "-b:v", "0", "-pix_fmt", "p010le",
                                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partOutput
                                ]
                                : [
                                    "-hide_banner", "-loglevel", "error", "-stats", "-y",
                                    "-ss", ssArg, "-i", media, "-t", tArg,
                                    "-vf", videoVf,
                                    "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p",
                                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partOutput
                                ];
                            int rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                                ctx, ffmpeg.FfmpegPath, nvencArgs, clipSeconds,
                                presetTag == "av1_nvenc" ? "Encoding AV1 UHQ 10-bit (NVENC)…" : "Encoding H.264 (NVENC)…", ct);
                            if (rc != 0 && presetTag == "av1_nvenc" && !ct.IsCancellationRequested)
                            {
                                // Graceful fallback for non-Ada GPUs or drivers rejecting -tune uhq / p010le
                                if (File.Exists(partOutput)) { File.Delete(partOutput); }
                                string[] av1FallbackArgs =
                                [
                                    "-hide_banner", "-loglevel", "error", "-stats", "-y",
                                    "-ss", ssArg, "-i", media, "-t", tArg,
                                    "-vf", videoVf,
                                    "-c:v", "av1_nvenc", "-preset", "p5", "-cq", "24", "-pix_fmt", "yuv420p",
                                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partOutput
                                ];
                                rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                                    ctx, ffmpeg.FfmpegPath, av1FallbackArgs, clipSeconds, "Encoding AV1 (NVENC fallback)…", ct);
                            }
                            if (rc != 0 && !ct.IsCancellationRequested)
                            {
                                if (File.Exists(partOutput)) { File.Delete(partOutput); }
                                string[] cpuArgs =
                                [
                                    "-hide_banner", "-loglevel", "error", "-stats", "-y",
                                    "-ss", ssArg, "-i", media, "-t", tArg,
                                    "-vf", videoVf,
                                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partOutput
                                ];
                                rc = await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                                    ctx, ffmpeg.FfmpegPath, cpuArgs, clipSeconds, "Encoding H.264 (CPU)…", ct);
                            }
                            return rc;
                        });
                    if (exitCode == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
                    {
                        File.Move(partOutput, output, overwrite: false);
                    }
                    else
                    {
                        exitCode = exitCode == 0 ? 1 : exitCode;
                    }
                }
                finally
                {
                    try { if (File.Exists(partOutput)) File.Delete(partOutput); } catch { }
                }
            }

            if (exitCode != 0 || !File.Exists(output))
            {
                if (File.Exists(output)) { File.Delete(output); }
                ActionStatusText.Text = "Trim failed. Your video was not changed.";
                return;
            }

            string doneText = string.IsNullOrWhiteSpace(extraSaveNote)
                ? $"Trim saved: {Path.GetFileName(output)}"
                : $"Trim saved ({extraSaveNote}): {Path.GetFileName(output)}";
            ActionStatusText.Text = doneText;
            ShowToast(doneText, output);
        }
        catch (OperationCanceledException)
        {
            if (File.Exists(output)) { File.Delete(output); }
            ActionStatusText.Text = "Trim cancelled. Your video was not changed.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            try { if (File.Exists(output)) File.Delete(output); } catch { }
            LowbeamLog.JobFailure("Trim", $"Trim failed for {Path.GetFileName(media)}", ex: exception);
            ActionStatusText.Text = $"Trim failed: {exception.Message}";
        }
        finally
        {
            _clipSavingNow = false;
        }
    }

    private static async Task<int> RunDirectCopyTrimAsync(string ffmpegPath, string[] args)
    {
        ProcessStartInfo psi = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process? proc = Process.Start(psi);
        if (proc is null) return -1;
        int pid = proc.Id;
        GpuJobCoordinator.Shared.RegisterProcess(pid);
        try
        {
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            _ = await outTask;
            _ = await errTask;
            return proc.ExitCode;
        }
        finally
        {
            GpuJobCoordinator.Shared.UnregisterProcess(pid);
        }
    }

    private static async Task<(string Codec, string PixFmt, int Timescale)> ProbeVideoStreamParamsAsync(string ffprobePath, string mediaPath)
    {
        ProcessStartInfo psi = new()
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,pix_fmt,time_base", "-of", "csv=p=0", mediaPath })
        {
            psi.ArgumentList.Add(a);
        }
        using Process? p = Process.Start(psi);
        if (p is null) return ("", "", 0);
        string stdout = await p.StandardOutput.ReadToEndAsync();
        _ = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) return ("", "", 0);
        string[] parts = stdout.Trim().Split(',');
        string codec = parts.Length > 0 ? parts[0].Trim().ToLowerInvariant() : "";
        string pixFmt = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : "";
        int timescale = 0;
        if (parts.Length > 2 && parts[2].Contains('/', StringComparison.Ordinal))
        {
            string[] tb = parts[2].Trim().Split('/');
            if (tb.Length == 2 && int.TryParse(tb[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int den) && den > 0)
            {
                timescale = den;
            }
        }
        return (codec, pixFmt, timescale);
    }

    internal static async Task<int> RunSmartCutAsync(
        FfmpegRuntimeValidation ffmpeg, string media, long startMs, long endMs,
        IReadOnlyList<long> keyframesMs, string output)
    {
        string folder = Path.GetDirectoryName(output) ?? string.Empty;
        string partOutput = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(output) + ".part.mp4");
        string work = Path.Combine(Path.GetTempPath(), "lowbeam_smartcut_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            long? nextKf = FindNextKeyframeAfterMs(keyframesMs, startMs);
            (string codec, string pixFmt, int timescale) = await ProbeVideoStreamParamsAsync(ffmpeg.FfprobePath, media);
            bool canSmartSplit = nextKf is long kf && kf > startMs + 80 && kf < endMs - 400
                && codec is "h264" or "hevc"
                && pixFmt is "yuv420p" or "yuvj420p";

            if (canSmartSplit && nextKf is long splitMs)
            {
                string headPath = Path.Combine(work, "head.mp4");
                string bodyPath = Path.Combine(work, "body.mp4");
                string listPath = Path.Combine(work, "concat.txt");

                string ssHead = (startMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
                string durHead = Math.Max(0.05, (splitMs - startMs) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
                // Add +5 ms tolerance so sub-millisecond rounding never seeks backward to the prior keyframe.
                string ssBody = ((splitMs + 5) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
                string durBody = Math.Max(0.2, (endMs - splitMs) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);

                string enc = codec == "hevc" ? "libx265" : "libx264";
                List<string> headArgs =
                [
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-ss", ssHead, "-i", media, "-t", durHead,
                    "-map", "0:v:0", "-map", "0:a:0?",
                    "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                    "-c:v", enc, "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p"
                ];
                if (timescale > 0)
                {
                    headArgs.AddRange(["-video_track_timescale", timescale.ToString(CultureInfo.InvariantCulture)]);
                }
                headArgs.AddRange(["-c:a", "aac", "-b:a", "192k", "-avoid_negative_ts", "make_zero", headPath]);

                string[] bodyArgs =
                [
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-ss", ssBody, "-i", media, "-t", durBody,
                    "-map", "0:v:0", "-map", "0:a:0?",
                    "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-avoid_negative_ts", "make_zero", bodyPath
                ];

                int rcHead = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, headArgs.ToArray());
                int rcBody = rcHead == 0 ? await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, bodyArgs) : rcHead;
                if (rcHead == 0 && rcBody == 0 && File.Exists(headPath) && File.Exists(bodyPath))
                {
                    static string Esc(string p) => p.Replace("'", "'\\''", StringComparison.Ordinal);
                    await File.WriteAllTextAsync(listPath, $"file '{Esc(headPath)}'\nfile '{Esc(bodyPath)}'\n");
                    string[] concatArgs =
                    [
                        "-hide_banner", "-loglevel", "error", "-y",
                        "-f", "concat", "-safe", "0", "-i", listPath,
                        "-c", "copy", "-movflags", "+faststart", partOutput
                    ];
                    int rcConcat = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, concatArgs);
                    if (rcConcat == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
                    {
                        File.Move(partOutput, output, overwrite: false);
                        return 0;
                    }
                }
            }

            // Fallback (short clip <1 GOP, starts right on a keyframe, or non-H.264/HEVC): clean frame-exact encode.
            if (File.Exists(partOutput)) File.Delete(partOutput);
            string ssAll = (startMs / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            string durAll = Math.Max(0.5, (endMs - startMs) / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            string[] exactArgs =
            [
                "-hide_banner", "-loglevel", "error", "-y",
                "-ss", ssAll, "-i", media, "-t", durAll,
                "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", partOutput
            ];
            int rc = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, exactArgs);
            if (rc == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
            {
                File.Move(partOutput, output, overwrite: false);
                return 0;
            }
            return rc == 0 ? 1 : rc;
        }
        finally
        {
            try { if (File.Exists(partOutput)) File.Delete(partOutput); } catch { }
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private async Task SaveMultiSegmentClipAsync(
        FfmpegRuntimeValidation ffmpeg,
        string media,
        IReadOnlyList<(long StartMs, long EndMs)> segments,
        string presetTag)
    {
        _clipSavingNow = true;
        bool audioOnly = MediaRegistry.IsAudio(media);
        string folder = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string ext = audioOnly ? (Path.GetExtension(media) is { Length: > 1 } e ? e : ".m4a") : ".mp4";
        string tag = _clipRemoveMiddleMode ? "cut-middle" : $"segments-{segments.Count}";
        string output = Path.Combine(folder, $"{stem} ({tag}){ext}");
        for (int n = 2; File.Exists(output); n++)
        {
            output = Path.Combine(folder, $"{stem} ({tag} {n}){ext}");
        }
        string partOutput = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(output) + ".part" + ext);
        string workDir = Path.Combine(Path.GetTempPath(), "lowbeam_multiseg_" + Guid.NewGuid().ToString("N"));
        ActionStatusText.Text = $"Joining {segments.Count} segments cleanly…";
        try
        {
            Directory.CreateDirectory(workDir);
            string lookVf = (!audioOnly && ClipIncludeLookCheck?.IsChecked == true && HasActiveLookAdjustments)
                ? ColorCastAnalyzer.BuildFfmpegFilter(CurrentLook, _activeLutPath, _activeLutStrength)
                : "null";
            bool applyLook = lookVf != "null";
            double totalSec = Math.Max(0.5, segments.Sum(s => (s.EndMs - s.StartMs) / 1000.0));

            int exitCode = await GpuJobCoordinator.Shared.EnqueueAsync(
                $"Join {segments.Count} segments",
                Path.GetFileName(media),
                async (ctx, ct) =>
                {
                    List<string> partFiles = [];
                    for (int i = 0; i < segments.Count; i++)
                    {
                        (long sMs, long eMs) = segments[i];
                        string segPath = Path.Combine(workDir, $"seg_{i:D3}{ext}");
                        string ss = (sMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
                        string dur = Math.Max(0.25, (eMs - sMs) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
                        string[] segArgs;
                        if (audioOnly)
                        {
                            segArgs = ["-hide_banner", "-loglevel", "error", "-y", "-ss", ss, "-i", media, "-t", dur, "-vn", "-c:a", "aac", "-b:a", "192k", segPath];
                        }
                        else if (presetTag == "copy" && !applyLook && !_clipRemoveMiddleMode)
                        {
                            segArgs = ["-hide_banner", "-loglevel", "error", "-y", "-ss", ss, "-i", media, "-t", dur, "-c", "copy", "-avoid_negative_ts", "make_zero", segPath];
                        }
                        else
                        {
                            string vf = applyLook ? $"{lookVf},scale=trunc(iw/2)*2:trunc(ih/2)*2" : "scale=trunc(iw/2)*2:trunc(ih/2)*2";
                            segArgs = ["-hide_banner", "-loglevel", "error", "-y", "-ss", ss, "-i", media, "-t", dur, "-vf", vf,
                                "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "18", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", segPath];
                        }
                        int rc = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, segArgs).ConfigureAwait(false);
                        if (rc != 0 && !audioOnly && (presetTag != "copy" || applyLook || _clipRemoveMiddleMode))
                        {
                            string vf = applyLook ? $"{lookVf},scale=trunc(iw/2)*2:trunc(ih/2)*2" : "scale=trunc(iw/2)*2:trunc(ih/2)*2";
                            string[] cpuArgs = ["-hide_banner", "-loglevel", "error", "-y", "-ss", ss, "-i", media, "-t", dur, "-vf", vf,
                                "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", segPath];
                            rc = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, cpuArgs).ConfigureAwait(false);
                        }
                        if (rc != 0 || !File.Exists(segPath)) return rc == 0 ? 1 : rc;
                        partFiles.Add(segPath);
                        ctx.ReportProgress(10 + ((i + 1) * 75.0 / segments.Count), $"Prepared segment {i + 1}/{segments.Count}…");
                    }

                    string listPath = Path.Combine(workDir, "concat.txt");
                    static string Esc(string p) => p.Replace("'", "'\\''", StringComparison.Ordinal);
                    await File.WriteAllTextAsync(listPath, string.Join('\n', partFiles.Select(p => $"file '{Esc(p)}'")) + "\n", ct).ConfigureAwait(false);
                    ctx.ReportProgress(90, "Joining segments…");
                    string[] concatArgs = audioOnly
                        ? ["-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", partOutput]
                        : ["-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", "-movflags", "+faststart", partOutput];
                    int crc = await RunDirectCopyTrimAsync(ffmpeg.FfmpegPath, concatArgs).ConfigureAwait(false);
                    if (crc == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
                    {
                        File.Move(partOutput, output, overwrite: false);
                        ctx.ReportProgress(100, "Done");
                        return 0;
                    }
                    return crc == 0 ? 1 : crc;
                });

            if (exitCode == 0 && File.Exists(output))
            {
                RememberCopy(output, _clipRemoveMiddleMode ? "Cut middle" : $"Joined {segments.Count} segments");
                ActionStatusText.Text = $"Saved joined copy: {Path.GetFileName(output)}";
                ShowToast($"Saved joined copy ({segments.Count} segments): {Path.GetFileName(output)}", output);
            }
            else
            {
                ActionStatusText.Text = "Multi-segment export failed. Your original was not changed.";
            }
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "Multi-segment export cancelled.";
        }
        catch (Exception ex)
        {
            ActionStatusText.Text = $"Multi-segment export failed: {ex.Message}";
            ShowToast($"Multi-segment export failed: {ex.Message}", null);
        }
        finally
        {
            _clipSavingNow = false;
            try { if (File.Exists(partOutput)) File.Delete(partOutput); } catch { }
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private bool _clipHooked;
    private int _draggingClipHandle; // 0 = none, 1 = In, 2 = Out
    private double _clipDragGrabOffsetX;
    private long _lastClipDragScrubTicks;

    /// <summary>Opens the Trim Studio strip, or closes it again when it is already open.</summary>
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

    private async void ClipJumpIn_Click(object sender, RoutedEventArgs e)
    {
        if (!ClipReady()) return;
        long target = _clipIn ?? 0;
        await JumpClipPreviewAsync(target);
    }

    private async void ClipJumpOut_Click(object sender, RoutedEventArgs e)
    {
        if (!ClipReady()) return;
        long target = _clipOut ?? (long)TimelineSlider.Maximum;
        await JumpClipPreviewAsync(target);
    }

    private async Task JumpClipPreviewAsync(long targetMs)
    {
        if (_embedded && _engine is { HasMedia: true })
        {
            long now = Environment.TickCount64;
            _seekRestartGenAtCommit = _engine.PlaybackRestartGeneration;
            _pendingSeekTargetMs = targetMs;
            _seekIssuedAtMs = now;
            _seekGraceUntilMs = now + 450;
            _engine.Seek(targetMs);
            _syncingControls = true;
            try { TimelineSlider.Value = targetMs; }
            finally { _syncingControls = false; }
            CurrentTimeText.Text = FormatTime(targetMs);
        }
        else
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, targetMs));
        }
    }

    private void ClipReset_Click(object sender, RoutedEventArgs e) => ClipClear();

    private void ClipPlay_Click(object sender, RoutedEventArgs e) => ClipPlay();

    private void ClipSave_Click(object sender, RoutedEventArgs e) => ClipSave();

    private void ClipClose_Click(object sender, RoutedEventArgs e)
    {
        // Hide the trim strip but keep the I/O markers: the AI tools still use them.
        ClipPanel.Visibility = Visibility.Collapsed;
        SyncClipButtonTint();
        ApplyTransportHeight();
        PositionClipMarks();
        DrawClipKeyframeTicks();
    }

    private void SyncClipButtonTint()
    {
        if (ClipButton is null) return;
        bool active = ClipPanel?.Visibility == Visibility.Visible || _clipIn is not null || _clipOut is not null;
        ClipButton.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(0xE6, 0xBC, 0x6A))
            : new SolidColorBrush(Color.FromRgb(0xB0, 0x9A, 0x82));
    }

    private void ClipInFlag_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ClipReady()) return;
        _draggingClipHandle = 1;
        Panel.SetZIndex(ClipInFlag, 10);
        Panel.SetZIndex(ClipOutFlag, 5);
        double rightEdgeInFlag = Canvas.GetLeft(ClipInFlag) + ClipInFlag.Width - 4;
        _clipDragGrabOffsetX = e.GetPosition(ClipMarks).X - rightEdgeInFlag;
        ClipInFlag.CaptureMouse();
        e.Handled = true;
    }

    private void ClipOutFlag_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ClipReady()) return;
        _draggingClipHandle = 2;
        Panel.SetZIndex(ClipOutFlag, 10);
        Panel.SetZIndex(ClipInFlag, 5);
        double leftEdgeOutFlag = Canvas.GetLeft(ClipOutFlag) + 4;
        _clipDragGrabOffsetX = e.GetPosition(ClipMarks).X - leftEdgeOutFlag;
        ClipOutFlag.CaptureMouse();
        e.Handled = true;
    }

    private void ClipFlag_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingClipHandle == 0 || ClipMarks.ActualWidth <= 20 || TimelineSlider.Maximum <= 500)
        {
            return;
        }
        const double thumbInset = 8;
        double usable = Math.Max(1.0, ClipMarks.ActualWidth - (thumbInset * 2));
        double max = TimelineSlider.Maximum;
        double rawX = e.GetPosition(ClipMarks).X - _clipDragGrabOffsetX;
        double frac = Math.Clamp((rawX - thumbInset) / usable, 0.0, 1.0);
        long ms = (long)Math.Round(frac * max);
        // Subtle magnetic snap to nearby chapter/shot cut ticks (unless Shift is held)
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _chapterTimestampsMs.Length > 0)
        {
            long snapTolerance = Math.Max(300L, (long)(max * 0.008));
            foreach (long ch in _chapterTimestampsMs)
            {
                if (Math.Abs(ch - ms) <= snapTolerance)
                {
                    ms = ch;
                    break;
                }
            }
        }
        long minGap = 500;
        if (_draggingClipHandle == 1)
        {
            long upper = (_clipOut ?? (long)max) - minGap;
            _clipIn = Math.Clamp(ms, 0, Math.Max(0, upper));
            ms = _clipIn.Value;
        }
        else
        {
            long lower = (_clipIn ?? 0) + minGap;
            _clipOut = Math.Clamp(ms, Math.Min((long)max, lower), (long)max);
            ms = _clipOut.Value;
        }

        _videoEnhanceScope = EnhanceScopeMode.MarkedRange;
        _audioEnhanceScope = EnhanceScopeMode.MarkedRange;
        UpdateClipUi(skipKeyframeReload: true);
        SyncEnhanceRangeUi();

        // Keyframe-fast live scrub while dragging so high-bitrate video stays responsive.
        long now = Environment.TickCount64;
        if (_embedded && _engine is { HasMedia: true } && now - _lastClipDragScrubTicks >= 55)
        {
            _lastClipDragScrubTicks = now;
            _seekGraceUntilMs = now + 350;
            _engine.SeekFast(ms);
            CurrentTimeText.Text = FormatTime(ms);
        }
        e.Handled = true;
    }

    private void ClipFlag_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingClipHandle == 0) return;
        long? finalMs = _draggingClipHandle == 1 ? _clipIn : _clipOut;
        _draggingClipHandle = 0;
        if (ClipInFlag.IsMouseCaptured) ClipInFlag.ReleaseMouseCapture();
        if (ClipOutFlag.IsMouseCaptured) ClipOutFlag.ReleaseMouseCapture();
        if (finalMs is long ms && _embedded && _engine is { HasMedia: true })
        {
            long now = Environment.TickCount64;
            _seekRestartGenAtCommit = _engine.PlaybackRestartGeneration;
            _pendingSeekTargetMs = ms;
            _seekIssuedAtMs = now;
            _seekGraceUntilMs = now + 450;
            _engine.Seek(ms);
            _syncingControls = true;
            try { TimelineSlider.Value = ms; }
            finally { _syncingControls = false; }
            CurrentTimeText.Text = FormatTime(ms);
        }
        e.Handled = true;
    }

    private void ClipFlag_LostCapture(object sender, MouseEventArgs e)
    {
        _draggingClipHandle = 0;
    }

    /// <summary>Bottom bar height: the normal 96 px, plus room for the responsive 2-row trim strip when open.</summary>
    internal double TransportRowHeight => 96 + (ClipPanel?.Visibility == Visibility.Visible ? 78 : 0);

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

    /// <summary>Shows the strip and draggable gold brackets on the seek bar, with live kept duration.</summary>
    private void UpdateClipUi(bool skipKeyframeReload = false)
    {
        EnsureClipHooks();
        ClipPanel.Visibility = Visibility.Visible;
        SyncClipButtonTint();
        ApplyTransportHeight();
        long max = (long)Math.Max(0, TimelineSlider.Maximum);
        long effStart = _clipIn ?? 0;
        long effEnd = _clipOut ?? max;
        ClipInText.Text = ClipTime(effStart);
        ClipOutText.Text = max > 0 ? ClipTime(effEnd) : "end";
        long span = Math.Max(0, effEnd - effStart);
        if (ClipDurationText is not null)
        {
            ClipDurationText.Text = ClipTime(span);
        }
        ClipHintText.Text = (_clipSegments.Count, _clipRemoveMiddleMode, _clipIn, _clipOut) switch
        {
            ( > 0, true, _, _) => $"Remove Middle: {_clipSegments.Count} cut-out(s) queued · add more or click Save Trim.",
            ( > 0, false, _, _) => $"Multi-Segment Keep: {_clipSegments.Count} segment(s) queued · add more or click Save Trim.",
            (0, true, _, _) => "Remove Middle ON — marked range will be cut out and the ends joined cleanly.",
            (0, false, null, null) => "Drag the gold brackets on the bar (or press I / O), then click Save Trim.",
            _ => "Drag brackets to fine-tune · click times to jump · original never touched."
        };
        if (ClipSegmentsCountText is not null)
        {
            ClipSegmentsCountText.Text = _clipSegments.Count > 0 ? $"{_clipSegments.Count} seg" : "0 seg";
        }
        bool canAct = (span >= 500 || _clipSegments.Count > 0) && max >= 500;
        ClipPlayButton.IsEnabled = canAct;
        ClipSaveButton.IsEnabled = canAct;
        PositionClipMarks();
        if (!skipKeyframeReload)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, DrawClipKeyframeTicks);
            if (_ownedMediaPath is { } mp)
            {
                _ = LoadClipKeyframesAsync(mp);
            }
        }
    }

    private void PositionClipMarks()
    {
        double max = TimelineSlider.Maximum;
        double width = ClipMarks.ActualWidth;
        bool panelOpen = ClipPanel?.Visibility == Visibility.Visible;
        bool hasMarks = _clipIn is not null || _clipOut is not null;
        if ((!panelOpen && !hasMarks) || max <= 0 || width <= 8)
        {
            ClipMarks.Visibility = Visibility.Collapsed;
            return;
        }

        ClipMarks.Visibility = Visibility.Visible;
        const double thumbInset = 8;
        double usable = Math.Max(1.0, width - (thumbInset * 2));
        double X(long ms) => (Math.Clamp(ms / max, 0, 1) * usable) + thumbInset;
        double start = X(_clipIn ?? 0);
        double end = X(_clipOut ?? (long)max);
        double leftEdge = Math.Min(start, end);
        double rightEdge = Math.Max(start, end);

        ClipInFlag.Visibility = (panelOpen || _clipIn is not null) ? Visibility.Visible : Visibility.Collapsed;
        ClipOutFlag.Visibility = (panelOpen || _clipOut is not null) ? Visibility.Visible : Visibility.Collapsed;
        // In bracket extends left of leftEdge, Out bracket extends right of rightEdge -> zero overlap even at 0.5s apart.
        Canvas.SetLeft(ClipInFlag, Math.Max(0, leftEdge - ClipInFlag.Width + 4));
        Canvas.SetLeft(ClipOutFlag, Math.Min(width - ClipOutFlag.Width, rightEdge - 4));
        Canvas.SetLeft(ClipBand, leftEdge);
        ClipBand.Width = Math.Max(0, rightEdge - leftEdge);

        if (ClipDimLeft is not null && ClipDimRight is not null)
        {
            Canvas.SetLeft(ClipDimLeft, 0);
            ClipDimLeft.Width = Math.Max(0, leftEdge);
            Canvas.SetLeft(ClipDimRight, rightEdge);
            ClipDimRight.Width = Math.Max(0, width - rightEdge);
        }
    }
}
