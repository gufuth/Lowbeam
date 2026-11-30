using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>Pick the audio language and subtitle track of the video that is playing.</summary>
public partial class MainWindow
{
    private void TracksButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || !_engine.HasMedia)
        {
            ActionStatusText.Text = "Open a video first";
            return;
        }

        (IReadOnlyList<TrackInfo> audio, int audioNow) = _engine.ReadAudioTracks();
        (IReadOnlyList<TrackInfo> subtitles, int subtitleNow) = _engine.ReadSubtitleTracks();
        ContextMenu menu = new() { PlacementTarget = TracksButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };

        AddSection(menu, "Audio", audio, audioNow, id => _engine.SetAudioTrack(id), "Audio");
        menu.Items.Add(new Separator());
        AddSection(menu, "Subtitles", subtitles, subtitleNow, id => _engine.SetSubtitleTrack(id), "Subtitles");
        menu.IsOpen = true;
    }

    private void AddSection(
        ContextMenu menu,
        string title,
        IReadOnlyList<TrackInfo> tracks,
        int current,
        Action<int> choose,
        string statusWord)
    {
        menu.Items.Add(new MenuItem { Header = title, IsEnabled = false, FontWeight = FontWeights.SemiBold });
        // libVLC lists a "Disable" entry first; only real choices beyond it are worth a menu.
        if (tracks.Count <= 1)
        {
            menu.Items.Add(new MenuItem
            {
                Header = statusWord == "Audio" ? "Only one audio track in this video" : "No subtitles in this video",
                IsEnabled = false
            });
            return;
        }

        foreach (TrackInfo track in tracks)
        {
            string label = track.Id == -1 ? "Off" : track.Name;
            MenuItem item = new() { Header = label, IsChecked = track.Id == current, IsCheckable = false };
            item.Click += (_, _) =>
            {
                choose(track.Id);
                ActionStatusText.Text = $"{statusWord}: {label}";
            };
            menu.Items.Add(item);
        }
    }
}
