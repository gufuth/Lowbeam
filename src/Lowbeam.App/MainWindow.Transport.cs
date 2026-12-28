using System.Windows.Controls;
using System.Windows.Media;
using System.Windows;

namespace Lowbeam.App;

/// <summary>Raised keys along the bottom: Previous, Back 10, Frame, Pause, Frame, Forward 10, Next, Speed.</summary>
public partial class MainWindow
{
    private static readonly double[] SpeedSteps = [1.0, 1.25, 1.5, 2.0, 0.75, 0.5];

    private async Task SeekByAsync(long deltaMilliseconds)
    {
        long max = (long)Math.Max(0, TimelineSlider.Maximum - 500);
        long target = Math.Clamp((long)TimelineSlider.Value + deltaMilliseconds, 0, max);
        if (_embedded && _engine is { HasMedia: true })
        {
            long now = Environment.TickCount64;
            _seekGraceUntilMs = now + 350;
            _pendingSeekTargetMs = target;
            _seekIssuedAtMs = now;
            _seekRestartGenAtCommit = _engine.PlaybackRestartGeneration;
            _lastPlayheadDisplaySec = -1;
            _engine.Seek(target);
            _syncingControls = true;
            try
            {
                TimelineSlider.Value = target;
            }
            finally
            {
                _syncingControls = false;
            }
            CurrentTimeText.Text = FormatTime(target);
            UpdateShelfPlayhead(target);
        }
        else
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, target));
        }
        ActionStatusText.Text = $"{(deltaMilliseconds < 0 ? "Back" : "Forward")} {Math.Abs(deltaMilliseconds) / 1000} seconds";
    }

    private async void Back10Button_Click(object sender, RoutedEventArgs e) => await SeekByAsync(-10_000);

    private async void Forward10Button_Click(object sender, RoutedEventArgs e) => await SeekByAsync(10_000);

    private long _lastFrameStepTicks;

    private async Task StepFrameSmoothAsync(bool forward)
    {
        if (_embedded && _engine is { HasMedia: true })
        {
            long now = Environment.TickCount64;
            // Gentle guard so holding RepeatButton or key stays smooth (~18 fps forward, ~12 fps backward) without flooding libmpv.
            int minGapMs = forward ? 45 : 75;
            if (now - _lastFrameStepTicks < minGapMs)
            {
                return;
            }
            _lastFrameStepTicks = now;
            EngineSnapshot? snap = _engine.Read();
            double fps = snap?.FramesPerSecond > 1 ? snap.FramesPerSecond : 24.0;
            long frameMs = Math.Max(15, (long)Math.Round(1000.0 / fps));
            long estNextMs = Math.Clamp((snap?.PositionMilliseconds ?? (long)TimelineSlider.Value) + (forward ? frameMs : -frameMs), 0, (long)Math.Max(0, TimelineSlider.Maximum));
            _engine.StepFrame(forward, snap?.PositionMilliseconds ?? 0, fps);
            _seekGraceUntilMs = now + 120;
            _pendingSeekTargetMs = estNextMs;
            _seekIssuedAtMs = now;
            _seekRestartGenAtCommit = _engine.PlaybackRestartGeneration;
            _syncingControls = true;
            try { TimelineSlider.Value = estNextMs; }
            finally { _syncingControls = false; }
            CurrentTimeText.Text = FormatTime(estNextMs);
            ActionStatusText.Text = forward ? "Next frame" : "Previous frame";
            return;
        }
        await ExecuteControlAsync(new ControlRequest(ControlKind.FrameStep, forward ? 1 : -1));
    }

    private async void FrameBackButton_Click(object sender, RoutedEventArgs e)
    {
        // Prevent Spacebar from activating this RepeatButton after clicking it.
        if (ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, FrameBackButton))
        {
            System.Windows.Input.Keyboard.ClearFocus();
        }
        await StepFrameSmoothAsync(forward: false);
    }

    private async void FrameForwardButton_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, FrameForwardButton))
        {
            System.Windows.Input.Keyboard.ClearFocus();
        }
        await StepFrameSmoothAsync(forward: true);
    }

    /// <summary>Back to start of this file, or previous file in playlist/folder when already near the start.</summary>
    private async void PreviousButton_Click(object sender, RoutedEventArgs e) =>
        await NavigatePreviousMediaAsync(alwaysStepPrevious: false);

    private async void TransportNextButton_Click(object sender, RoutedEventArgs e) =>
        await NavigateNextMediaAsync(preferQueue: false);

    // Tapping the speed key opens a short list instead of cycling blind.
    private void SpeedButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SpeedButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (double speed in new[] { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            double chosen = speed;
            var item = new MenuItem
            {
                Header = speed == 1.0 ? "Normal" : $"{speed:0.##}×" + (speed < 1.0 ? "  (slow motion)" : ""),
                IsChecked = Math.Abs(chosen - _playbackRate) < 0.01,
            };
            item.Click += async (_, _) => await SetSpeedAsync(chosen);
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    private async Task SetSpeedAsync(double speed)
    {
        _playbackRate = speed;
        await ExecuteControlAsync(new ControlRequest(ControlKind.Speed, (long)Math.Round(_playbackRate * 100)));
        SpeedButton.Tag = $"{_playbackRate:0.##}×";
        SpeedButton.Foreground = Math.Abs(_playbackRate - 1.0) < 0.01
            ? new SolidColorBrush(Color.FromRgb(0xA0, 0x9E, 0x9A))
            : new SolidColorBrush(Color.FromRgb(0xED, 0xBF, 0x58));
    }

    private double _zoom = 1.0;
    private double _panX;
    private double _panY;

    private void ApplyZoom()
    {
        EngineSnapshot? snap = _engine?.Read();
        if (snap is null) { return; }
        _engine!.SetZoom(_zoom, _panX, _panY, snap.VideoWidth, snap.VideoHeight);
        ZoomButton.Tag = _zoom <= 1.001 ? "Fit" : $"{_zoom:0.#}×";
        ZoomButton.Foreground = _zoom <= 1.001 && !ZoomOpen
            ? new SolidColorBrush(Color.FromRgb(0xA0, 0x9E, 0x9A))
            : new SolidColorBrush(Color.FromRgb(0xED, 0xBF, 0x58));
        ActionStatusText.Text = _zoom <= 1.001 ? "Whole picture" : ZoomInfoLine();
    }

    /// <summary>Z key and the More-menu entry: flip between the whole picture and the last zoom.</summary>
    private void CycleZoom() => ZoomKey(0x5A);

    private void ZoomButton_Click(object sender, RoutedEventArgs e) => ToggleZoomPanel();

    private void PanZoom(double dx, double dy)
    {
        if (_zTargetZoom <= 1.001) { return; }
        double edge = 0.5 * (1 - 1.0 / _zTargetZoom);
        ZoomTo(_zTargetZoom, _zTargetCx + dx * edge, _zTargetCy + dy * edge);
    }

    private void ResetZoom() => ZoomTo(1, 0.5, 0.5);
}
