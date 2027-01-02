using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>The "More" key on the rail: rare tools folded into one menu so the main rail stays short.</summary>
public partial class MainWindow
{
    private void MoreRailButton_Click(object sender, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = MoreRailButton;
        MoreMenu.IsOpen = true;
    }

    private void MoreLibrary_Click(object sender, RoutedEventArgs e) => LibraryRailButton_Click(LibraryRailButton, new RoutedEventArgs());

    private void MoreUpNext_Click(object sender, RoutedEventArgs e) => QueueRailButton_Click(QueueRailButton, new RoutedEventArgs());

    private void MoreScenes_Click(object sender, RoutedEventArgs e) => ScenesRailButton_Click(ScenesRailButton, new RoutedEventArgs());

    private void MoreRecent_Click(object sender, RoutedEventArgs e) => HistoryRailButton_Click(HistoryRailButton, new RoutedEventArgs());

    private void MoreZoom_Click(object sender, RoutedEventArgs e) => ToggleZoomPanel();

    private bool _repeatOn;

    private void MoreRepeat_Click(object sender, RoutedEventArgs e) => SetRepeatState(MoreRepeatItem.IsChecked);

    private void RepeatButton_Click(object sender, RoutedEventArgs e) => SetRepeatState(!_repeatOn);

    private void SetRepeatState(bool on)
    {
        if (_engine is null || !_engine.SetRepeat(on))
        {
            on = false;
            ActionStatusText.Text = "Repeat is not available yet";
            ShowToast("Open a video first, then turn Repeat on", null);
            MoreRepeatItem.IsChecked = false;
            _repeatOn = false;
            return;
        }
        else
        {
            ActionStatusText.Text = on ? "This film will repeat" : "Repeat off";
        }

        _repeatOn = on;
        MoreRepeatItem.IsChecked = on;
        RepeatButton.Foreground = on ? (System.Windows.Media.Brush)FindResource("MintBrush") : (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA0, 0x9E, 0x9A));
        RepeatButton.Content = on ? "" : "";
        RepeatButton.ToolTip = on ? "Repeat is ON: this film plays again when it ends. Click to turn off." : "Repeat: play this film again when it ends (off)";
        ShowToast(on ? "Repeat on: this film will loop" : "Repeat off", null);
    }

    private void MoreSubEarlier_Click(object sender, RoutedEventArgs e) => NudgeTiming(audio: false, -0.1);

    private void MoreSubLater_Click(object sender, RoutedEventArgs e) => NudgeTiming(audio: false, 0.1);

    private void MoreAudioEarlier_Click(object sender, RoutedEventArgs e) => NudgeTiming(audio: true, -0.1);

    private void MoreAudioLater_Click(object sender, RoutedEventArgs e) => NudgeTiming(audio: true, 0.1);

    private void MoreSubBigger_Click(object sender, RoutedEventArgs e) => NudgeSubtitleSize(0.1);

    private void MoreSubSmaller_Click(object sender, RoutedEventArgs e) => NudgeSubtitleSize(-0.1);

    private void NudgeTiming(bool audio, double seconds)
    {
        // Menu entries say "earlier" or "later" from the viewer's side: sound that plays earlier needs a
        // smaller delay, subtitles that show earlier need a smaller delay too.
        double? now = _engine?.NudgeDelay(audio, seconds);
        string what = audio ? "Sound" : "Subtitles";
        ActionStatusText.Text = now is null
            ? $"{what} timing needs a film playing (and the main player engine)"
            : $"{what} timing {(now >= 0 ? "+" : "")}{now:0.0}s";
        RefreshTimingReadout();
    }

    private void NudgeSubtitleSize(double delta)
    {
        double? now = _engine?.NudgeSubtitleScale(delta);
        ActionStatusText.Text = now is null
            ? "Subtitle size needs a film playing (and the main player engine)"
            : $"Subtitle size {now * 100:0}%";
    }

    // ---------- Playlist button and quick save ----------

    private void PlaylistButton_Click(object sender, RoutedEventArgs e) => QueueRailButton_Click(QueueRailButton, new RoutedEventArgs());

    private void QueueMyPlaylists_Click(object sender, RoutedEventArgs e) => LibraryRailButton_Click(LibraryRailButton, new RoutedEventArgs());

    private void QueueSaveToggle_Click(object sender, RoutedEventArgs e)
    {
        if (QueueSavePanel.Visibility == Visibility.Visible)
        {
            QueueSavePanel.Visibility = Visibility.Collapsed;
            return;
        }

        QueueSavePanel.Visibility = Visibility.Visible;
        QueueSaveNameBox.Text = $"Playlist {DateTime.Now:MMM d}";
        QueueSaveNameBox.Focus();
        QueueSaveNameBox.SelectAll();
    }

    private void QueueSaveCancel_Click(object sender, RoutedEventArgs e) => QueueSavePanel.Visibility = Visibility.Collapsed;

    private void QueueSaveNameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            QueueSaveConfirm_Click(sender, e);
        }
        else if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            QueueSavePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void QueueSaveConfirm_Click(object sender, RoutedEventArgs e)
    {
        string name = QueueSaveNameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowToast("Type a name for the playlist first", null);
            return;
        }

        PlaylistNameTextBox.Text = name;
        LibraryStatusText.Text = string.Empty;
        SavePlaylistFromQueue();
        string result = string.IsNullOrWhiteSpace(LibraryStatusText.Text) ? "Nothing to save yet" : LibraryStatusText.Text;
        if (result.StartsWith("Saved", StringComparison.Ordinal))
        {
            QueueSavePanel.Visibility = Visibility.Collapsed;
            ShowToast($"Playlist “{name}” saved. Find it under My playlists.", null);
        }
        else
        {
            ShowToast(result, null);
        }
    }
}
