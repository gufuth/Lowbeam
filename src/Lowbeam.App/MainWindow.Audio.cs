using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

/// <summary>
/// Everyday audio: the same player handles music and podcasts, showing cover art and the title
/// on a warm lamp glow instead of a black video stage. Also holds the live "Louder voices" switch.
/// </summary>
public partial class MainWindow
{
    private static HashSet<string> AudioExtensions => MediaRegistry.AudioExtensionSet;

    private static readonly string VoiceBoostFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "voice-boost.on");

    private bool _audioOnly;
    private bool _voiceBoost = File.Exists(VoiceBoostFlag);

    private void RefreshVoiceBoostButton()
    {
        VoiceBoostButton.Content = "";
        VoiceBoostButton.Tag = _voiceBoost ? "Voices On" : "Voices Off";
        VoiceBoostButton.Foreground = _voiceBoost
            ? (Brush)FindResource("PrimaryBrush")
            : (Brush)FindResource("MutedTextBrush");
        SoundLouderButton.Content = _voiceBoost ? "Louder voices · on" : "Louder voices · off";
        SoundLouderButton.Foreground = (Brush)FindResource(_voiceBoost ? "PrimaryBrush" : "TextBrush");
        if (_engine is not null)
        {
            _engine.VoiceBoost = _voiceBoost;
        }
    }

    private void VoiceBoostButton_Click(object sender, RoutedEventArgs e)
    {
        _voiceBoost = !_voiceBoost;
        try
        {
            if (_voiceBoost)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(VoiceBoostFlag)!);
                File.WriteAllText(VoiceBoostFlag, string.Empty);
            }
            else if (File.Exists(VoiceBoostFlag))
            {
                File.Delete(VoiceBoostFlag);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still applies for this run.
        }

        RefreshVoiceBoostButton();
        ActionStatusText.Text = _voiceBoost ? "Louder voices on" : "Louder voices off";
        // Louder voices only changes what you hear. The subtitle writer never used it (ExtractAudioAsync ignores
        // cleanVoices since 11 Nov), so toggling it no longer throws the subtitles away and rewrites them.
    }

    private async Task ShowAudioStageAsync(string mediaPath, int generation)
    {
        _audioOnly = AudioExtensions.Contains(Path.GetExtension(mediaPath));
        UpdateVideoStageVisibility();
        if (!_audioOnly)
        {
            // A sound-only file with a video-style name (audio in an MP4 or WebM) has no picture.
            // Poll briefly until mpv reports stream dimensions instead of sleeping 700ms unconditionally.
            for (int wait = 0; wait < 14; wait++)
            {
                if (generation != _mediaGeneration || _closing) return;
                if (_engine?.Read() is { } probe && (probe.VideoWidth > 0 || probe.LengthMilliseconds > 0))
                {
                    if (probe.VideoWidth > 0) return;
                    _audioOnly = true;
                    UpdateVideoStageVisibility();
                    break;
                }
                await Task.Delay(50);
            }
            if (!_audioOnly) return;
        }

        AudioTitleText.Text = Path.GetFileNameWithoutExtension(mediaPath);
        AudioArtistText.Text = string.Empty;
        AudioAlbumText.Text = string.Empty;
        AudioArtImage.Source = null;

        // Tags and cover art arrive a moment after playback starts.
        for (int attempt = 0; attempt < 12 && _audioOnly && _ownedMediaPath == mediaPath; attempt++)
        {
            await Task.Delay(300);
            if (generation != _mediaGeneration || _closing)
            {
                return;
            }

            if (_engine?.ReadMeta() is not { } meta)
            {
                continue;
            }

            if (meta.Title is not null)
            {
                AudioTitleText.Text = meta.Title;
            }

            AudioArtistText.Text = meta.Artist ?? string.Empty;
            AudioAlbumText.Text = meta.Album ?? string.Empty;
            if (meta.ArtUri is { } art && Uri.TryCreate(art, UriKind.Absolute, out Uri? uri) && uri.IsFile && File.Exists(uri.LocalPath))
            {
                try
                {
                    BitmapImage image = new();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.UriSource = uri;
                    image.DecodePixelWidth = 520;
                    image.EndInit();
                    image.Freeze();
                    AudioArtImage.Source = image;
                    return;
                }
                catch (Exception exception) when (exception is IOException or NotSupportedException or InvalidOperationException)
                {
                    // Bad artwork: keep the lamp glyph.
                }
            }
        }
    }
}
