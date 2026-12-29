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
    private int _originalAudioTrackId = -1;
    private CancellationTokenSource? _stemsCts;

    private static string VoiceStemTitleFor(string engine) => $"{VoiceStemTitle} [{engine}]";
    private static string MusicStemTitleFor(string engine) => $"{MusicStemTitle} [{engine}]";

    private (TrackInfo? Voice, TrackInfo? Music, TrackInfo? Original) StemTracks(string? engine = null)
    {
        string activeEngine = NormalizeStemEngine(engine ?? EnhanceCopyService.StemEngine);
        string voiceTag = VoiceStemTitleFor(activeEngine);
        string musicTag = MusicStemTitleFor(activeEngine);
        (IReadOnlyList<TrackInfo> tracks, int curId) = _engine!.ReadAudioTracks();
        TrackInfo? voice = tracks.FirstOrDefault(t => t.Id >= 0 && t.Name.Contains(voiceTag, StringComparison.Ordinal));
        TrackInfo? music = tracks.FirstOrDefault(t => t.Id >= 0 && t.Name.Contains(musicTag, StringComparison.Ordinal));
        bool IsNativeTrack(TrackInfo t) => t.Id >= 0
            && !t.Name.Contains(VoiceStemTitle, StringComparison.Ordinal)
            && !t.Name.Contains(MusicStemTitle, StringComparison.Ordinal)
            && !t.Name.Contains("Voice Rescue", StringComparison.Ordinal)
            && !t.Name.Contains("SAM-Audio (", StringComparison.Ordinal);
        if (curId >= 0 && tracks.FirstOrDefault(t => t.Id == curId && IsNativeTrack(t)) is { } curNative)
        {
            _originalAudioTrackId = curNative.Id;
        }
        TrackInfo? original = tracks.FirstOrDefault(t => t.Id == _originalAudioTrackId && IsNativeTrack(t))
            ?? tracks.FirstOrDefault(IsNativeTrack);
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
    private async Task<bool> EnsureStemsAsync(string? engineOverride = null)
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

        string activeEngine = NormalizeStemEngine(engineOverride ?? EnhanceCopyService.StemEngine);
        if (StemTracks(activeEngine) is { Voice: not null, Music: not null })
        {
            return true;
        }

        if (_stemsBusy)
        {
            ActionStatusText.Text = "Still splitting voice and music — please wait a moment.";
            return false;
        }

        if (EnhanceCopyService.MusicOffCachedVoice(media, activeEngine) is not { } voicePath)
        {
            double seconds = (_engine.Read()?.LengthMilliseconds ?? 0) / 1000d;
            _stemsBusy = true;
            _stemsCts?.Cancel();
            _stemsCts?.Dispose();
            CancellationTokenSource cancellation = new();
            _stemsCts = cancellation;
            ActionStatusText.Text = "Splitting voice from music & singing…";
            RefreshStemUi();
            HeavyJob(true);
            try
            {
                (string? made, string? reason) = await Task.Run(() => EnhanceCopyService.SeparateWholeFilmAsync(media, seconds, cancellation.Token, activeEngine));
                if (made is null)
                {
                    ActionStatusText.Text = reason ?? "Could not split the sound.";
                    return false;
                }

                voicePath = made;
            }
            catch (OperationCanceledException)
            {
                ActionStatusText.Text = "Splitting cancelled.";
                return false;
            }
            finally
            {
                _stemsBusy = false;
                if (ReferenceEquals(_stemsCts, cancellation))
                {
                    _stemsCts = null;
                }
                cancellation.Dispose();
                HeavyJob(false);
            }
        }

        // The user may have opened another video while this ran.
        if (_engine is null || !string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _engine.AddAudioTrack(voicePath, VoiceStemTitleFor(activeEngine));
        _engine.AddAudioTrack(EnhanceCopyService.MusicOffMusicPath(media, activeEngine), MusicStemTitleFor(activeEngine));
        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (StemTracks(activeEngine) is { Voice: not null, Music: not null })
            {
                return true;
            }
            await Task.Delay(50);
        }
        return StemTracks(activeEngine) is { Voice: not null, Music: not null };
    }

    private bool _pendingResplitForEngine;

    /// <summary>When the user switches Stem engine while Music Off is already active on an open video,
    /// re-split live with the new engine and swap onto the new tracks without closing the video.</summary>
    private async Task ResplitActiveStemsForEngineAsync()
    {
        if (_engine is null || _ownedMediaPath is null || (_stemMusicOn && _stemVoiceOn))
        {
            return;
        }
        if (_stemsBusy)
        {
            _pendingResplitForEngine = true;
            return;
        }

        do
        {
            _pendingResplitForEngine = false;
            string requestedEngine = NormalizeStemEngine(EnhanceCopyService.StemEngine);
            ActionStatusText.Text = "Switching stem engine live (video stays open)…";
            if (await EnsureStemsAsync(requestedEngine))
            {
                ApplyStemMix(requestedEngine);
                if (!_pendingResplitForEngine)
                {
                    ShowToast("Switched music remover live — no need to reopen the video.", null);
                }
            }
            else
            {
                RefreshStemUi();
                string msg = string.IsNullOrWhiteSpace(ActionStatusText.Text)
                    ? "Could not switch music remover for this file."
                    : ActionStatusText.Text;
                ShowToast(msg, null);
                break;
            }
        }
        while (_pendingResplitForEngine && _engine is not null && _ownedMediaPath is not null && (!_stemMusicOn || !_stemVoiceOn));
    }

    private void ApplyStemMix(string? engineOverride = null)
    {
        if (_engine is null || StemTracks(engineOverride) is not { Voice: { } v, Music: { } m, Original: { } o })
        {
            RefreshStemUi();
            return;
        }

        bool keepVoiceRescue = _liveVoiceRescueOn && _stemVoiceOn && !_stemMusicOn;
        _samAudioLiveActive = false;
        _samAudioLiveWavPath = null;
        if (_liveVoiceRescueOn && !keepVoiceRescue)
        {
            _liveVoiceRescueOn = false;
            _liveVoiceRescueWavPath = null;
            SyncLiveVoiceRescueUi();
        }
        _engine.SetStemMix(v.Id, m.Id, _stemVoiceOn, _stemMusicOn, o.Id);
        RefreshStemUi();
        if (keepVoiceRescue)
        {
            ActionStatusText.Text = "Music off + Live Voice Rescue: chaining cleaned vocal track…";
            _ = ToggleLiveVoiceRescueAsync(true);
            return;
        }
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
        // Always allow returning to original sound (both voice + music ON) even if a different stem engine failed to split.
        bool nextVoice = voice ? !_stemVoiceOn : _stemVoiceOn;
        bool nextMusic = voice ? _stemMusicOn : !_stemMusicOn;
        if (nextVoice && nextMusic && _engine is not null && StemTracks().Original is { } orig)
        {
            _stemVoiceOn = true;
            _stemMusicOn = true;
            _samAudioLiveActive = false;
            _samAudioLiveWavPath = null;
            if (_liveVoiceRescueOn)
            {
                _liveVoiceRescueOn = false;
                _liveVoiceRescueWavPath = null;
                SyncLiveVoiceRescueUi();
            }
            _engine.SetAudioTrack(orig.Id);
            RefreshStemUi();
            ActionStatusText.Text = "Voice and music on: original sound";
            return;
        }

        bool wasBusy = _stemsBusy;
        string activeEngine = NormalizeStemEngine(EnhanceCopyService.StemEngine);
        if (!await EnsureStemsAsync(activeEngine))
        {
            RefreshStemUi();
            if (!wasBusy)
            {
                string msg = string.IsNullOrWhiteSpace(ActionStatusText.Text)
                    ? "Could not split voice and music tracks for this file."
                    : ActionStatusText.Text;
                ShowToast(msg, null);
            }
            return;
        }

        _stemVoiceOn = nextVoice;
        _stemMusicOn = nextMusic;

        ApplyStemMix(activeEngine);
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
