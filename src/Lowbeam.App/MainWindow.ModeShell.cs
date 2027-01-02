using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

public partial class MainWindow
{
    private enum AppMode { Watch, Pictures, Sound }

    private AppMode _activeMode = AppMode.Watch;
    private bool _inspectorOpen = false;
    private bool _watchInspectorPreference = false;
    private bool _translateToEnglish = File.Exists(TranslateToEnglishFlag);
    private bool _soundCuesEnabled = !File.Exists(SoundCuesOffFlag);

    private static readonly string TranslateToEnglishFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "subtitles-translate-en.on");

    private static readonly string SoundCuesOffFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "subtitles-sound-cues.off");

    private bool _syncingSubtitleUi;

    private void InitModeShell()
    {
        _syncingSubtitleUi = true;
        try
        {
            WatchAutoSubsToggle.IsChecked = _autoSubtitles;
            SoundAutoSubsToggle.IsChecked = _autoSubtitles;
            WatchTranslateToggle.IsChecked = _translateToEnglish;
            SoundTranslateToggle.IsChecked = _translateToEnglish;
            WatchSoundCuesToggle.IsChecked = _soundCuesEnabled;
            SoundSoundCuesToggle.IsChecked = _soundCuesEnabled;
            WatchIgnoreMusicToggle.IsChecked = _subsIgnoreMusic;
            SoundIgnoreMusicToggle.IsChecked = _subsIgnoreMusic;
            WatchCatchQuietToggle.IsChecked = _subsCatchQuiet;
            SoundCatchQuietToggle.IsChecked = _subsCatchQuiet;
            WatchRemoveMusicToggle.IsChecked = !_stemMusicOn;
            _liveNoiseReduction = false;
            if (WatchRemoveNoiseToggle is not null)
            {
                WatchRemoveNoiseToggle.IsChecked = false;
            }
            EnhanceCopyService.StemEngine = LoadStemEngine();
            SyncSpokenLangCombo();
            SyncSubEngineCombo();
            SyncStemEngineCombos();
            SyncCloudGpuUi();
            RefreshPresetCombos();
            RefreshTimingReadout();
            UpdateActiveAudioChainPill();
            SetDrawerOpen(_inspectorOpen);
            SyncToggleInspectorPill();
        }
        finally
        {
            _syncingSubtitleUi = false;
        }
    }

    private void SyncToggleInspectorPill()
    {
        if (ToggleInspectorButton is not null)
        {
            ToggleInspectorButton.Tag = _inspectorOpen ? "Active" : null;
            ToggleInspectorButton.ToolTip = _inspectorOpen ? "Hide right tools panel" : "Show right tools panel";
        }
    }

    private void SyncSpokenLangCombo()
    {
        string targetTag = _transcriptionLanguage == LocalTranscriptionLanguage.Translate
            ? "Auto"
            : _transcriptionLanguage.ToString();
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            foreach (ComboBox? combo in new[] { WatchSpokenLangCombo, SoundSpokenLangCombo })
            {
                if (combo is null)
                {
                    continue;
                }
                foreach (ComboBoxItem item in combo.Items.OfType<ComboBoxItem>())
                {
                    if (string.Equals(item.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        break;
                    }
                }
            }
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
    }

    private void SwitchMode(AppMode mode)
    {
        _activeMode = mode;
        WatchModeRailButton.Tag = mode == AppMode.Watch ? "Active" : null;
        PicturesModeRailButton.Tag = mode == AppMode.Pictures ? "Active" : null;
        SoundModeRailButton.Tag = mode == AppMode.Sound ? "Active" : null;

        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        CloseCommandPalette();

        QueueCard.Visibility = Visibility.Collapsed;
        WatchInspectorPanel.Visibility = mode == AppMode.Watch ? Visibility.Visible : Visibility.Collapsed;
        PicturesInspectorPanel.Visibility = mode == AppMode.Pictures ? Visibility.Visible : Visibility.Collapsed;
        SoundInspectorPanel.Visibility = mode == AppMode.Sound ? Visibility.Visible : Visibility.Collapsed;
        WatchQuickActionsPanel.Visibility = Visibility.Collapsed;

        // Hide video-only transport controls in Sound Mode so audio playback stays clean and uncluttered.
        Visibility videoOnlyVis = mode == AppMode.Watch ? Visibility.Visible : Visibility.Collapsed;
        if (ZoomButton is not null) ZoomButton.Visibility = videoOnlyVis;
        if (ScreenshotTransportButton is not null) ScreenshotTransportButton.Visibility = videoOnlyVis;
        if (MiniPlayerButton is not null) MiniPlayerButton.Visibility = videoOnlyVis;
        if (FocusModeButton is not null) FocusModeButton.Visibility = videoOnlyVis;
        if (FullscreenButton is not null) FullscreenButton.Visibility = videoOnlyVis;
        if (FrameBackButton is not null) FrameBackButton.Visibility = videoOnlyVis;
        if (FrameForwardButton is not null) FrameForwardButton.Visibility = videoOnlyVis;

        PicturesStage.Visibility = mode == AppMode.Pictures ? Visibility.Visible : Visibility.Collapsed;
        SoundStage.Visibility = mode == AppMode.Sound ? Visibility.Visible : Visibility.Collapsed;
        if (ScenesRailButton is not null)
        {
            ScenesRailButton.Visibility = mode == AppMode.Watch ? Visibility.Visible : Visibility.Collapsed;
        }
        if (mode != AppMode.Watch && SessionTitlePanel is not null)
        {
            SessionTitlePanel.Visibility = Visibility.Collapsed;
        }

        if (!_fullscreen && !_focusMode)
        {
            TransportRow.Height = mode == AppMode.Pictures ? new GridLength(0) : new GridLength(TransportRowHeight);
        }

        UpdateVideoStageVisibility();
        UpdateTopBarFilename();
        if (mode is AppMode.Pictures or AppMode.Sound)
        {
            _inspectorOpen = true;
            SetDrawerOpen(true);
        }
        else
        {
            _inspectorOpen = _watchInspectorPreference;
            SetDrawerOpen(_inspectorOpen);
        }
        SyncToggleInspectorPill();
    }

    private void EnsureModeDrawerVisible()
    {
        if (!_inspectorOpen)
        {
            return;
        }
        DrawerColumn.Width = new GridLength(332);
        SideDrawer.Visibility = Visibility.Visible;
    }

    private void UpdateTopBarFilename()
    {
        if (_activeMode == AppMode.Pictures && _currentPicturePath is { } pic)
        {
            TopBarFilenameText.Text = Path.GetFileName(pic);
        }
        else if (_ownedMediaPath is { } media)
        {
            TopBarFilenameText.Text = Path.GetFileName(media);
        }
        else
        {
            TopBarFilenameText.Text = "No file open";
        }
    }

    private void WatchModeRailButton_Click(object sender, RoutedEventArgs e) => SwitchMode(AppMode.Watch);

    private void PicturesModeRailButton_Click(object sender, RoutedEventArgs e) => SwitchMode(AppMode.Pictures);

    private void SoundModeRailButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchMode(AppMode.Sound);
        if (_ownedMediaPath is { } media && File.Exists(media))
        {
            _ = LoadSoundStageForMediaAsync(media);
        }
    }

    private void ToggleInspector_Click(object sender, RoutedEventArgs e)
    {
        _inspectorOpen = !_inspectorOpen;
        if (_activeMode == AppMode.Watch)
        {
            _watchInspectorPreference = _inspectorOpen;
        }
        SetDrawerOpen(_inspectorOpen);
        SyncToggleInspectorPill();
    }

    private void CloseQueueDrawer_Click(object sender, RoutedEventArgs e)
    {
        QueueCard.Visibility = Visibility.Collapsed;
        WatchInspectorPanel.Visibility = _activeMode == AppMode.Watch ? Visibility.Visible : Visibility.Collapsed;
        PicturesInspectorPanel.Visibility = _activeMode == AppMode.Pictures ? Visibility.Visible : Visibility.Collapsed;
        SoundInspectorPanel.Visibility = _activeMode == AppMode.Sound ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WatchInspectorTab_Changed(object sender, RoutedEventArgs e)
    {
        if (LookTabContent is null || AudioSubsTabContent is null || CutAiTabContent is null || FrameTabContent is null || TextTabContent is null || WatchInspectorScrollViewer is null)
        {
            return;
        }

        bool isTextTab = InspectorTabText.IsChecked == true;
        WatchInspectorScrollViewer.Visibility = isTextTab ? Visibility.Collapsed : Visibility.Visible;
        TextTabContent.Visibility = isTextTab ? Visibility.Visible : Visibility.Collapsed;

        LookTabContent.Visibility = InspectorTabLook.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AudioSubsTabContent.Visibility = InspectorTabAudioSubs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CutAiTabContent.Visibility = InspectorTabCutAi.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FrameTabContent.Visibility = InspectorTabFrame.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (isTextTab)
        {
            RefreshTranscriptViews();
        }
        else if (InspectorTabCutAi.IsChecked == true)
        {
            UpdateAutoRecommendPill();
        }
        else if (InspectorTabFrame.IsChecked == true)
        {
            EnsureZoomBox();
            _ = RefreshZoomStillAsync();
            SyncZoomUi();
        }
        else if (FrameZoomBoxToggle.IsChecked != true)
        {
            _zoomBoxOverlay?.Hide();
        }
    }

    private void SelectWatchInspectorTab(RadioButton tab)
    {
        _watchInspectorPreference = true;
        _inspectorOpen = true;
        SwitchMode(AppMode.Watch);
        tab.IsChecked = true;
        SetDrawerOpen(true);
        SyncToggleInspectorPill();
    }

    private void WatchAutoSubsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        bool want = WatchAutoSubsToggle.IsChecked == true;
        if (want != _autoSubtitles)
        {
            AutoSubtitlesButton_Click(AutoSubtitlesButton, new RoutedEventArgs());
        }
    }

    private void SoundAutoSubsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        bool want = SoundAutoSubsToggle.IsChecked == true;
        if (want != _autoSubtitles)
        {
            AutoSubtitlesButton_Click(AutoSubtitlesButton, new RoutedEventArgs());
        }
    }

    private void SoundInspectorTab_Changed(object sender, RoutedEventArgs e)
    {
        if (SoundTranscribeTabContent is null || SoundRestoreTabContent is null)
        {
            return;
        }
        bool transcribe = SoundTabTranscribe.IsChecked == true;
        SoundTranscribeTabContent.Visibility = transcribe ? Visibility.Visible : Visibility.Collapsed;
        SoundRestoreTabContent.Visibility = transcribe ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SoundLangBadge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        SwitchMode(AppMode.Sound);
        SoundTabTranscribe.IsChecked = true;
    }

    private void WatchSpokenLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSubtitleUi || !IsLoaded || WatchSpokenLangCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
        ApplySpokenLangChoice(tag);
    }

    private void SoundSpokenLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSubtitleUi || !IsLoaded || SoundSpokenLangCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
        ApplySpokenLangChoice(tag);
    }

    private void ApplySpokenLangChoice(string tag)
    {
        if (Enum.TryParse(tag, out LocalTranscriptionLanguage lang) && lang != _transcriptionLanguage)
        {
            _transcriptionLanguage = lang;
            SaveSubtitleLanguage(lang);
            SyncLanguageMenus();
            if (_ownedMediaPath is not null && (_autoSubtitles || _subsGenerated))
            {
                RegenerateSubtitles($"Language set to {new LocalTranscriptionOptions(lang).LanguageLabel}: updating subtitles…");
            }
        }
    }

    private async void WatchTranslateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        await ApplyTranslateToggleAsync(WatchTranslateToggle.IsChecked == true, sender, e);
    }

    private async void SoundTranslateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        await ApplyTranslateToggleAsync(SoundTranslateToggle.IsChecked == true, sender, e);
    }

    private async Task ApplyTranslateToggleAsync(bool wantTranslate, object sender, RoutedEventArgs e)
    {
        _translateToEnglish = wantTranslate;
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            WatchTranslateToggle.IsChecked = wantTranslate;
            SoundTranslateToggle.IsChecked = wantTranslate;
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
        SetFlag(TranslateToEnglishFlag, _translateToEnglish);
        UpdateSoundLangBadge();
        if (_translateToEnglish)
        {
            if (_transcriptionLanguage == LocalTranscriptionLanguage.English)
            {
                _transcriptionLanguage = LocalTranscriptionLanguage.Auto;
                SaveSubtitleLanguage(LocalTranscriptionLanguage.Auto);
                SyncLanguageMenus();
            }
            if (!_autoSubtitles)
            {
                _autoSubtitles = true;
                RefreshAutoSubtitlesButton();
                SetFlag(AutoSubtitlesFlag, true);
            }
            if (_ownedMediaPath is not null &&
                (_nativeTranscriptDoc ?? _transcriptDocument) is { Cues.Count: > 0 } &&
                string.Equals(_loadedTranscriptMediaPath, _ownedMediaPath, StringComparison.OrdinalIgnoreCase))
            {
                ActionStatusText.Text = "Translating subtitles to English locally…";
                await EnsureTranslationLoadedAsync(TranscriptViewMode.English);
                if (_translatedTranscriptDoc is not null)
                {
                    ActionStatusText.Text = "English subtitles ready";
                }
                return;
            }
            if (_ownedMediaPath is not null)
            {
                RegenerateSubtitles("Writing & translating subtitles to English locally…");
            }
            return;
        }

        if (_nativeTranscriptDoc is { SourcePath: { } nativePath } && File.Exists(nativePath))
        {
            SoundTranscriptOriginal_Click(sender, e);
            ActionStatusText.Text = "Switched back to original spoken language subtitles.";
            return;
        }
        if (_ownedMediaPath is not null && (_autoSubtitles || _subsGenerated))
        {
            RegenerateSubtitles("Switched back to original spoken language subtitles…");
        }
    }

    private static readonly string SubtitleEngineFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "subtitle-engine.txt");

    private static LocalTranscriptionEngine LoadSubtitleEngine()
    {
        try
        {
            if (File.Exists(SubtitleEngineFile) &&
                Enum.TryParse(File.ReadAllText(SubtitleEngineFile).Trim(), out LocalTranscriptionEngine saved) &&
                Enum.IsDefined(saved))
            {
                return saved;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return LocalTranscriptionEngine.FasterWhisperLargeV3;
    }

    private static void SaveSubtitleEngine(LocalTranscriptionEngine engine)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SubtitleEngineFile)!);
            DurableFile.WriteAllText(SubtitleEngineFile, engine.ToString());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private LocalTranscriptionEngine _subEngine = LoadSubtitleEngine();

    private static readonly string StemEngineFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "stem-engine.txt");

    internal static string NormalizeStemEngine(string? engine) => engine is "bandit_v2" or "bandit_dnr" or "bandit_roformer_unison" or "bs_roformer" or "sub_roformer" or "sc_former" or "mel_band_roformer" or "stem_fission_small" or "stem_fission_large"
        ? engine
        : "bandit_v2";

    internal static string LoadStemEngine(string? customPath = null)
    {
        string path = customPath ?? StemEngineFile;
        try
        {
            if (File.Exists(path))
            {
                return NormalizeStemEngine(File.ReadAllText(path).Trim());
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return "bandit_v2";
    }

    internal static void SaveStemEngine(string engine, string? customPath = null)
    {
        string normalized = NormalizeStemEngine(engine);
        string path = customPath ?? StemEngineFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            DurableFile.WriteAllText(path, normalized);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void SyncStemEngineCombos()
    {
        string targetTag = NormalizeStemEngine(EnhanceCopyService.StemEngine);
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            foreach (ComboBox? combo in new[] { WatchStemEngineCombo, SoundStemEngineCombo })
            {
                if (combo is null)
                {
                    continue;
                }
                foreach (ComboBoxItem item in combo.Items.OfType<ComboBoxItem>())
                {
                    if (string.Equals(item.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        break;
                    }
                }
            }
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
    }

    private void SyncSubEngineCombo()
    {
        string targetTag = _subEngine switch
        {
            LocalTranscriptionEngine.WhisperCppTurbo => "whisper_turbo",
            LocalTranscriptionEngine.ParakeetV3 => "parakeet_v3",
            LocalTranscriptionEngine.GeminiTranscribe1 => "gemini_transcribe_1",
            LocalTranscriptionEngine.Qwen3Asr => "qwen3_asr",
            _ => "fw_large_v3"
        };
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            foreach (ComboBox? combo in new[] { WatchSubEngineCombo, SoundSubEngineCombo })
            {
                if (combo is null)
                {
                    continue;
                }
                foreach (ComboBoxItem item in combo.Items.OfType<ComboBoxItem>())
                {
                    if (string.Equals(item.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        break;
                    }
                }
            }
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
        UpdateSoundLangBadge();
    }

    private void WatchSubEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSubtitleUi || !IsLoaded || WatchSubEngineCombo?.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
        ApplySubEngineChoice(tag);
    }

    private void SoundSubEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSubtitleUi || !IsLoaded || SoundSubEngineCombo?.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
        ApplySubEngineChoice(tag);
    }

    private void ApplySubEngineChoice(string tag)
    {
        LocalTranscriptionEngine picked = tag switch
        {
            "whisper_turbo" => LocalTranscriptionEngine.WhisperCppTurbo,
            "parakeet_v3" => LocalTranscriptionEngine.ParakeetV3,
            "gemini_transcribe_1" => LocalTranscriptionEngine.GeminiTranscribe1,
            "qwen3_asr" => LocalTranscriptionEngine.Qwen3Asr,
            _ => LocalTranscriptionEngine.FasterWhisperLargeV3
        };
        if (_subEngine == picked)
        {
            return;
        }

        _subEngine = picked;
        SaveSubtitleEngine(picked);
        SyncSubEngineCombo();
        bool verifiedMedia = _lastReport?.Status == ProbeStatus.Ready &&
            _ownedMediaPath is not null && File.Exists(_ownedMediaPath);
        RefreshTranscriptGenerationUi(verifiedMedia);

        if (picked == LocalTranscriptionEngine.GeminiTranscribe1)
        {
            if (!GeminiApiKeyStore.HasKey())
            {
                ShowToast("Add your Google AI Studio API key in Settings to use Gemini Transcribe 1.", null);
                return;
            }

            if (_ownedMediaPath is { } geminiMedia)
            {
                if (LockedTranscriptStore.TryGetState(geminiMedia) is { Exists: true, UseLocked: true })
                {
                    ActionStatusText.Text = "Subtitles are locked for this video — turn off 'Use locked' to re-run.";
                    ShowToast("Subtitles are locked for this video — turn off 'Use locked' first.", null);
                    return;
                }

                if (!ConfirmGeminiCloudCallIfNeeded(geminiMedia))
                {
                    ActionStatusText.Text = "Gemini Transcribe 1 selected — click Generate Subtitles when ready.";
                    ShowToast("Gemini selected (no cloud call made yet). Click Generate Subtitles when ready.", null);
                    return;
                }
            }
        }

        if (_ownedMediaPath is { } media)
        {
            if (LockedTranscriptStore.TryGetState(media) is { Exists: true, UseLocked: true })
            {
                ActionStatusText.Text = "Subtitles are locked for this video — turn off 'Use locked' to re-run.";
                ShowToast("Subtitles are locked for this video — turn off 'Use locked' first.", null);
                return;
            }
            if (!_autoSubtitles)
            {
                _autoSubtitles = true;
                SetFlag(AutoSubtitlesFlag, true);
                RefreshAutoSubtitlesButton();
            }
            string label = picked switch
            {
                LocalTranscriptionEngine.WhisperCppTurbo => "Whisper Turbo",
                LocalTranscriptionEngine.ParakeetV3 => "Parakeet v3",
                LocalTranscriptionEngine.GeminiTranscribe1 => "Gemini Transcribe 1",
                LocalTranscriptionEngine.Qwen3Asr => "Qwen3-ASR 1.7B",
                _ => "Whisper Large-v3"
            };
            RegenerateSubtitles($"Subtitle engine switched to {label}: updating subtitles…", allowOverrideExternal: true);
            if (picked == LocalTranscriptionEngine.GeminiTranscribe1)
            {
                ShowToast("Gemini Transcribe 1 started — subtitles will appear shortly.", null);
            }
        }
    }

    private string? _geminiConfirmedKey;

    private bool ConfirmGeminiCloudCallIfNeeded(string mediaPath)
    {
        if (_subEngine != LocalTranscriptionEngine.GeminiTranscribe1) return true;
        // Key confirmation by media + active transcription parameters so toggling language/music/quiet/Redo always re-confirms paid cloud usage.
        bool translateOn = WatchTranslateToggle?.IsChecked == true || _transcriptionLanguage == LocalTranscriptionLanguage.Translate;
        string runKey = $"{mediaPath}|{_transcriptionLanguage}|{_subsIgnoreMusic}|{_subsCatchQuiet}|{_soundCuesEnabled}|{translateOn}";
        if (string.Equals(_geminiConfirmedKey, runKey, StringComparison.OrdinalIgnoreCase))
        {
            // Consume once so clicking Redo on the same parameters still confirms before re-billing.
            _geminiConfirmedKey = null;
            return true;
        }
        double sec = Math.Max(0, (_engine?.Read()?.LengthMilliseconds ?? (long)TimelineSlider.Maximum) / 1000.0);
        string estCost = FormatGeminiEstimatedCost(sec);
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Gemini Transcribe 1 sends audio to Google Cloud.\n\nEstimated usage: {estCost} against your $40/mo Ultra API credit.\n\nRun cloud transcription on this file now?",
            "Confirm Cloud Transcription",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return false;
        }
        _geminiConfirmedKey = runKey;
        return true;
    }

    internal static string FormatGeminiEstimatedCost(double durationSeconds)
    {
        double mins = Math.Max(0.1, durationSeconds / 60.0);
        // Conservative estimate (~$0.002/min for Gemini audio tokens; floor at $0.01 display).
        double usd = Math.Max(0.01, Math.Round(mins * 0.002, 2));
        return $"~${usd:0.00} ({Math.Max(1, (int)Math.Ceiling(mins))} min)";
    }

    private void RefreshLockedSubtitlesUi()
    {
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            if (_ownedMediaPath is not { } media)
            {
                foreach (Button? btn in new[] { WatchLockSubsButton, SoundLockSubsButton })
                {
                    if (btn is not null) { btn.Content = "Save subtitles"; btn.IsEnabled = false; }
                }
                foreach (Grid? row in new[] { WatchUseLockedRow, SoundUseLockedRow })
                {
                    if (row is not null) { row.Visibility = Visibility.Collapsed; }
                }
                return;
            }

            LockedTranscriptState state = LockedTranscriptStore.TryGetState(media);
            bool hasActiveSubs = !string.IsNullOrWhiteSpace(_ownedSubtitlePath) && File.Exists(_ownedSubtitlePath);
            foreach (Button? btn in new[] { WatchLockSubsButton, SoundLockSubsButton })
            {
                if (btn is not null)
                {
                    btn.IsEnabled = state.Exists || hasActiveSubs;
                    btn.Content = state.Exists ? "Delete saved" : "Save subtitles";
                }
            }
            foreach (Grid? row in new[] { WatchUseLockedRow, SoundUseLockedRow })
            {
                if (row is not null) { row.Visibility = state.Exists ? Visibility.Visible : Visibility.Collapsed; }
            }
            foreach (CheckBox? toggle in new[] { WatchUseLockedToggle, SoundUseLockedToggle })
            {
                if (toggle is not null) { toggle.IsChecked = state.UseLocked; }
            }
            string labelText = state.Exists ? $"Use saved ({state.Label})" : "Use saved subtitles";
            foreach (TextBlock? lbl in new[] { WatchLockedLabelText, SoundLockedLabelText })
            {
                if (lbl is not null) { lbl.Text = labelText; }
            }
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
    }

    private void WatchLockSubsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }

        LockedTranscriptState existing = LockedTranscriptStore.TryGetState(media);
        if (existing.Exists)
        {
            LockedTranscriptStore.Unlock(media);
            RefreshLockedSubtitlesUi();
            ShowToast("Deleted saved subtitles for this video.", null);
            return;
        }

        string? activeSrt = _showingEnglishTranslation && _translatedTranscriptDoc is { SourcePath: { } eng } && File.Exists(eng)
            ? eng
            : (_ownedSubtitlePath is { } own && File.Exists(own) ? own : _transcriptDocument?.SourcePath);
        if (string.IsNullOrWhiteSpace(activeSrt) || !File.Exists(activeSrt))
        {
            ShowToast("Generate or load subtitles first before locking them.", null);
            return;
        }

        string engineLabel = _subEngine switch
        {
            LocalTranscriptionEngine.WhisperCppTurbo => "Whisper Turbo",
            LocalTranscriptionEngine.ParakeetV3 => "Parakeet v3",
            LocalTranscriptionEngine.GeminiTranscribe1 => "Gemini Transcribe 1",
            LocalTranscriptionEngine.Qwen3Asr => "Qwen3-ASR 1.7B",
            _ => "Whisper Large-v3"
        };
        if (_showingEnglishTranslation)
        {
            engineLabel += " · EN";
        }
        LockedTranscriptStore.Lock(media, activeSrt, engineLabel);
        RefreshLockedSubtitlesUi();
        ShowToast("Subtitles saved for this video! They'll load automatically next time.", null);
    }

    private void WatchUseLockedToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        ApplyUseLockedToggle(WatchUseLockedToggle.IsChecked == true);
    }

    private void SoundUseLockedToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        ApplyUseLockedToggle(SoundUseLockedToggle.IsChecked == true);
    }

    private void ApplyUseLockedToggle(bool useLocked)
    {
        if (_ownedMediaPath is not { } media)
        {
            return;
        }
        LockedTranscriptState state = LockedTranscriptStore.SetUseLocked(media, useLocked);
        RefreshLockedSubtitlesUi();
        if (!state.Exists)
        {
            return;
        }

        if (useLocked)
        {
            _ownedSubtitlePath = state.SrtPath;
            _subsGenerated = true;
            _engine?.ReloadSubtitle(state.SrtPath);
            LoadTranscriptDocument(state.SrtPath, media, announce: false);
            ActionStatusText.Text = "Using saved subtitles.";
        }
        else
        {
            _ownedSubtitlePath = null;
            _subsGenerated = false;
            RegenerateSubtitles("Saved subtitles paused — using active subtitle engine…");
        }
    }

    private void RefreshGeminiKeySettingsUi()
    {
        if (SettingsGeminiKeyStatusText is not null)
        {
            SettingsGeminiKeyStatusText.Text = GeminiApiKeyStore.GetMaskedStatus();
        }
        RefreshSamAudioUi();
    }

    private bool _samAudioLiveActive;
    private string? _samAudioLiveWavPath;
    private bool _samAudioSizeLoaded;

    private static string SamAudioSizePrefPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "sam-audio-size.txt");

    private string? GetActiveCleanedAudioPathForSubtitles(string mediaPath)
    {
        if (!string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (_metaDeReverbLiveActive && !string.IsNullOrWhiteSpace(_metaDeReverbLiveWavPath) && File.Exists(_metaDeReverbLiveWavPath))
        {
            return _metaDeReverbLiveWavPath;
        }
        if (_samAudioLiveActive && !string.IsNullOrWhiteSpace(_samAudioLiveWavPath) && File.Exists(_samAudioLiveWavPath))
        {
            return _samAudioLiveWavPath;
        }
        if (_liveVoiceRescueOn && !string.IsNullOrWhiteSpace(_liveVoiceRescueWavPath) && File.Exists(_liveVoiceRescueWavPath))
        {
            return _liveVoiceRescueWavPath;
        }
        return null;
    }

    private void RefreshSamAudioUi()
    {
        if (!_samAudioSizeLoaded && SettingsSamAudioSizeCombo is not null)
        {
            _samAudioSizeLoaded = true;
            try
            {
                if (File.Exists(SamAudioSizePrefPath))
                {
                    string savedSize = File.ReadAllText(SamAudioSizePrefPath).Trim().ToLowerInvariant();
                    for (int i = 0; i < SettingsSamAudioSizeCombo.Items.Count; i++)
                    {
                        if (SettingsSamAudioSizeCombo.Items[i] is System.Windows.Controls.ComboBoxItem item &&
                            string.Equals(item.Tag as string, savedSize, StringComparison.OrdinalIgnoreCase))
                        {
                            SettingsSamAudioSizeCombo.SelectedIndex = i;
                            break;
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        bool hasToken = HuggingFaceTokenStore.HasToken();
        if (SettingsHfTokenStatusText is not null)
        {
            SettingsHfTokenStatusText.Text = HuggingFaceTokenStore.GetMaskedStatus();
        }
        Visibility setupVis = hasToken ? Visibility.Collapsed : Visibility.Visible;
        if (WatchSamAudioSetupBanner is not null) WatchSamAudioSetupBanner.Visibility = setupVis;
        if (SoundSamAudioSetupBanner is not null) SoundSamAudioSetupBanner.Visibility = setupVis;
    }

    private void SettingsSamAudioSizeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_samAudioSizeLoaded) return;
        string size = SelectedSamAudioSize();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SamAudioSizePrefPath)!);
            DurableFile.WriteAllText(SamAudioSizePrefPath, size);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string SelectedSamAudioSize()
    {
        if (!_samAudioSizeLoaded)
        {
            RefreshSamAudioUi();
        }
        return (SettingsSamAudioSizeCombo?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string ?? "base";
    }

    private void SamAudioPresetChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string preset }) return;
        if (WatchSamAudioPromptBox is not null) WatchSamAudioPromptBox.Text = preset;
        if (SoundSamAudioPromptBox is not null) SoundSamAudioPromptBox.Text = preset;
    }

    private void SamAudioSetup_Click(object sender, RoutedEventArgs e)
    {
        SettingsRailButton_Click(sender, e);
        SettingsHfTokenBox?.Focus();
    }

    private void SettingsSaveHfToken_Click(object sender, RoutedEventArgs e)
    {
        string entered = SettingsHfTokenBox?.Password?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(entered))
        {
            ShowToast("Paste a Hugging Face Read token first.", null);
            return;
        }
        HuggingFaceTokenStore.Save(entered);
        if (SettingsHfTokenBox is not null) SettingsHfTokenBox.Password = string.Empty;
        RefreshSamAudioUi();
        SettingsStatusText.Text = "Saved Hugging Face token (encrypted locally with Windows DPAPI). Meta SAM-Audio is ready.";
        ShowToast("Hugging Face token saved — Meta SAM-Audio is ready to use!", null);
    }

    private void SettingsClearHfToken_Click(object sender, RoutedEventArgs e)
    {
        HuggingFaceTokenStore.Clear();
        if (SettingsHfTokenBox is not null) SettingsHfTokenBox.Password = string.Empty;
        RefreshSamAudioUi();
        SettingsStatusText.Text = "Cleared saved Hugging Face token.";
    }

    private void SettingsOpenMetaSamAudio_Click(object sender, RoutedEventArgs e)
    {
        string size = SelectedSamAudioSize();
        OpenUrlSafe($"https://huggingface.co/facebook/sam-audio-{size}");
    }

    private void SettingsOpenHfTokens_Click(object sender, RoutedEventArgs e) =>
        OpenUrlSafe("https://huggingface.co/settings/tokens");

    private void OpenUrlSafe(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open browser: {ex.Message}", null);
        }
    }

    private CancellationTokenSource? _samAudioCts;

    private async void SamAudioApplyLive_Click(object sender, RoutedEventArgs e) =>
        await RunSamAudioFromUiAsync(liveAttach: true);

    private async void SamAudioSaveCopy_Click(object sender, RoutedEventArgs e) =>
        await RunSamAudioFromUiAsync(liveAttach: false);

    private async Task RunSamAudioFromUiAsync(bool liveAttach)
    {
        if (_samAudioCts is not null)
        {
            _samAudioCts.Cancel();
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("Meta SAM-Audio", out string? busyReason))
        {
            ShowToast(busyReason!, null);
            return;
        }

        bool soundMode = _activeMode == AppMode.Sound;
        string prompt = (soundMode ? SoundSamAudioPromptBox?.Text : WatchSamAudioPromptBox?.Text)?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(prompt))
        {
            EndGpuWorkflow("Meta SAM-Audio");
            ShowToast("Type a sound to erase or isolate (for example: rapping, singing, sirens).", null);
            return;
        }
        if (WatchSamAudioPromptBox is not null) WatchSamAudioPromptBox.Text = prompt;
        if (SoundSamAudioPromptBox is not null) SoundSamAudioPromptBox.Text = prompt;

        System.Windows.Controls.ComboBox? modeCombo = soundMode ? SoundSamAudioModeCombo : WatchSamAudioModeCombo;
        bool isolate = string.Equals((modeCombo?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string, "isolate", StringComparison.Ordinal);
        string size = SelectedSamAudioSize();
        // Apply Live always processes the full track so live playback & subtitle harmony stay aligned to 0:00.
        (double startSec, double durSec) = liveAttach ? (0.0, 0.0) : ResolveScopeRange(_audioEnhanceScope);

        void SetSamAudioStatus(string text)
        {
            if (WatchSamAudioStatusText is not null)
            {
                WatchSamAudioStatusText.Visibility = Visibility.Visible;
                WatchSamAudioStatusText.Text = text;
            }
            if (SoundSamAudioStatusText is not null)
            {
                SoundSamAudioStatusText.Visibility = Visibility.Visible;
                SoundSamAudioStatusText.Text = text;
            }
            ActionStatusText.Text = text;
        }

        using CancellationTokenSource cts = new();
        _samAudioCts = cts;
        if (WatchSamAudioLiveBtn is not null) WatchSamAudioLiveBtn.Content = liveAttach ? "Cancel" : "Apply Live";
        if (WatchSamAudioSaveBtn is not null) WatchSamAudioSaveBtn.Content = !liveAttach ? "Cancel" : "Save Copy";
        if (SoundSamAudioLiveBtn is not null) SoundSamAudioLiveBtn.Content = liveAttach ? "Cancel" : "Apply Live";
        if (SoundSamAudioSaveBtn is not null) SoundSamAudioSaveBtn.Content = !liveAttach ? "Cancel" : "Save Copy";
        SetSamAudioStatus($"Starting Meta SAM-Audio ({(isolate ? "isolate" : "erase")} \"{prompt}\")…");

        try
        {
            string outPath = await EnhanceCopyService.RunSamAudioAsync(
                media, prompt, isolate, size, startSec, durSec, liveAttach,
                msg => Dispatcher.BeginInvoke(() => SetSamAudioStatus(msg)),
                cts.Token);

            if (liveAttach && _engine is not null && string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                string title = $"SAM-Audio ({(isolate ? "Only" : "No")} {prompt})";
                _engine.AddAudioTrack(outPath, title);
                (IReadOnlyList<TrackInfo> tracks, _) = _engine.ReadAudioTracks();
                TrackInfo? added = tracks.LastOrDefault(t => t.Name.Contains(title, StringComparison.Ordinal));
                if (added is not null)
                {
                    _engine.SetAudioTrack(added.Id);
                    _samAudioLiveActive = true;
                    _samAudioLiveWavPath = outPath;
                    _lastSamAudioPrompt = prompt;
                    UpdateActiveAudioChainPill();
                    // Keep other live audio toggles honest so they never lie about which track is active.
                    if (!_stemMusicOn || !_stemVoiceOn)
                    {
                        _stemMusicOn = true;
                        _stemVoiceOn = true;
                        RefreshStemUi();
                    }
                    if (_liveVoiceRescueOn)
                    {
                        _liveVoiceRescueOn = false;
                        _liveVoiceRescueWavPath = null;
                        SyncLiveVoiceRescueUi();
                    }
                }
                string okMsg = $"Live SAM-Audio active: {(isolate ? "only" : "erased")} \"{prompt}\". Switch tracks anytime.";
                SetSamAudioStatus(okMsg);
                ShowToast(okMsg, null);
                if (_samAudioLiveActive && (_autoSubtitles || _subsGenerated))
                {
                    RegenerateSubtitles($"SAM-Audio live active: refreshing subtitles from cleaned audio…");
                }
            }
            else
            {
                RememberCopy(outPath, $"SAM-Audio ({(isolate ? "Only" : "No")} {prompt})");
                string okMsg = $"Saved: {Path.GetFileName(outPath)} (original untouched).";
                SetSamAudioStatus(okMsg);
                ShowToast(okMsg, outPath);
            }
        }
        catch (OperationCanceledException)
        {
            SetSamAudioStatus("SAM-Audio cancelled.");
        }
        catch (Exception ex)
        {
            SetSamAudioStatus(ex.Message);
            ShowToast(ex.Message, null);
            if (ex.Message.Contains("Hugging Face", StringComparison.OrdinalIgnoreCase))
            {
                RefreshSamAudioUi();
            }
        }
        finally
        {
            _samAudioCts = null;
            EndGpuWorkflow("Meta SAM-Audio");
            if (WatchSamAudioLiveBtn is not null) WatchSamAudioLiveBtn.Content = "Apply Live";
            if (WatchSamAudioSaveBtn is not null) WatchSamAudioSaveBtn.Content = "Save Copy";
            if (SoundSamAudioLiveBtn is not null) SoundSamAudioLiveBtn.Content = "Apply Live";
            if (SoundSamAudioSaveBtn is not null) SoundSamAudioSaveBtn.Content = "Save Copy";
        }
    }

    private void SettingsSaveGeminiKey_Click(object sender, RoutedEventArgs e)
    {
        string entered = SettingsGeminiKeyBox?.Password?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(entered))
        {
            ShowToast("Paste a Google AI Studio API key first.", null);
            return;
        }
        GeminiApiKeyStore.Save(entered);
        if (SettingsGeminiKeyBox is not null)
        {
            SettingsGeminiKeyBox.Password = string.Empty;
        }
        RefreshGeminiKeySettingsUi();
        SettingsStatusText.Text = "Saved Google AI Studio API key (encrypted locally with Windows DPAPI).";
        ShowToast("Gemini API key saved securely.", null);
    }

    private void SettingsClearGeminiKey_Click(object sender, RoutedEventArgs e)
    {
        GeminiApiKeyStore.Clear();
        if (SettingsGeminiKeyBox is not null)
        {
            SettingsGeminiKeyBox.Password = string.Empty;
        }
        RefreshGeminiKeySettingsUi();
        SettingsStatusText.Text = "Cleared saved Google AI Studio API key.";
    }

    private void SettingsOpenAiStudio_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://aistudio.google.com/apikey")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open browser: {ex.Message}", null);
        }
    }

    private bool _syncingCloudGpuUi;

    private void SyncCloudGpuUi()
    {
        CloudGpuSettings settings = CloudGpuSettingsStore.Load();
        bool prev = _syncingCloudGpuUi;
        _syncingCloudGpuUi = true;
        try
        {
            if (WatchCloudGpuToggle is not null)
            {
                WatchCloudGpuToggle.IsChecked = settings.Enabled;
            }

            if (PictureCloudGpuToggle is not null)
            {
                PictureCloudGpuToggle.IsChecked = settings.Enabled;
            }

            if (SettingsCloudGpuEnabledToggle is not null)
            {
                SettingsCloudGpuEnabledToggle.IsChecked = settings.Enabled;
            }

            if (SettingsCloudGpuNotebookUrlBox is not null)
            {
                SettingsCloudGpuNotebookUrlBox.Text = settings.NotebookUrl;
            }

            if (EnhStatus is not null && _enhCancellation is null)
            {
                EnhStatus.Text = settings.Enabled
                    ? "Cloud GPU enabled for heavy video jobs."
                    : "One GPU job at a time.";
            }
        }
        finally
        {
            _syncingCloudGpuUi = prev;
        }
    }

    private void RefreshCloudGpuSettingsUi()
    {
        SyncCloudGpuUi();
        CloudGpuSettings settings = CloudGpuSettingsStore.Load();
        _ = Task.Run(async () =>
        {
            CloudGpuHealth health = await CloudGpuService.InspectAsync(settings).ConfigureAwait(false);
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (SettingsCloudGpuStatusText is not null)
                {
                    SettingsCloudGpuStatusText.Text = health.Summary;
                }
            });
        });
    }

    private void ApplyCloudGpuEnabled(bool enabled)
    {
        CloudGpuSettings current = CloudGpuSettingsStore.Load();
        if (enabled)
        {
            string? rclone = CloudGpuService.FindRcloneExe();
            if (rclone is null || string.IsNullOrWhiteSpace(current.NotebookUrl))
            {
                string why = rclone is null
                    ? "Cloud GPU needs rclone.exe installed first — staying in fast local GPU mode."
                    : "Paste your Colab notebook URL first — staying in fast local GPU mode.";
                CloudGpuSettingsStore.Save(current with { Enabled = false });
                SyncCloudGpuUi();
                if (SettingsStatusText is not null) SettingsStatusText.Text = why;
                if (ActionStatusText is not null) ActionStatusText.Text = why;
                return;
            }
        }
        CloudGpuSettingsStore.Save(current with { Enabled = enabled });
        SyncCloudGpuUi();
        if (SettingsStatusText is not null)
        {
            SettingsStatusText.Text = enabled
                ? "Cloud GPU offload enabled for DarkIR, ProPainter, Bigger & sharper, and Smoother motion."
                : "Cloud GPU offload disabled — all jobs run 100% locally.";
        }
        if (ActionStatusText is not null)
        {
            ActionStatusText.Text = enabled
                ? "Cloud GPU (Colab via rclone) enabled"
                : "Local GPU mode active";
        }
    }

    private void WatchCloudGpuToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingCloudGpuUi || WatchCloudGpuToggle is null)
        {
            return;
        }

        ApplyCloudGpuEnabled(WatchCloudGpuToggle.IsChecked == true);
    }

    private void SettingsCloudGpuEnabledToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingCloudGpuUi || SettingsCloudGpuEnabledToggle is null)
        {
            return;
        }

        ApplyCloudGpuEnabled(SettingsCloudGpuEnabledToggle.IsChecked == true);
    }

    private void SettingsCloudGpuNotebookUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncingCloudGpuUi || SettingsCloudGpuNotebookUrlBox is null) return;
        string url = SettingsCloudGpuNotebookUrlBox.Text?.Trim() ?? string.Empty;
        CloudGpuSettings current = CloudGpuSettingsStore.Load();
        if (!string.Equals(current.NotebookUrl, url, StringComparison.Ordinal))
        {
            CloudGpuSettingsStore.Save(current with { NotebookUrl = url });
            if (SettingsStatusText is not null)
            {
                SettingsStatusText.Text = string.IsNullOrWhiteSpace(url)
                    ? "Cleared Colab worker URL."
                    : "Saved Colab worker notebook URL.";
            }
        }
    }

    private async void SettingsTestCloudGpu_Click(object sender, RoutedEventArgs e)
    {
        string url = SettingsCloudGpuNotebookUrlBox?.Text?.Trim() ?? string.Empty;
        CloudGpuSettings updated = CloudGpuSettingsStore.Load() with { NotebookUrl = url };
        CloudGpuSettingsStore.Save(updated);
        SyncCloudGpuUi();

        if (SettingsCloudGpuStatusText is not null)
        {
            SettingsCloudGpuStatusText.Text = "Testing rclone and ensuring LowbeamCloud folders…";
        }

        try
        {
            CloudGpuHealth health = await Task.Run(() => CloudGpuService.InspectAsync(updated));
            if (health.Ready)
            {
                string? discoveredUrl = await Task.Run(() => CloudGpuService.EnsureRemoteFoldersAsync(updated));
                if (string.IsNullOrWhiteSpace(updated.NotebookUrl) && !string.IsNullOrWhiteSpace(discoveredUrl))
                {
                    updated = updated with { NotebookUrl = discoveredUrl };
                    CloudGpuSettingsStore.Save(updated);
                    SyncCloudGpuUi();
                }
                if (SettingsCloudGpuStatusText is not null)
                {
                    SettingsCloudGpuStatusText.Text = health.Summary;
                }
                SettingsStatusText.Text = "Verified rclone Google Drive remote and LowbeamCloud folders.";
                ShowToast("Cloud GPU rclone remote verified.", null);
            }
            else
            {
                if (SettingsCloudGpuStatusText is not null)
                {
                    SettingsCloudGpuStatusText.Text = health.Summary;
                }
                SettingsStatusText.Text = health.Summary;
                ShowToast(health.Summary, null);
            }
        }
        catch (Exception ex)
        {
            if (SettingsCloudGpuStatusText is not null)
            {
                SettingsCloudGpuStatusText.Text = ex.Message;
            }
            SettingsStatusText.Text = $"Cloud GPU test failed: {ex.Message}";
        }
    }

    private void SettingsOpenColabWorker_Click(object sender, RoutedEventArgs e)
    {
        string raw = SettingsCloudGpuNotebookUrlBox?.Text?.Trim() ?? CloudGpuSettingsStore.Load().NotebookUrl;
        string targetUrl = Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : "https://colab.research.google.com/";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(targetUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open Colab: {ex.Message}", null);
        }
    }

    private void SettingsOpenCloudNotebookFolder_Click(object sender, RoutedEventArgs e)
    {
        string colabDir = Path.Combine(LowbeamPaths.RepoRoot, "colab");
        if (!Directory.Exists(colabDir))
        {
            colabDir = LowbeamPaths.RepoRoot;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{colabDir}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open folder: {ex.Message}", null);
        }
    }

    private void WatchSoundCuesToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        ApplySoundCuesToggle(WatchSoundCuesToggle.IsChecked == true);
    }

    private void SoundSoundCuesToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSubtitleUi)
        {
            return;
        }
        ApplySoundCuesToggle(SoundSoundCuesToggle.IsChecked == true);
    }

    private void ApplySoundCuesToggle(bool on)
    {
        _soundCuesEnabled = on;
        bool prev = _syncingSubtitleUi;
        _syncingSubtitleUi = true;
        try
        {
            WatchSoundCuesToggle.IsChecked = on;
            SoundSoundCuesToggle.IsChecked = on;
        }
        finally
        {
            _syncingSubtitleUi = prev;
        }
        SetFlag(SoundCuesOffFlag, !_soundCuesEnabled);
        if (_ownedMediaPath is not null && (_autoSubtitles || _subsGenerated))
        {
            RegenerateSubtitles(_soundCuesEnabled
                ? "Sound cues [Music, Footsteps] enabled: updating subtitles…"
                : "Sound cues turned off: updating subtitles…");
        }
    }

    private async void WatchRemoveMusicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_stemsBusy)
        {
            WatchRemoveMusicToggle.IsChecked = true;
            ActionStatusText.Text = "Still splitting voice and music — please wait a moment.";
            return;
        }
        await ToggleStemAsync(voice: false);
        WatchRemoveMusicToggle.IsChecked = !_stemMusicOn;
    }

    private bool _liveNoiseReduction;

    private void WatchRemoveNoiseToggle_Click(object sender, RoutedEventArgs e)
    {
        _liveNoiseReduction = WatchRemoveNoiseToggle.IsChecked == true;
        if (_engine is not null)
        {
            _engine.NoiseReduction = _liveNoiseReduction;
        }
        RefreshSoundModeButtons();
        ActionStatusText.Text = _liveNoiseReduction
            ? "Live hiss filter ON (instant, 0% GPU)."
            : "Live hiss filter OFF.";
    }

    private void LiveUpscaler_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || sender is not System.Windows.Controls.Button { Tag: string mode })
        {
            return;
        }
        string? status = _engine.SetUpscaleMode(mode);
        // Sync RTX toggle UI & highlight the active live upscaler button so UI never desyncs.
        _rtxOn = string.Equals(mode, "rtx", StringComparison.OrdinalIgnoreCase);
        if (!_rtxOn)
        {
            if (PicRtxButton is not null)
            {
                PicRtxButton.Content = "Live RTX upscale: off";
                PicRtxButton.Foreground = (System.Windows.Media.Brush)FindResource("TextBrush");
            }
            if (CutRtxQuickBtn is not null)
            {
                CutRtxQuickBtn.Content = "Live RTX upscale: off";
                CutRtxQuickBtn.Foreground = (System.Windows.Media.Brush)FindResource("TextBrush");
            }
        }
        System.Windows.Media.Brush gold = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xBF, 0x58));
        System.Windows.Media.Brush normal = (System.Windows.Media.Brush)FindResource("TextBrush");
        foreach (System.Windows.Controls.Button? b in new[] { LiveUpscaleOffBtn, LiveUpscaleCrispBtn, LiveUpscaleCinemaBtn, LiveUpscaleArtCnnBtn })
        {
            if (b is not null)
            {
                b.Foreground = string.Equals(b.Tag as string, mode, StringComparison.OrdinalIgnoreCase) ? gold : normal;
            }
        }
        ActionStatusText.Text = status ?? mode switch
        {
            "crisp" => "Live upscaler: Crisp Live ON (0 MB extra GPU memory)",
            "cinema" => "Live upscaler: Cinema Live (KrigBilateral + SSimSuperRes) ON",
            "artcnn" => "Live upscaler: ArtCNN ON",
            _ => "Live upscaler: Off"
        };
    }

    private void FrameZoomBoxToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = FrameZoomBoxToggle.IsChecked == true;
        if (show && _embedded && _activeMode == AppMode.Watch && !AnyScreenOpen)
        {
            EnsureZoomBoxOverlay();
            _zoomBoxOverlay?.Show(_zTargetZoom > 1.001 ? _zTargetZoom : 2.0, _zTargetCx, _zTargetCy);
            if (_zTargetZoom <= 1.001)
            {
                ZoomTo(2.0, 0.5, 0.5, glide: false);
            }
        }
        else
        {
            _zoomBoxOverlay?.Hide();
        }
    }
}
