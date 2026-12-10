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

    private void InitModeShell()
    {
        WatchAutoSubsToggle.IsChecked = _autoSubtitles;
        WatchTranslateToggle.IsChecked = _translateToEnglish;
        WatchSoundCuesToggle.IsChecked = _soundCuesEnabled;
        WatchIgnoreMusicToggle.IsChecked = _subsIgnoreMusic;
        WatchCatchQuietToggle.IsChecked = _subsCatchQuiet;
        WatchRemoveMusicToggle.IsChecked = !_stemMusicOn;
        SyncSpokenLangCombo();
        SetDrawerOpen(_inspectorOpen);
        SyncToggleInspectorPill();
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
        if (WatchSpokenLangCombo is null)
        {
            return;
        }
        string targetTag = _transcriptionLanguage == LocalTranscriptionLanguage.Translate
            ? "Auto"
            : _transcriptionLanguage.ToString();
        foreach (ComboBoxItem item in WatchSpokenLangCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
            {
                WatchSpokenLangCombo.SelectedItem = item;
                break;
            }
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
        WatchQuickActionsPanel.Visibility = mode == AppMode.Watch ? Visibility.Visible : Visibility.Collapsed;

        PicturesStage.Visibility = mode == AppMode.Pictures ? Visibility.Visible : Visibility.Collapsed;
        SoundStage.Visibility = mode == AppMode.Sound ? Visibility.Visible : Visibility.Collapsed;

        if (!_fullscreen && !_focusMode)
        {
            TransportRow.Height = mode == AppMode.Pictures ? new GridLength(0) : new GridLength(96);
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
        bool want = WatchAutoSubsToggle.IsChecked == true;
        if (want != _autoSubtitles)
        {
            AutoSubtitlesButton_Click(AutoSubtitlesButton, new RoutedEventArgs());
        }
    }

    private void WatchSpokenLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || WatchSpokenLangCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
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
        _translateToEnglish = WatchTranslateToggle.IsChecked == true;
        SetFlag(TranslateToEnglishFlag, _translateToEnglish);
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
                WatchAutoSubsToggle.IsChecked = true;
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

    private LocalTranscriptionEngine _subEngine = LocalTranscriptionEngine.FasterWhisperLargeV3;

    private void WatchSubEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WatchSubEngineCombo?.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        LocalTranscriptionEngine picked = tag switch
        {
            "whisper_turbo" => LocalTranscriptionEngine.WhisperCppTurbo,
            "parakeet_v3" => LocalTranscriptionEngine.ParakeetV3,
            _ => LocalTranscriptionEngine.FasterWhisperLargeV3
        };
        if (_subEngine == picked)
        {
            return;
        }

        _subEngine = picked;
        if (_ownedMediaPath is not null && (_autoSubtitles || _subsGenerated))
        {
            string label = picked switch
            {
                LocalTranscriptionEngine.WhisperCppTurbo => "Whisper Turbo",
                LocalTranscriptionEngine.ParakeetV3 => "Parakeet v3",
                _ => "Whisper Large-v3"
            };
            RegenerateSubtitles($"Subtitle engine switched to {label}: updating subtitles…");
        }
    }

    private void WatchSoundCuesToggle_Click(object sender, RoutedEventArgs e)
    {
        _soundCuesEnabled = WatchSoundCuesToggle.IsChecked == true;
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
            ? "Live background noise reduction ON."
            : "Live background noise reduction OFF.";
        if (_liveNoiseReduction && _ownedMediaPath is not null && (_autoSubtitles || _subsGenerated))
        {
            RegenerateSubtitles("Noise reduction ON: refreshing subtitles with cleaner voices…");
        }
    }

    private void LiveUpscaler_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || sender is not Button { Tag: string mode })
        {
            return;
        }
        string? status = _engine.SetUpscaleMode(mode);
        ActionStatusText.Text = status ?? $"Live upscaler: {mode}";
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
