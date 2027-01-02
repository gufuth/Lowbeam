using System.IO;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>
/// Subtitles write themselves: when a video starts and it has no subtitle file beside it, the
/// private speech model transcribes it in the background. The result is cached, attached to the
/// playing video, and loaded into transcript search, with no button to press.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _autoTranscriptCancellation;

    private static readonly string AutoSubtitlesFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "auto-subtitles.on");

    private bool _autoSubtitles = File.Exists(AutoSubtitlesFlag);

    private static readonly string SubtitleLanguageFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "subtitle-language.txt");

    private static LocalTranscriptionLanguage LoadSubtitleLanguage()
    {
        try
        {
            if (File.Exists(SubtitleLanguageFile) &&
                Enum.TryParse(File.ReadAllText(SubtitleLanguageFile).Trim(), out LocalTranscriptionLanguage saved) &&
                Enum.IsDefined(saved))
            {
                return saved;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Fall back to auto-detect.
        }

        return LocalTranscriptionLanguage.Auto;
    }

    private static void SaveSubtitleLanguage(LocalTranscriptionLanguage language)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SubtitleLanguageFile)!);
            DurableFile.WriteAllText(SubtitleLanguageFile, language.ToString());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still applies for this run.
        }
    }

    private void SyncLanguageMenus()
    {
        foreach (ContextMenu menu in new[] { SubsLanguageMenu, TranscriptLanguageButton.ContextMenu }.Where(m => m is not null))
        {
            foreach (MenuItem item in menu.Items.OfType<MenuItem>())
            {
                item.IsChecked = item.Tag is string value &&
                    Enum.TryParse(value, out LocalTranscriptionLanguage language) &&
                    language == _transcriptionLanguage;
            }
        }

        TranscriptLanguageButtonText.Text = new LocalTranscriptionOptions(_transcriptionLanguage).LanguageLabel;
        SyncSpokenLangCombo();
        UpdateSoundLangBadge();
    }

    private void RefreshAutoSubtitlesButton()
    {
        AutoSubtitlesButton.Content = "";
        AutoSubtitlesButton.Tag = _autoSubtitles ? "Subs on" : "Make subs";
        AutoSubtitlesButton.Foreground = _autoSubtitles
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xBF, 0x58))
            : (System.Windows.Media.Brush)FindResource("MutedTextBrush");
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            if (WatchAutoSubsToggle is not null)
            {
                WatchAutoSubsToggle.IsChecked = _autoSubtitles;
            }
            if (SoundAutoSubsToggle is not null)
            {
                SoundAutoSubsToggle.IsChecked = _autoSubtitles;
            }
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
    }

    private void AutoSubtitlesButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _autoSubtitles = !_autoSubtitles;
        try
        {
            if (_autoSubtitles)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoSubtitlesFlag)!);
                File.WriteAllText(AutoSubtitlesFlag, string.Empty);
            }
            else if (File.Exists(AutoSubtitlesFlag))
            {
                File.Delete(AutoSubtitlesFlag);
                _autoTranscriptCancellation?.Cancel();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still applies for this run.
        }

        RefreshAutoSubtitlesButton();
        ActionStatusText.Text = _autoSubtitles ? "Auto subtitles on" : "Auto subtitles off";
        if (_autoSubtitles && _ownedMediaPath is { } playing)
        {
            _ = StartAutoTranscriptAsync(playing, _ownedSubtitlePath);
        }
    }

    /// <summary>True when the subtitles on screen are ones Lowbeam wrote itself (not a file the user supplied).</summary>
    private bool _subsGenerated;

    /// <summary>
    /// Picking a different subtitle language, or turning Voices on or off, rewrites the subtitles of the
    /// video that is playing right now. A subtitle file the user supplied is never replaced.
    /// </summary>
    private static readonly string IgnoreMusicFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "subtitles-ignore-music.on");

    private bool _subsIgnoreMusic = File.Exists(IgnoreMusicFlag);

    private static readonly string CatchQuietFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "subtitles-catch-quiet.on");

    private bool _subsCatchQuiet = File.Exists(CatchQuietFlag);

    /// <summary>Keeps the two subtitle switches in the Sound card in step with the real settings.</summary>
    private void RefreshSubtitleSwitches()
    {
        SoundQuietButton.Content = _subsCatchQuiet ? "Catch quiet speech · on" : "Catch quiet speech · off";
        SoundIgnoreButton.Content = _subsIgnoreMusic ? "Ignore music · on" : "Ignore music · off";
        SoundQuietButton.Foreground = (System.Windows.Media.Brush)FindResource(_subsCatchQuiet ? "PrimaryBrush" : "TextBrush");
        SoundIgnoreButton.Foreground = (System.Windows.Media.Brush)FindResource(_subsIgnoreMusic ? "PrimaryBrush" : "TextBrush");
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            IgnoreMusicBox.IsChecked = _subsIgnoreMusic;
            if (WatchIgnoreMusicToggle is not null)
            {
                WatchIgnoreMusicToggle.IsChecked = _subsIgnoreMusic;
            }
            if (SoundIgnoreMusicToggle is not null)
            {
                SoundIgnoreMusicToggle.IsChecked = _subsIgnoreMusic;
            }
            if (WatchCatchQuietToggle is not null)
            {
                WatchCatchQuietToggle.IsChecked = _subsCatchQuiet;
            }
            if (SoundCatchQuietToggle is not null)
            {
                SoundCatchQuietToggle.IsChecked = _subsCatchQuiet;
            }
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
    }

    private static void SetFlag(string path, bool on)
    {
        try
        {
            if (on)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, string.Empty);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still applies for this run.
        }
    }

    private void SoundQuiet_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _subsCatchQuiet = !_subsCatchQuiet;
        SetFlag(CatchQuietFlag, _subsCatchQuiet);
        RefreshSubtitleSwitches();
        if (_ownedMediaPath is not null)
        {
            RegenerateSubtitles(_subsCatchQuiet
                ? "Listening harder for quiet speech: rewriting the subtitles…"
                : "Back to normal listening: rewriting the subtitles…");
        }
    }

    private void SoundIgnore_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        IgnoreMusicBox.IsChecked = !_subsIgnoreMusic;
        IgnoreMusicBox_Click(IgnoreMusicBox, e);
        RefreshSubtitleSwitches();
    }

    /// <summary>"Ignore music": the subtitle writer listens to the voices alone, then the subtitles are rewritten.</summary>
    private void IgnoreMusicBox_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _subsIgnoreMusic = IgnoreMusicBox.IsChecked == true;
        try
        {
            if (_subsIgnoreMusic)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(IgnoreMusicFlag)!);
                File.WriteAllText(IgnoreMusicFlag, string.Empty);
            }
            else if (File.Exists(IgnoreMusicFlag))
            {
                File.Delete(IgnoreMusicFlag);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still applies for this run.
        }

        if (_ownedMediaPath is not null && (_autoSubtitles || _subsGenerated))
        {
            RegenerateSubtitles(_subsIgnoreMusic
                ? "Ignoring music: rewriting the subtitles from the voices alone…"
                : "Music back in: rewriting the subtitles…");
        }
    }

    /// <summary>"Redo subtitles": throw away the saved subtitles for this video and write them again from scratch.</summary>
    private void RedoSubtitles_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_ownedMediaPath is null || _lastReport?.Status != ProbeStatus.Ready)
        {
            ActionStatusText.Text = "Play a video first.";
            return;
        }

        if (_ownedMediaPath is { } media &&
            LockedTranscriptStore.TryGetState(media) is { Exists: true, UseLocked: true })
        {
            ActionStatusText.Text = "Subtitles are locked — turn off 'Use locked' first to rewrite them.";
            ShowToast("Subtitles are locked for this video — turn off 'Use locked' first.", null);
            return;
        }

        if (_ownedSubtitlePath is not null && !_subsGenerated)
        {
            ActionStatusText.Text = "This video came with its own subtitles, so they were left alone.";
            return;
        }

        RegenerateSubtitles("Redoing the subtitles from scratch…", refresh: true);
    }

    private void RegenerateSubtitles(string notice, bool refresh = false, bool allowOverrideExternal = false)
    {
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready)
        {
            return;
        }

        if (LockedTranscriptStore.TryGetState(media) is { Exists: true, UseLocked: true })
        {
            ActionStatusText.Text = "Subtitles are locked — turn off 'Use locked' first to rewrite them.";
            ShowToast("Subtitles are locked for this video — turn off 'Use locked' first.", null);
            return;
        }

        if (!allowOverrideExternal && _ownedSubtitlePath is not null && !_subsGenerated)
        {
            ShowToast("This video has its own subtitles. Switch subtitle engine to replace them.", null);
            return;
        }

        _ownedSubtitlePath = null;
        _subsGenerated = false;
        ClearCachedTranscriptViews();
        CancelTranscriptInlineEdit();
        ActionStatusText.Text = notice;
        _ = StartAutoTranscriptAsync(media, null, force: true, refresh: refresh);
    }

    private async Task StartAutoTranscriptAsync(string mediaPath, string? subtitlePath, bool force = false, bool refresh = false)
    {
        _autoTranscriptCancellation?.Cancel();

        if (!refresh && LockedTranscriptStore.TryGetState(mediaPath) is { Exists: true, UseLocked: true } locked)
        {
            _ownedSubtitlePath = locked.SrtPath;
            _subsGenerated = true;
            _engine?.ReloadSubtitle(locked.SrtPath);
            LoadTranscriptDocument(locked.SrtPath, mediaPath, announce: false);
            RefreshLockedSubtitlesUi();
            ActionStatusText.Text = $"Using locked subtitles ({locked.Label})";
            return;
        }

        if ((!_autoSubtitles && !force) || subtitlePath is not null)
        {
            return;
        }

        if (!force && _subEngine == LocalTranscriptionEngine.GeminiTranscribe1)
        {
            string msg = "Gemini Transcribe 1 ready — click Redo / Generate to run, then Save subtitles to keep them.";
            ActionStatusText.Text = msg;
            TranscriptStatusText.Text = msg;
            return;
        }
        if (force && _subEngine == LocalTranscriptionEngine.GeminiTranscribe1 && !ConfirmGeminiCloudCallIfNeeded(mediaPath))
        {
            ActionStatusText.Text = "Cloud transcription cancelled.";
            return;
        }

        CancellationTokenSource cancellation = new();
        _autoTranscriptCancellation = cancellation;
        try
        {
            LocalTranscriptionAdmission? admission = await Task.Run(GetTranscriptionAdmission);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }
            if (admission?.Ready != true && _subEngine == LocalTranscriptionEngine.WhisperCppTurbo)
            {
                TranscriptStatusText.Text = admission?.Summary ?? "Whisper Turbo runtime is not ready.";
                ActionStatusText.Text = TranscriptStatusText.Text;
                if (force)
                {
                    ShowToast(TranscriptStatusText.Text, null);
                }
                return;
            }
            string fallbackEngineId = _subEngine switch
            {
                LocalTranscriptionEngine.GeminiTranscribe1 => "gemini-transcribe-1",
                LocalTranscriptionEngine.Qwen3Asr => "qwen3-asr-1.7b",
                LocalTranscriptionEngine.ParakeetV3 => "parakeet-v3",
                _ => "faster-whisper-large-v3"
            };
            LocalTranscriptionWorkerManifest manifest = admission?.Manifest ?? new LocalTranscriptionWorkerManifest(
                fallbackEngineId, "1", string.Empty, 0, string.Empty, string.Empty, fallbackEngineId, 0, string.Empty, []);

            SetSoundTranscriptionProgress(true, "Preparing transcription…");
            Progress<LocalTranscriptionProgress> progress = new(update =>
            {
                if (!cancellation.IsCancellationRequested && !_operationInProgress)
                {
                    ActionStatusText.Text = string.IsNullOrWhiteSpace(update.Detail) ? "Writing subtitles…" : update.Detail;
                    TranscriptStatusText.Text = update.Detail;
                    SetSoundTranscriptionProgress(true, update.Detail, update.Fraction);
                }
            });
            LocalTranscriptionService service = new(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Lowbeam",
                    "Transcription"),
                FfmpegRuntimeValidator.Validate(),
                manifest,
                new WhisperCppTranscriptionWorker())
            {
                ViewerPositionMilliseconds = () => _engine?.Read()?.PositionMilliseconds ?? 0
            };
            string? livePath = null;
            long startAt = _engine?.Read()?.PositionMilliseconds ?? 0;
            LocalTranscriptionResult result = await service.GenerateAsync(
                mediaPath,
                new LocalTranscriptionOptions(
                    _transcriptionLanguage,
                    RemoveMusic: _subsIgnoreMusic || !_stemMusicOn,
                    CleanAudio: false,
                    RelaxedSpeechFiltering: _subsCatchQuiet,
                    SoundCaptions: _soundCuesEnabled,
                    TranslateToEnglishFlag: _translateToEnglish,
                    Engine: _subEngine,
                    PreCleanedAudioPath: GetActiveCleanedAudioPathForSubtitles(mediaPath),
                    AudioPipelineHash: GetActiveAudioPipelineHash(mediaPath)),
                progress,
                cancellation.Token,
                onPartial: path =>
                {
                    // Captions appear as each stretch finishes, instead of after the whole film.
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!cancellation.IsCancellationRequested &&
                            _ownedMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) == true)
                        {
                            _ownedSubtitlePath = path;
                            _subsGenerated = true;
                            _engine?.ReloadSubtitle(path);
                            LoadTranscriptDocument(path, mediaPath, announce: false);
                            RefreshLockedSubtitlesUi();
                            livePath = path;
                        }
                    });
                },
                startMilliseconds: startAt,
                refresh: refresh,
                useCache: false);
            if (cancellation.IsCancellationRequested ||
                _ownedMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) != true)
            {
                return;
            }

            string generated = result.Document.SourcePath;
            if (livePath is not null && !string.Equals(livePath, generated, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(generated, livePath, overwrite: true);
            }
            _engine?.ReloadSubtitle(generated);

            _ownedSubtitlePath = generated;
            _subsGenerated = true;
            LoadTranscriptDocument(generated, mediaPath, announce: false);
            if (_translateToEnglish && result.Warning is null)
            {
                _transcriptViewMode = TranscriptViewMode.English;
                _showingEnglishTranslation = true;
                UpdateSoundLangBadge();
                RefreshTranscriptViews();
            }
            if (result.Warning is null && _subEngine == LocalTranscriptionEngine.GeminiTranscribe1)
            {
                ActionStatusText.Text = "Gemini Transcribe 1 subtitles ready";
                if (!result.FromCache)
                {
                    ShowToast("Gemini Transcribe 1 subtitles ready.", null);
                }
            }
            else
            {
                ActionStatusText.Text = result.Warning is null ? "Subtitles ready" : "Original subtitles ready";
            }
            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                ShowToast(result.Warning, null);
            }
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or IOException or UnauthorizedAccessException or
                InvalidDataException or InvalidOperationException or TimeoutException or ArgumentException)
        {
            // Subtitles are a bonus; a failed run must never get in the way of playback.
            if (exception is not OperationCanceledException)
            {
                TranscriptStatusText.Text = $"Subtitles could not be written: {exception.Message}";
                ActionStatusText.Text = $"Subtitles failed: {exception.Message}";
                ShowToast(exception.Message, null);
            }
        }
        finally
        {
            if (ReferenceEquals(_autoTranscriptCancellation, cancellation))
            {
                _autoTranscriptCancellation = null;
                SetSoundTranscriptionProgress(false);
            }

            cancellation.Dispose();
        }
    }
}
