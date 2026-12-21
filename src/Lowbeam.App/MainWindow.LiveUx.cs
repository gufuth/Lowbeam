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

        CancelAndDisposeHoverCts();
        CancellationTokenSource cts = new();
        _hoverThumbCts = cts;
        _ = LoadHoverThumbnailAsync(media, hoverMs / 1000.0, cts.Token);
    }

    private async Task LoadHoverThumbnailAsync(string media, double sec, CancellationToken ct)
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
                if (ct.IsCancellationRequested || TimelineHoverPopup is null || !TimelineHoverPopup.IsOpen) return;
                BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, w * 4);
                bmp.Freeze();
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
        _engine.SetCompareSplitWipe(_watchCompareWipeOn, 0.5);
        if (WatchCompareWipeBtn is not null)
        {
            WatchCompareWipeBtn.Content = _watchCompareWipeOn ? "Split Wipe: ON" : "Split Wipe: OFF";
        }
    }

    private void WatchCompareClear_Click(object sender, RoutedEventArgs e)
    {
        _watchCompareWipeOn = false;
        _engine?.ClearCompareVideo();
        if (WatchCompareBar is not null) WatchCompareBar.Visibility = Visibility.Collapsed;
        if (WatchCompareWipeBtn is not null) WatchCompareWipeBtn.Content = "Split Wipe: OFF";
    }
}
