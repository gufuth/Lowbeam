using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

/// <summary>Phase 1 Live UX: Night Mode (Whisper Leveler), coalesced FFmpeg BGRA hover thumbnails (0 MB VRAM),
/// PLAYBACK_RESTART seek latch helpers, and Watch Mode Before/After compare.</summary>
public partial class MainWindow
{
    private long _seekRestartGenAtCommit;
    private CancellationTokenSource? _hoverThumbCts;
    private long _lastHoverThumbTickMs;
    private long _lastHoverBucketSec = -1;
    private string? _hoverFfmpegPath;

    internal bool HasSeekRestartCompleted()
    {
        if (_engine is null || _pendingSeekTargetMs < 0) return true;
        return _engine.PlaybackRestartGeneration > _seekRestartGenAtCommit;
    }

    private void WatchNightModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || WatchNightModeToggle is null) return;
        bool on = WatchNightModeToggle.IsChecked == true;
        _engine.NightMode = on;
        ActionStatusText.Text = on
            ? "Night Mode ON — lifting quiet whispers without pumping room noise"
            : "Night Mode OFF";
    }

    private void TimelineSlider_MouseLeave(object sender, MouseEventArgs e) => HideTimelineHoverPreview();

    private void HideTimelineHoverPreview()
    {
        CancelAndDisposeHoverCts();
        _lastHoverBucketSec = -1;
        if (TimelineHoverPopup is not null)
        {
            TimelineHoverPopup.IsOpen = false;
        }
    }

    private void CancelAndDisposeHoverCts()
    {
        CancellationTokenSource? old = Interlocked.Exchange(ref _hoverThumbCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
            old.Dispose();
        }
    }

    private void UpdateTimelineHoverPreview(MouseEventArgs e)
    {
        if (TimelineHoverPopup is null || TimelineHoverImage is null || TimelineHoverTimeText is null) return;
        if (!_embedded || _ownedMediaPath is not { } media || MediaRegistry.IsAudio(media) || MediaRegistry.IsImage(media) ||
            !File.Exists(media) || TimelineSlider.Maximum <= 1000)
        {
            HideTimelineHoverPreview();
            return;
        }

        Point pt = e.GetPosition(TimelineSlider);
        double width = Math.Max(1.0, TimelineSlider.ActualWidth);
        double frac = Math.Clamp(pt.X / width, 0.0, 1.0);
        long hoverMs = Math.Clamp((long)Math.Round(frac * TimelineSlider.Maximum), 0, (long)TimelineSlider.Maximum);

        TimelineHoverTimeText.Text = FormatTime(hoverMs);
        TimelineHoverPopup.HorizontalOffset = Math.Clamp(pt.X - 92, 0, Math.Max(0, width - 186));
        TimelineHoverPopup.VerticalOffset = -8;
        if (!TimelineHoverPopup.IsOpen)
        {
            TimelineHoverPopup.IsOpen = true;
        }

        long bucketSec = hoverMs / 1000;
        long now = Environment.TickCount64;
        if (bucketSec == _lastHoverBucketSec || now - _lastHoverThumbTickMs < 85)
        {
            return;
        }
        _lastHoverThumbTickMs = now;
        _lastHoverBucketSec = bucketSec;

        string cacheKey = $"{media}|{bucketSec}";
        if (TryGetCachedHoverThumb(cacheKey, out BitmapSource? cachedBmp) && cachedBmp is not null)
        {
            TimelineHoverImage.Source = cachedBmp;
            return;
        }

        CancelAndDisposeHoverCts();
        CancellationTokenSource cts = new();
        _hoverThumbCts = cts;
        _ = LoadHoverThumbnailAsync(media, hoverMs / 1000.0, cacheKey, cts.Token);
    }

    private const int MaxHoverThumbCacheEntries = 64;
    private readonly Dictionary<string, BitmapSource> _hoverThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _hoverThumbLru = new();

    private bool TryGetCachedHoverThumb(string key, out BitmapSource? bmp)
    {
        if (_hoverThumbCache.TryGetValue(key, out bmp))
        {
            _hoverThumbLru.Remove(key);
            _hoverThumbLru.AddFirst(key);
            return true;
        }
        return false;
    }

    private void PutCachedHoverThumb(string key, BitmapSource bmp)
    {
        if (_hoverThumbCache.ContainsKey(key))
        {
            _hoverThumbLru.Remove(key);
        }
        _hoverThumbCache[key] = bmp;
        _hoverThumbLru.AddFirst(key);
        while (_hoverThumbLru.Count > MaxHoverThumbCacheEntries && _hoverThumbLru.Last is { } oldest)
        {
            _hoverThumbLru.RemoveLast();
            _hoverThumbCache.Remove(oldest.Value);
        }
    }

    private async Task LoadHoverThumbnailAsync(string media, double sec, string cacheKey, CancellationToken ct)
    {
        try
        {
            if (_hoverFfmpegPath is null)
            {
                FfmpegRuntimeValidation ff = await Task.Run(() => FfmpegRuntimeValidator.Validate(), ct).ConfigureAwait(false);
                if (!ff.Ready) return;
                _hoverFfmpegPath = ff.FfmpegPath;
            }

            const int w = 320;
            const int h = 180;
            ProcessStartInfo psi = new()
            {
                FileName = _hoverFfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false
            };
            foreach (string a in new[]
            {
                "-hide_banner", "-loglevel", "quiet",
                "-ss", sec.ToString("0.##", CultureInfo.InvariantCulture),
                "-i", media, "-frames:v", "1",
                "-vf", $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:black",
                "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"
            })
            {
                psi.ArgumentList.Add(a);
            }

            using Process? p = Process.Start(psi);
            if (p is null) return;
            using CancellationTokenRegistration reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
            int expected = w * h * 4;
            byte[] buf = new byte[expected];
            int offset = 0;
            Stream stdout = p.StandardOutput.BaseStream;
            while (offset < expected)
            {
                int read = await stdout.ReadAsync(buf.AsMemory(offset, expected - offset), ct).ConfigureAwait(false);
                if (read <= 0) break;
                offset += read;
            }
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || offset < expected) return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, w * 4);
                bmp.Freeze();
                PutCachedHoverThumb(cacheKey, bmp);
                if (ct.IsCancellationRequested || TimelineHoverPopup is null || !TimelineHoverPopup.IsOpen) return;
                TimelineHoverImage.Source = bmp;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private bool _watchCompareWipeOn;
    private bool _liveVoiceRescueOn;
    private bool _liveVoiceRescueBusy;
    private int _preVoiceRescueTrackId = -1;
    private string? _liveVoiceRescueWavPath;
    private CancellationTokenSource? _liveVoiceRescueCts;
    private const string VoiceRescueTrackTitle = "Voice Rescue (48 kHz)";

    private void CancelAndDisposeVoiceRescueCts()
    {
        CancellationTokenSource? old = Interlocked.Exchange(ref _liveVoiceRescueCts, null);
        if (old is not null)
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { }
            old.Dispose();
        }
    }

    private void SyncLiveVoiceRescueUi()
    {
        if (WatchLiveVoiceRescueToggle is not null)
        {
            WatchLiveVoiceRescueToggle.IsEnabled = !_liveVoiceRescueBusy;
            WatchLiveVoiceRescueToggle.IsChecked = _liveVoiceRescueOn;
        }
        if (SoundLiveVoiceRescueToggle is not null)
        {
            SoundLiveVoiceRescueToggle.IsEnabled = !_liveVoiceRescueBusy;
            SoundLiveVoiceRescueToggle.IsChecked = _liveVoiceRescueOn;
        }
    }

    private void ResetLiveVoiceRescueForNewMedia()
    {
        CancelAndDisposeVoiceRescueCts();
        _liveVoiceRescueOn = false;
        _liveVoiceRescueBusy = false;
        _preVoiceRescueTrackId = -1;
        _liveVoiceRescueWavPath = null;
        SyncLiveVoiceRescueUi();
    }

    private async void WatchLiveVoiceRescueToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantOn = sender is System.Windows.Controls.CheckBox cb && cb.IsChecked == true;
        await ToggleLiveVoiceRescueAsync(wantOn);
    }

    private async void SoundLiveVoiceRescueToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantOn = sender is System.Windows.Controls.CheckBox cb && cb.IsChecked == true;
        await ToggleLiveVoiceRescueAsync(wantOn);
    }

    private async Task ToggleLiveVoiceRescueAsync(bool wantOn)
    {
        if (_engine is null || _ownedMediaPath is not { } media || !File.Exists(media))
        {
            _liveVoiceRescueOn = false;
            SyncLiveVoiceRescueUi();
            ActionStatusText.Text = "Open a video or audio file first.";
            return;
        }

        if (_liveVoiceRescueBusy)
        {
            SyncLiveVoiceRescueUi();
            return;
        }

        if (!wantOn)
        {
            _liveVoiceRescueOn = false;
            _liveVoiceRescueWavPath = null;
            // Restore harmonious audio track: vocal stem if Music Off is active, otherwise the track playing before rescue.
            (TrackInfo? v, TrackInfo? m, TrackInfo? orig) = StemTracks();
            if (!_stemMusicOn && v is not null && m is not null && orig is not null)
            {
                _engine.SetStemMix(v.Id, m.Id, _stemVoiceOn, _stemMusicOn, orig.Id);
            }
            else if (_preVoiceRescueTrackId > 0)
            {
                _engine.SetAudioTrack(_preVoiceRescueTrackId);
            }
            else if (orig is not null)
            {
                _engine.SetAudioTrack(orig.Id);
            }
            SyncLiveVoiceRescueUi();
            ActionStatusText.Text = "Live Voice Rescue OFF (original sound restored)";
            return;
        }

        // Harmony: if Remove music & singing is currently ON, run LavaSR on the separated vocal stem!
        string? vocalStem = (!_stemMusicOn && EnhanceCopyService.MusicOffCachedVoice(media) is { } cachedStem && File.Exists(cachedStem))
            ? cachedStem
            : null;
        string targetTrackTitle = vocalStem is not null
            ? $"Voice Rescue + Music Off ({EnhanceCopyService.StemEngine})"
            : VoiceRescueTrackTitle;

        (IReadOnlyList<TrackInfo> existingTracks, int currentTrackId) = _engine.ReadAudioTracks();
        if (currentTrackId > 0 && existingTracks.FirstOrDefault(t => t.Id == currentTrackId) is { } curTrack &&
            !curTrack.Name.Contains("Voice Rescue", StringComparison.Ordinal))
        {
            _preVoiceRescueTrackId = currentTrackId;
        }
        TrackInfo? already = existingTracks.FirstOrDefault(t => t.Name.Contains(targetTrackTitle, StringComparison.Ordinal));
        if (already is not null)
        {
            _engine.SetAudioTrack(already.Id);
            _liveVoiceRescueOn = true;
            _samAudioLiveActive = false;
            _samAudioLiveWavPath = null;
            SyncLiveVoiceRescueUi();
            ActionStatusText.Text = vocalStem is not null
                ? "Live Voice Rescue ON (harmonized with Music Off)"
                : "Live Voice Rescue ON (48 kHz crisp voice)";
            if (_autoSubtitles || _subsGenerated)
            {
                RegenerateSubtitles("Live Voice Rescue ON: refreshing subtitles from crisp 48 kHz voice…");
            }
            return;
        }

        CancelAndDisposeVoiceRescueCts();
        CancellationTokenSource cts = new();
        _liveVoiceRescueCts = cts;
        _liveVoiceRescueBusy = true;
        SyncLiveVoiceRescueUi();
        ActionStatusText.Text = "Preparing Live Voice Rescue (48 kHz)… video keeps playing";
        try
        {
            FfmpegRuntimeValidation ff = await Task.Run(() => FfmpegRuntimeValidator.Validate(), cts.Token);
            if (!ff.Ready)
            {
                _liveVoiceRescueOn = false;
                ActionStatusText.Text = "FFmpeg is not ready on this PC.";
                return;
            }
            (string? wavPath, string? reason) = await EnhanceCopyService.PrepareLiveVoiceRescueAsync(
                media, vocalStem, ff, cts.Token);
            if (cts.IsCancellationRequested || wavPath is null || !string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                _liveVoiceRescueOn = false;
                if (!cts.IsCancellationRequested && !string.IsNullOrWhiteSpace(reason))
                {
                    ActionStatusText.Text = reason;
                    ShowToast(reason, null);
                }
                return;
            }

            _engine.AddAudioTrack(wavPath, targetTrackTitle);
            (IReadOnlyList<TrackInfo> updated, _) = _engine.ReadAudioTracks();
            TrackInfo? added = updated.LastOrDefault(t => t.Name.Contains(targetTrackTitle, StringComparison.Ordinal));
            if (added is not null)
            {
                _engine.SetAudioTrack(added.Id);
                _liveVoiceRescueOn = true;
                _liveVoiceRescueWavPath = wavPath;
                _samAudioLiveActive = false;
                _samAudioLiveWavPath = null;
                ActionStatusText.Text = vocalStem is not null
                    ? "Live Voice Rescue ON — 48 kHz crisp voice + Music Off active inside this video"
                    : "Live Voice Rescue ON — 48 kHz crisp voice active inside this video";
                ShowToast("Live Voice Rescue (48 kHz) is now active on this video — toggle off anytime.", null);
                if (_autoSubtitles || _subsGenerated)
                {
                    RegenerateSubtitles("Live Voice Rescue ON: refreshing subtitles from crisp 48 kHz voice…");
                }
            }
            else
            {
                _liveVoiceRescueOn = false;
                ActionStatusText.Text = "Could not attach rescued audio track.";
            }
        }
        catch (OperationCanceledException)
        {
            _liveVoiceRescueOn = false;
            ActionStatusText.Text = "Live Voice Rescue cancelled.";
        }
        finally
        {
            if (ReferenceEquals(_liveVoiceRescueCts, cts))
            {
                _liveVoiceRescueCts = null;
                _liveVoiceRescueBusy = false;
                SyncLiveVoiceRescueUi();
            }
            cts.Dispose();
        }
    }

    /// <summary>Attaches a whole-video enhanced copy for Hold-\ A/B compare or 60fps GLSL curtain wipe.</summary>
    internal void OfferWatchCompare(string enhancedPath, bool isWholeVideo)
    {
        if (_engine is null || !isWholeVideo || !File.Exists(enhancedPath)) return;
        if (_engine.AttachCompareVideo(enhancedPath))
        {
            _watchCompareWipeOn = false;
            if (WatchCompareBar is not null) WatchCompareBar.Visibility = Visibility.Visible;
            if (WatchCompareTitleText is not null) WatchCompareTitleText.Text = $"Compare: {Path.GetFileName(enhancedPath)} · Hold \\ for original";
            if (WatchCompareWipeBtn is not null) WatchCompareWipeBtn.Content = "Split Wipe: OFF";
            ShowToast("Loaded enhanced copy — hold \\ anytime to peek original.", null);
        }
    }

    private void WatchCompareWipe_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || !_engine.HasCompareTrack) return;
        _watchCompareWipeOn = !_watchCompareWipeOn;
        double split = WatchCompareSplitSlider?.Value ?? 0.5;
        _engine.SetCompareSplitWipe(_watchCompareWipeOn, split);
        if (WatchCompareWipeBtn is not null)
        {
            WatchCompareWipeBtn.Content = _watchCompareWipeOn ? "Split Wipe: ON" : "Split Wipe: OFF";
        }
        if (WatchCompareSplitRow is not null)
        {
            WatchCompareSplitRow.Visibility = _watchCompareWipeOn ? Visibility.Visible : Visibility.Collapsed;
        }
        if (!string.IsNullOrWhiteSpace(_engine.LastCompareStatusNote))
        {
            ActionStatusText.Text = _engine.LastCompareStatusNote;
        }
    }

    private void WatchCompareSplitSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (WatchCompareSplitPctText is not null)
        {
            WatchCompareSplitPctText.Text = $"{Math.Round(e.NewValue * 100):0}%";
        }
        if (_engine is not null && _watchCompareWipeOn)
        {
            _engine.UpdateCompareSplitPosition(e.NewValue);
        }
    }

    private void WatchCompareClear_Click(object sender, RoutedEventArgs e)
    {
        _watchCompareWipeOn = false;
        _engine?.ClearCompareVideo();
        if (WatchCompareBar is not null) WatchCompareBar.Visibility = Visibility.Collapsed;
        if (WatchCompareSplitRow is not null) WatchCompareSplitRow.Visibility = Visibility.Collapsed;
        if (WatchCompareWipeBtn is not null) WatchCompareWipeBtn.Content = "Split Wipe: OFF";
    }
}
