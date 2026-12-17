using System.IO;
using System.Windows;
using System.Windows.Media;

namespace Lowbeam.App;

/// <summary>Voice and music switches for the whole video (the Sound card and the one-tap Music key).
/// The first time, the voice is split from the music in the background (Jobs card, cancellable, the video keeps
/// playing). Both stems are kept in a managed cache folder, added to the playing video as extra sound tracks and
/// mixed with a filter, so each can be switched on or off instantly. The original file is never touched.</summary>
public partial class MainWindow
{
    private const string VoiceStemTitle = "Voice stem";
    private const string MusicStemTitle = "Music stem";
    private bool _musicOffAuto;
    private bool _stemsBusy;
    private bool _stemVoiceOn = true;
    private bool _stemMusicOn = true;
    private string? _stemMedia;

    private (TrackInfo? Voice, TrackInfo? Music, TrackInfo? Original) StemTracks()
    {
        (IReadOnlyList<TrackInfo> tracks, _) = _engine!.ReadAudioTracks();
        TrackInfo? voice = tracks.FirstOrDefault(t => t.Id >= 0 && t.Name.Contains(VoiceStemTitle, StringComparison.Ordinal));
        TrackInfo? music = tracks.FirstOrDefault(t => t.Id >= 0 && t.Name.Contains(MusicStemTitle, StringComparison.Ordinal));
        TrackInfo? original = tracks.FirstOrDefault(t => t.Id >= 0 && t != voice && t != music);
        return (voice, music, original);
    }

    private void RefreshStemUi()
    {
        SoundVoiceButton.Content = _stemVoiceOn ? "Voice · on" : "Voice · off";
        SoundMusicButton.Content = _stemMusicOn ? "Music · on" : "Music · off";
        SoundVoiceButton.Foreground = (Brush)FindResource(_stemVoiceOn ? "TextBrush" : "DimTextBrush");
        SoundMusicButton.Foreground = (Brush)FindResource(_stemMusicOn ? "TextBrush" : "DimTextBrush");
        WatchRemoveMusicToggle.IsEnabled = !_stemsBusy;
        WatchRemoveMusicToggle.IsChecked = _stemsBusy || !_stemMusicOn;
        RefreshSoundModeButtons();
        MusicOffButton.Tag = _stemMusicOn ? "Music" : "Music off";
        MusicBarButton.Tag = _stemsBusy ? "Splitting…" : _stemMusicOn ? "Music on" : "Music off";
        MusicBarButton.Foreground = (Brush)FindResource(_stemMusicOn && !_stemsBusy ? "MutedTextBrush" : "PrimaryBrush");
        MusicOffButton.Foreground = (Brush)FindResource(_stemMusicOn ? "MutedTextBrush" : "PrimaryBrush");
        RefreshSubtitleSwitches();
        SoundStatus.Text = _engine is not null && StemTracks() is { Voice: not null, Music: not null }
            ? "Split. Switch either one on or off whenever you like."
            : _stemsBusy ? "Splitting voice from music. Watch the Jobs card; the video keeps playing."
            : "Not split yet. Tap Voice or Music to prepare this video.";
    }

    /// <summary>Makes sure the voice and music tracks are on the playing video. Returns false when it could not.</summary>
    private async Task<bool> EnsureStemsAsync()
    {
        if (_engine is null || _ownedMediaPath is not { } media)
        {
            ActionStatusText.Text = "Play a video first.";
            return false;
        }

        if (!string.Equals(_stemMedia, media, StringComparison.OrdinalIgnoreCase))
        {
            _stemMedia = media;
            _stemVoiceOn = true;
            _stemMusicOn = true;
        }

        if (StemTracks() is { Voice: not null, Music: not null })
        {
            return true;
        }

        if (_stemsBusy)
        {
            ActionStatusText.Text = "Still splitting voice and music — please wait a moment.";
            return false;
        }

        if (EnhanceCopyService.MusicOffCachedVoice(media) is not { } voicePath)
        {
            double seconds = (_engine.Read()?.LengthMilliseconds ?? 0) / 1000d;
            _stemsBusy = true;
            using CancellationTokenSource cancellation = new();
            JobRow job = BeginJob("Split voice and music", Path.GetFileName(media), () => cancellation.Cancel());
            job.Status = "Separating voices from music. This can take a while; the video keeps playing.";
            ActionStatusText.Text = "Splitting voice from music…";
            RefreshStemUi();
            HeavyJob(true);
            try
            {
                (string? made, string? reason) = await Task.Run(() => EnhanceCopyService.SeparateWholeFilmAsync(media, seconds, cancellation.Token));
                if (made is null)
                {
                    EndJob(job, "failed", reason ?? "Could not finish.");
                    ActionStatusText.Text = reason ?? "Could not split the sound.";
                    return false;
                }

                EndJob(job, "done", "Done. Voice and music are ready.", made);
                voicePath = made;
            }
            catch (OperationCanceledException)
            {
                EndJob(job, "stopped", "Cancelled. Nothing changed.");
                ActionStatusText.Text = "Splitting cancelled.";
                return false;
            }
            finally
            {
                _stemsBusy = false;
                HeavyJob(false);
            }
        }

        // The user may have opened another video while this ran.
        if (_engine is null || !string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _engine.AddAudioTrack(voicePath, VoiceStemTitle);
        _engine.AddAudioTrack(EnhanceCopyService.MusicOffMusicPath(media), MusicStemTitle);
        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (StemTracks() is { Voice: not null, Music: not null })
            {
                return true;
            }
            await Task.Delay(50);
        }
        return StemTracks() is { Voice: not null, Music: not null };
    }

    private void ApplyStemMix()
    {
        if (_engine is null || StemTracks() is not { Voice: { } v, Music: { } m, Original: { } o })
        {
            RefreshStemUi();
            return;
        }

        _engine.SetStemMix(v.Id, m.Id, _stemVoiceOn, _stemMusicOn, o.Id);
        RefreshStemUi();
        ActionStatusText.Text = (_stemVoiceOn, _stemMusicOn) switch
        {
            (true, true) => "Voice and music on: original sound",
            (true, false) => "Music off: voices only",
            (false, true) => "Voice off: music only",
            _ => "Voice and music both off",
        };
    }

    private async Task ToggleStemAsync(bool voice)
    {
        bool wasBusy = _stemsBusy;
        if (!await EnsureStemsAsync())
        {
            RefreshStemUi();
            if (!wasBusy)
            {
                ShowToast("Could not split voice and music tracks for this file.", null);
            }
            return;
        }

        if (voice)
        {
            _stemVoiceOn = !_stemVoiceOn;
        }
        else
        {
            _stemMusicOn = !_stemMusicOn;
        }

        ApplyStemMix();
    }

    private async void MusicOffButton_Click(object sender, RoutedEventArgs e) => await ToggleStemAsync(voice: false);

    private async void SoundVoice_Click(object sender, RoutedEventArgs e) => await ToggleStemAsync(voice: true);

    private async void SoundMusic_Click(object sender, RoutedEventArgs e) => await ToggleStemAsync(voice: false);

    private void SoundLouder_Click(object sender, RoutedEventArgs e) => VoiceBoostButton_Click(VoiceBoostButton, new RoutedEventArgs());

    private void SoundClean_Click(object sender, RoutedEventArgs e) => Enh_Click(EnhVoicesButton, new RoutedEventArgs());

    // Same as the Redo button in Search: throws the saved subtitles away (refresh), instead of handing back the cache.
    private void SoundSubs_Click(object sender, RoutedEventArgs e) => RedoSubtitles_Click(sender, e);

    private bool SoundOpen => SoundCard.Visibility == Visibility.Visible;

    private void SoundRailButton_Click(object sender, RoutedEventArgs e)
    {
        if (SideDrawer.Visibility == Visibility.Visible && SoundOpen)
        {
            CloseSound();
            return;
        }

        CloseOtherScreensForDrawer();
        ShowOnlyDrawerCard(SoundCard);
        SetDrawerOpen(true);
        if (_enhCancellation is null && _enhResult is null)
        {
            ResetEnhButtons();
        }

        RefreshStemUi();
        ActionStatusText.Text = "Sound";
    }

    private void CloseSound()
    {
        HideSplitCards();
        QueueCard.Visibility = Visibility.Visible;
        SetDrawerOpen(false);
    }

    private void CloseSound_Click(object sender, RoutedEventArgs e) => CloseSound();
}
