using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lowbeam.App;

public partial class MainWindow
{
    private enum TranscriptViewMode { Original, English, Both }

    private sealed class SoundCueRow(
        long startMilliseconds,
        long endMilliseconds,
        string timeText,
        string speakerBadge,
        string text,
        string secondaryText) : INotifyPropertyChanged
    {
        private bool _isCurrent;

        public long StartMilliseconds { get; } = startMilliseconds;
        public long EndMilliseconds { get; } = endMilliseconds;
        public string TimeText { get; } = timeText;
        public string SpeakerBadge { get; } = speakerBadge;
        public string Text { get; } = text;
        public string SecondaryText { get; } = secondaryText;

        public bool IsCurrent
        {
            get => _isCurrent;
            set
            {
                if (_isCurrent != value)
                {
                    _isCurrent = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private int _activeSoundCueIndex = -1;

    private readonly ObservableCollection<SoundCueRow> _soundCueRows = [];
    private readonly ObservableCollection<SoundCueRow> _watchTextRows = [];
    private readonly Dictionary<string, IReadOnlyList<SpeakerSegment>> _speakerSegmentsByMedia = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<SilenceSpan>> _silencesByMedia = new(StringComparer.OrdinalIgnoreCase);
    private string? _waveformLoadedForPath;
    private string? _translatedSrtCacheText;
    private string? _translatedSrtCacheMedia;
    private TimedTextDocument? _nativeTranscriptDoc;
    private TimedTextDocument? _translatedTranscriptDoc;
    private TranscriptViewMode _transcriptViewMode = TranscriptViewMode.Original;
    private bool _showingEnglishTranslation;
    private bool _soundWaveformHooked;
    private bool _speakerLabelsEnabled;
    private bool _skipSilenceEnabled;
    private CancellationTokenSource? _diarizationCts;
    private DateTime _lastSilenceSkipUtc = DateTime.MinValue;

    private async Task LoadSoundStageForMediaAsync(string mediaPath)
    {
        if (!File.Exists(mediaPath))
        {
            return;
        }

        if (!_soundWaveformHooked)
        {
            _soundWaveformHooked = true;
            SoundWaveform.SeekRequested += frac =>
            {
                long max = (long)Math.Max(0, TimelineSlider.Maximum);
                if (max <= 0)
                {
                    return;
                }
                long targetMs = Math.Clamp((long)Math.Round(frac * max), 0, max);
                _syncingControls = true;
                try
                {
                    TimelineSlider.Value = targetMs;
                }
                finally
                {
                    _syncingControls = false;
                }
                CurrentTimeText.Text = FormatTime(targetMs);
                PositionText.Text = $"{FormatTime(targetMs)} / {FormatTime(max)}";
                long now = Environment.TickCount64;
                if (now - _lastScrubSeekTickMs >= 40)
                {
                    _lastScrubSeekTickMs = now;
                    _engine?.SeekFast(targetMs);
                }
            };
            SoundWaveform.SeekCommitted += frac =>
            {
                long max = (long)Math.Max(0, TimelineSlider.Maximum);
                if (max <= 0)
                {
                    return;
                }
                long targetMs = Math.Clamp((long)Math.Round(frac * max), 0, max);
                _pendingSeekTargetMs = targetMs;
                _seekIssuedAtMs = Environment.TickCount64;
                _seekRestartGenAtCommit = _engine?.PlaybackRestartGeneration ?? 0;
                _seekGraceUntilMs = _seekIssuedAtMs + 1500;
                _engine?.Seek(targetMs);
                CurrentTimeText.Text = FormatTime(targetMs);
                PositionText.Text = $"{FormatTime(targetMs)} / {FormatTime(max)}";
            };
            SoundWaveform.RangeSelected += (startFrac, endFrac) =>
            {
                long max = (long)Math.Max(0, TimelineSlider.Maximum);
                if (max <= 500) return;
                long sMs = Math.Clamp((long)Math.Round(startFrac * max), 0, max);
                long eMs = Math.Clamp((long)Math.Round(endFrac * max), 0, max);
                if (eMs - sMs < 300) return;
                _clipMedia = _ownedMediaPath;
                _clipIn = sMs;
                _clipOut = eMs;
                _audioEnhanceScope = EnhanceScopeMode.MarkedRange;
                _videoEnhanceScope = EnhanceScopeMode.MarkedRange;
                SoundWaveform.SetSelectionRange(startFrac, endFrac);
                SyncEnhanceRangeUi();
                ActionStatusText.Text = $"Selected audio range: {ClipTime(sMs)} → {ClipTime(eMs)}";
            };
            SoundWaveform.WaveformRightClicked += _ => ShowWaveformContextMenu();
        }

        SoundHeaderTitleText.Text = Path.GetFileName(mediaPath);
        UpdateSoundLangBadge();
        RefreshSoundModeButtons();
        RefreshSoundTranscriptList();

        if (!string.Equals(_waveformLoadedForPath, mediaPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(_translatedSrtCacheMedia, mediaPath, StringComparison.OrdinalIgnoreCase))
            {
                _translatedSrtCacheText = null;
                _translatedSrtCacheMedia = null;
                _showingEnglishTranslation = false;
            }
            _speakerLabelsEnabled = _speakerSegmentsByMedia.ContainsKey(mediaPath);
            SoundSpeakerLabelsToggle.IsChecked = _speakerLabelsEnabled;
            SoundSummaryCard.Visibility = Visibility.Collapsed;
            SoundWaveform.SetPeaks([]);

            _soundWaveformCts?.Cancel();
            CancellationTokenSource waveCts = new();
            _soundWaveformCts = waveCts;
            try
            {
                WaveformData wave = await WaveformService.ExtractWaveformDataAsync(mediaPath, 220, waveCts.Token);
                if (!waveCts.IsCancellationRequested &&
                    string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
                {
                    _waveformLoadedForPath = mediaPath;
                    SoundWaveform.SetWaveformData(wave);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(_soundWaveformCts, waveCts))
                {
                    _soundWaveformCts = null;
                }
                waveCts.Dispose();
            }
            if (_skipSilenceEnabled && !_silencesByMedia.ContainsKey(mediaPath))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
                        if (ffmpeg.Ready)
                        {
                            (IReadOnlyList<SilenceSpan> spans, _) = await SilenceDetectionService.DetectSilencesAsync(mediaPath, ffmpeg.FfmpegPath);
                            await Dispatcher.InvokeAsync(() =>
                            {
                                _silencesByMedia[mediaPath] = spans;
                            });
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }
    }

    private void UpdateSoundLangBadge()
    {
        string engineName = _subEngine switch
        {
            LocalTranscriptionEngine.WhisperCppTurbo => "Whisper Turbo",
            LocalTranscriptionEngine.ParakeetV3 => "Parakeet v3",
            LocalTranscriptionEngine.GeminiTranscribe1 => "Gemini Transcribe 1",
            LocalTranscriptionEngine.Qwen3Asr => "Qwen3-ASR 1.7B",
            _ => "Whisper Large-v3"
        };
        string baseLang = new LocalTranscriptionOptions(_transcriptionLanguage).LanguageLabel;
        string langPart = _showingEnglishTranslation || _translateToEnglish
            ? $"{baseLang} → English"
            : baseLang;
        string badge = $"{engineName} · {langPart}";
        SoundLangBadgeText.Text = badge;
        if (WatchTextEngineBadgeText is not null)
        {
            WatchTextEngineBadgeText.Text = badge;
        }
    }

    private void SetSoundTranscriptionProgress(bool active, string? detail = null, double? fraction = null)
    {
        bool hasPct = active && fraction is > 0.05 and < 1.0;
        double pctValue = hasPct ? Math.Clamp(fraction!.Value * 100.0, 0, 100) : 0;
        if (SoundTranscribeProgressBar is not null)
        {
            SoundTranscribeProgressBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        if (SoundTranscribeProgressFill is not null)
        {
            SoundTranscribeProgressFill.IsIndeterminate = !hasPct;
            if (hasPct) SoundTranscribeProgressFill.Value = pctValue;
        }
        if (SoundTranscribeProgressText is not null && !string.IsNullOrWhiteSpace(detail))
        {
            SoundTranscribeProgressText.Text = detail;
        }
        if (SoundTranscribeNowBtn is not null)
        {
            SoundTranscribeNowBtn.Content = active ? "Cancel" : "Transcribe Audio";
        }
        if (WatchTranscribeProgressPanel is not null)
        {
            WatchTranscribeProgressPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        if (WatchTranscribeProgressBar is not null)
        {
            WatchTranscribeProgressBar.IsIndeterminate = !hasPct;
            if (hasPct) WatchTranscribeProgressBar.Value = pctValue;
        }
        if (WatchTranscribeProgressText is not null && !string.IsNullOrWhiteSpace(detail))
        {
            WatchTranscribeProgressText.Text = detail;
        }
        if (WatchTranscribeNowBtn is not null)
        {
            WatchTranscribeNowBtn.IsEnabled = !active;
            WatchTranscribeNowBtn.Content = active ? "Transcribing…" : "Generate Subtitles Now";
        }
    }

    private void WatchTranscribeCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        _autoTranscriptCancellation?.Cancel();
        SetSoundTranscriptionProgress(false);
        ActionStatusText.Text = "Subtitle generation cancelled";
    }

    private void RefreshSoundModeButtons()
    {
        SoundModeVoicesBtn.Content = _stemVoiceOn ? "Voices: ON" : "Voices: OFF";
        SoundModeMusicBtn.Content = _stemMusicOn ? "Music: ON" : "Music: OFF";
        SoundModeNoiseBtn.Content = _liveNoiseReduction ? "Background Noise: Cleaned" : "Background Noise: Original";
        SoundAutoLevelToggle.IsChecked = _engine?.AutoLevelVolume == true;
    }

    private void UpdateSoundWaveformProgress(long posMs, long lenMs)
    {
        if (_activeMode != AppMode.Sound || lenMs <= 0)
        {
            return;
        }

        int nextCueIdx = -1;
        for (int i = 0; i < _soundCueRows.Count; i++)
        {
            SoundCueRow row = _soundCueRows[i];
            if (posMs >= row.StartMilliseconds && posMs <= row.EndMilliseconds)
            {
                nextCueIdx = i;
                break;
            }
        }
        if (nextCueIdx != _activeSoundCueIndex)
        {
            if (_activeSoundCueIndex >= 0 && _activeSoundCueIndex < _soundCueRows.Count)
            {
                _soundCueRows[_activeSoundCueIndex].IsCurrent = false;
            }
            if (nextCueIdx >= 0 && nextCueIdx < _soundCueRows.Count)
            {
                _soundCueRows[nextCueIdx].IsCurrent = true;
            }
            _activeSoundCueIndex = nextCueIdx;
        }

        if (SoundWaveform.IsDragging)
        {
            return;
        }
        SoundWaveform.SetProgress(Math.Clamp(posMs / (double)lenMs, 0.0, 1.0));
        if (_clipIn is not null || _clipOut is not null)
        {
            double s = (_clipIn ?? 0L) / (double)lenMs;
            double e = (_clipOut ?? lenMs) / (double)lenMs;
            SoundWaveform.SetSelectionRange(s, e);
        }
        else
        {
            SoundWaveform.SetSelectionRange(null, null);
        }

        if (_skipSilenceEnabled &&
            _ownedMediaPath is { } media &&
            _engine?.Read()?.IsPlaying == true &&
            _silencesByMedia.TryGetValue(media, out IReadOnlyList<SilenceSpan>? spans) &&
            (DateTime.UtcNow - _lastSilenceSkipUtc).TotalMilliseconds >= 400)
        {
            foreach (SilenceSpan sp in spans)
            {
                if (posMs >= sp.StartMs + 80 && posMs < sp.EndMs - 140 && sp.EndMs - sp.StartMs >= 600)
                {
                    _lastSilenceSkipUtc = DateTime.UtcNow;
                    _ = ExecuteControlAsync(new ControlRequest(ControlKind.Seek, Math.Max(0, sp.EndMs - 100)));
                    break;
                }
            }
        }
    }

    private void LoadSiblingNativeOrTranslatedTranscript(string loadedPath)
    {
        _nativeTranscriptDoc = _transcriptDocument;
        _translatedTranscriptDoc = null;
        _translatedSrtCacheText = null;
        _translatedSrtCacheMedia = null;

        try
        {
            string? dir = Path.GetDirectoryName(loadedPath);
            string stemNative = dir is null ? string.Empty : Path.Combine(dir, Path.GetFileNameWithoutExtension(loadedPath) + ".native.srt");
            string dirNative = dir is null ? string.Empty : Path.Combine(dir, "native.srt");
            string nativeCandidate = !string.IsNullOrEmpty(stemNative) && File.Exists(stemNative) ? stemNative : dirNative;
            if (!string.IsNullOrEmpty(nativeCandidate) &&
                !string.Equals(nativeCandidate, loadedPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(nativeCandidate) &&
                _transcriptDocument is not null)
            {
                _nativeTranscriptDoc = TimedTextService.Load(nativeCandidate);
                _translatedTranscriptDoc = _transcriptDocument;
                _translatedSrtCacheText = File.ReadAllText(loadedPath);
                _translatedSrtCacheMedia = _ownedMediaPath;
                _transcriptViewMode = TranscriptViewMode.English;
                _showingEnglishTranslation = true;
                return;
            }
        }
        catch (IOException)
        {
        }
        catch (InvalidDataException)
        {
        }

        _transcriptViewMode = TranscriptViewMode.Original;
        _showingEnglishTranslation = false;
    }

    private void ClearCachedTranscriptViews()
    {
        _nativeTranscriptDoc = null;
        _translatedTranscriptDoc = null;
        _translatedSrtCacheText = null;
        _translatedSrtCacheMedia = null;
        _transcriptViewMode = TranscriptViewMode.Original;
        _showingEnglishTranslation = false;
    }

    private void RefreshSoundTranscriptList() => RefreshTranscriptViews();

    internal static string ResolveNonDuplicateSpeakerBadge(string? detectedSpeaker, string cueText)
    {
        if (string.IsNullOrWhiteSpace(detectedSpeaker))
        {
            return string.Empty;
        }
        if (Regex.IsMatch(cueText.TrimStart(), @"^Speaker\s+\d+\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return string.Empty;
        }
        return $"[{detectedSpeaker}] ";
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found)
            {
                return found;
            }
            T? nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }
        return null;
    }

    private void RefreshTranscriptViews()
    {
        ScrollViewer? watchScroll = WatchTranscriptTabList is not null ? FindVisualChild<ScrollViewer>(WatchTranscriptTabList) : null;
        ScrollViewer? soundScroll = SoundTranscriptList is not null ? FindVisualChild<ScrollViewer>(SoundTranscriptList) : null;
        double savedWatchOffset = watchScroll?.VerticalOffset ?? 0;
        double savedSoundOffset = soundScroll?.VerticalOffset ?? 0;

        _activeSoundCueIndex = -1;
        _soundCueRows.Clear();
        _watchTextRows.Clear();
        if (SoundTranscriptList is not null) { SoundTranscriptList.ItemsSource = _soundCueRows; }
        if (WatchTranscriptTabList is not null) { WatchTranscriptTabList.ItemsSource = _watchTextRows; }

        TimedTextDocument? nativeDoc = _nativeTranscriptDoc ?? _transcriptDocument;
        TimedTextDocument? englishDoc = _translatedTranscriptDoc
            ?? (_translatedSrtCacheText is not null ? TimedTextService.ParseSubRipText(_translatedSrtCacheText) : null);

        TimedTextDocument? primary = _transcriptViewMode switch
        {
            TranscriptViewMode.English => englishDoc ?? _transcriptDocument,
            TranscriptViewMode.Both => englishDoc ?? nativeDoc ?? _transcriptDocument,
            _ => nativeDoc ?? _transcriptDocument
        };

        bool hasCues = primary is { Cues.Count: > 0 };
        WatchTextEmptyPanel.Visibility = hasCues ? Visibility.Collapsed : Visibility.Visible;
        if (WatchTranscriptTabList is not null) { WatchTranscriptTabList.Visibility = hasCues ? Visibility.Visible : Visibility.Collapsed; }
        SoundTranscriptEmptyPanel.Visibility = hasCues ? Visibility.Collapsed : Visibility.Visible;
        if (SoundTranscriptList is not null) { SoundTranscriptList.Visibility = hasCues ? Visibility.Visible : Visibility.Collapsed; }
        WatchTextCopyAllBtn.IsEnabled = hasCues;
        SoundCopyAllBtn.IsEnabled = hasCues;

        string soundFilter = SoundTextFilterBox?.Text?.Trim() ?? string.Empty;
        if (SoundTextFilterClearBtn is not null)
        {
            SoundTextFilterClearBtn.Visibility = string.IsNullOrEmpty(soundFilter) ? Visibility.Collapsed : Visibility.Visible;
        }

        UpdateTranscriptViewModeButtons(englishDoc is not null);

        if (!hasCues || primary is null)
        {
            return;
        }

        IReadOnlyList<SpeakerSegment>? speakers = null;
        if (_speakerLabelsEnabled && _ownedMediaPath is { } media)
        {
            _speakerSegmentsByMedia.TryGetValue(media, out speakers);
        }

        string watchFilter = WatchTextFilterBox?.Text?.Trim() ?? string.Empty;
        bool showBoth = _transcriptViewMode == TranscriptViewMode.Both && nativeDoc is not null && englishDoc is not null;

        for (int i = 0; i < primary.Cues.Count; i++)
        {
            TimedTextCue cue = primary.Cues[i];
            string? spk = _speakerLabelsEnabled
                ? SpeakerDiarizationService.ResolveSpeakerForCue(speakers, cue.StartMilliseconds, cue.EndMilliseconds)
                : null;
            string mainText = cue.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            string badge = ResolveNonDuplicateSpeakerBadge(spk, mainText);
            string secondary = string.Empty;
            if (showBoth && nativeDoc is not null)
            {
                TimedTextCue? matched = FindMatchingCueByTime(nativeDoc.Cues, cue);
                if (matched is not null)
                {
                    string orig = matched.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (!string.Equals(orig, mainText, StringComparison.Ordinal))
                    {
                        secondary = orig;
                    }
                }
            }

            SoundCueRow row = new(cue.StartMilliseconds, cue.EndMilliseconds, FormatTime(cue.StartMilliseconds), badge, mainText, secondary);
            if (string.IsNullOrEmpty(soundFilter) ||
                mainText.Contains(soundFilter, StringComparison.OrdinalIgnoreCase) ||
                secondary.Contains(soundFilter, StringComparison.OrdinalIgnoreCase) ||
                badge.Contains(soundFilter, StringComparison.OrdinalIgnoreCase))
            {
                _soundCueRows.Add(row);
            }

            if (string.IsNullOrEmpty(watchFilter) ||
                mainText.Contains(watchFilter, StringComparison.OrdinalIgnoreCase) ||
                secondary.Contains(watchFilter, StringComparison.OrdinalIgnoreCase) ||
                badge.Contains(watchFilter, StringComparison.OrdinalIgnoreCase))
            {
                _watchTextRows.Add(row);
            }
        }

        if (savedWatchOffset > 0 && watchScroll is not null)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                watchScroll.ScrollToVerticalOffset(Math.Min(savedWatchOffset, watchScroll.ScrollableHeight)));
        }
        if (savedSoundOffset > 0 && soundScroll is not null)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                soundScroll.ScrollToVerticalOffset(Math.Min(savedSoundOffset, soundScroll.ScrollableHeight)));
        }
    }

    private void UpdateTranscriptViewModeButtons(bool hasTranslation)
    {
        var activeBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x21, 0x1B));
        var activeBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5E, 0xA8, 0xDC));
        var idleBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x24, 0x1C, 0x16));
        var idleBorder = (System.Windows.Media.Brush)FindResource("EdgeBrush");

        void StyleBtn(Button b, bool active)
        {
            b.Background = active ? activeBg : idleBg;
            b.BorderBrush = active ? activeBorder : idleBorder;
        }

        StyleBtn(WatchTextModeOriginalBtn, _transcriptViewMode == TranscriptViewMode.Original);
        StyleBtn(WatchTextModeEnglishBtn, _transcriptViewMode == TranscriptViewMode.English);
        StyleBtn(WatchTextModeBothBtn, _transcriptViewMode == TranscriptViewMode.Both);
        StyleBtn(SoundTranscriptOriginalBtn, _transcriptViewMode == TranscriptViewMode.Original);
        StyleBtn(SoundTranscriptTranslateBtn, _transcriptViewMode == TranscriptViewMode.English);
        StyleBtn(SoundTranscriptBothBtn, _transcriptViewMode == TranscriptViewMode.Both);
        WatchTextModeEnglishBtn.ToolTip = hasTranslation
            ? "Show English translation."
            : "Translate subtitles into English locally via Gemma.";
    }

    private void SoundModeNoise_Click(object sender, RoutedEventArgs e)
    {
        _liveNoiseReduction = !_liveNoiseReduction;
        if (_engine is not null)
        {
            _engine.NoiseReduction = _liveNoiseReduction;
        }
        WatchRemoveNoiseToggle.IsChecked = _liveNoiseReduction;
        RefreshSoundModeButtons();
        ActionStatusText.Text = _liveNoiseReduction
            ? "Live hiss filter ON (instant, 0% GPU)."
            : "Live hiss filter OFF.";
    }

    private void WatchStemEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSubtitleUi || !IsLoaded || WatchStemEngineCombo.SelectedItem is not ComboBoxItem { Tag: string eng })
        {
            return;
        }
        ApplyStemEngineChoice(eng);
    }

    private void SoundStemEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSubtitleUi || !IsLoaded || SoundStemEngineCombo?.SelectedItem is not ComboBoxItem { Tag: string eng })
        {
            return;
        }
        ApplyStemEngineChoice(eng);
    }

    private void ApplyStemEngineChoice(string eng)
    {
        string normalized = NormalizeStemEngine(eng);
        if (string.Equals(EnhanceCopyService.StemEngine, normalized, StringComparison.Ordinal))
        {
            return;
        }
        EnhanceCopyService.StemEngine = normalized;
        SaveStemEngine(normalized);
        SyncStemEngineCombos();
        if (_engine is not null && _ownedMediaPath is not null && (!_stemMusicOn || !_stemVoiceOn))
        {
            _ = ResplitActiveStemsForEngineAsync();
        }
    }

    private void SoundRestoreMixSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is Slider s)
        {
            int pct = (int)Math.Round(s.Value);
            EnhanceCopyService.ResembleMix = Math.Clamp(pct / 100.0, 0.0, 1.0);
            if (SoundRestoreMixValueText is not null) SoundRestoreMixValueText.Text = $"{pct}%";
            if (WatchResembleMixValueText is not null) WatchResembleMixValueText.Text = $"{pct}%";
            if (SoundRestoreMixSlider is not null && !ReferenceEquals(s, SoundRestoreMixSlider) && Math.Abs(SoundRestoreMixSlider.Value - pct) > 0.5)
                SoundRestoreMixSlider.Value = pct;
            if (WatchResembleMixSlider is not null && !ReferenceEquals(s, WatchResembleMixSlider) && Math.Abs(WatchResembleMixSlider.Value - pct) > 0.5)
                WatchResembleMixSlider.Value = pct;
        }
    }

    private void SoundResembleChainToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = sender is CheckBox cb ? cb.IsChecked == true : SoundResembleChainToggle.IsChecked == true;
        EnhanceCopyService.ResembleChainMossFormer = on;
        if (SoundResembleChainToggle is not null) SoundResembleChainToggle.IsChecked = on;
        if (WatchResembleChainToggle is not null) WatchResembleChainToggle.IsChecked = on;
    }

    private CancellationTokenSource? _soundAudioEnhanceCts;

    private async Task RunSoundRestoreToolAsync(string toolId, Button activeBtn, TextBlock activeText, string idleLabel, string cancelLabel)
    {
        if (_soundAudioEnhanceCts is not null)
        {
            _soundAudioEnhanceCts.Cancel();
            ActionStatusText.Text = "Cancelling audio restoration…";
            return;
        }
        if (!TryBeginGpuWorkflow(idleLabel, out string? busyReason))
        {
            ShowToast(busyReason!, null);
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            EndGpuWorkflow(idleLabel);
            ShowToast("Open an audio or video file first.", null);
            return;
        }
        EnhanceTool? tool = EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == toolId);
        if (tool is null)
        {
            EndGpuWorkflow(idleLabel);
            return;
        }
        if (EnhanceCopyService.WhyNot(tool) is { } reason)
        {
            EndGpuWorkflow(idleLabel);
            ShowToast(reason, null);
            return;
        }

        (double startSec, double durSec) = _audioEnhanceScope == EnhanceScopeMode.WholeVideo
            ? (0.0, 0.0)
            : ResolveScopeRange(_audioEnhanceScope);

        using CancellationTokenSource cts = new();
        _soundAudioEnhanceCts = cts;
        Button[] allBtns = [SoundLavaSrBtn, SoundResembleBtn, SoundMossFormerBtn];
        foreach (Button b in allBtns)
        {
            if (b is not null) b.IsEnabled = ReferenceEquals(b, activeBtn);
        }
        activeText.Text = cancelLabel;
        if (SoundEnhanceProgressPanel is not null) SoundEnhanceProgressPanel.Visibility = Visibility.Visible;
        if (SoundEnhanceProgressBar is not null)
        {
            SoundEnhanceProgressBar.IsIndeterminate = true;
            SoundEnhanceProgressBar.Value = 0;
        }
        if (SoundEnhanceProgressText is not null) SoundEnhanceProgressText.Text = $"{idleLabel}…";
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                ShowToast("FFmpeg is not ready on this PC.", null);
                return;
            }
            string outPath = await EnhanceCopyService.CreateAsync(
                tool, media, startSec, durSec, ffmpeg,
                msg => Dispatcher.BeginInvoke(() =>
                {
                    ActionStatusText.Text = msg;
                    if (SoundEnhanceProgressText is not null) SoundEnhanceProgressText.Text = msg;
                }),
                cts.Token);
            RememberCopy(outPath, tool.Label);
            ShowToast($"Saved {idleLabel} copy: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            ShowToast($"{idleLabel} cancelled.", null);
        }
        catch (Exception ex)
        {
            ShowToast($"{idleLabel} failed: {ex.Message}", null);
        }
        finally
        {
            _soundAudioEnhanceCts = null;
            EndGpuWorkflow(idleLabel);
            foreach (Button b in allBtns)
            {
                if (b is not null) b.IsEnabled = true;
            }
            activeText.Text = idleLabel;
            if (SoundEnhanceProgressPanel is not null) SoundEnhanceProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void SoundLavaSr_Click(object sender, RoutedEventArgs e) =>
        await RunSoundRestoreToolAsync("lavasr", SoundLavaSrBtn, SoundLavaSrBtnText, "Rescue Muffled Voice (48 kHz)", "Cancel Voice Rescue");

    private async void SoundResemble_Click(object sender, RoutedEventArgs e) =>
        await RunSoundRestoreToolAsync("resemble", SoundResembleBtn, SoundResembleBtnText, "Studio Voice Restore", "Cancel Studio Restore");

    private async void SoundMossFormer_Click(object sender, RoutedEventArgs e) =>
        await RunSoundRestoreToolAsync("mossformer", SoundMossFormerBtn, SoundMossFormerBtnText, "Archival De-Reverb", "Cancel Archival De-Reverb");

    private async void SoundSpeakerLabelsToggle_Click(object sender, RoutedEventArgs e)
    {
        _speakerLabelsEnabled = SoundSpeakerLabelsToggle.IsChecked == true;
        if (!_speakerLabelsEnabled)
        {
            RefreshSoundTranscriptList();
            return;
        }

        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open an audio file first.", null);
            SoundSpeakerLabelsToggle.IsChecked = false;
            _speakerLabelsEnabled = false;
            return;
        }

        if (!_speakerSegmentsByMedia.ContainsKey(media))
        {
            if (!TryBeginGpuWorkflow("Speaker labels", out string? busy))
            {
                SoundSpeakerLabelsToggle.IsChecked = false;
                _speakerLabelsEnabled = false;
                ShowToast(busy ?? "Another GPU job is already running.", null);
                return;
            }
            try
            {
                _diarizationCts?.Cancel();
                _diarizationCts?.Dispose();
                _diarizationCts = new CancellationTokenSource();
                ActionStatusText.Text = "Detecting speakers locally…";
                IReadOnlyList<SpeakerSegment> segs = await SpeakerDiarizationService.DiarizeAsync(media, _diarizationCts.Token);
                _speakerSegmentsByMedia[media] = segs;
                int uniqueSpeakers = segs.Select(s => s.Speaker).Distinct(StringComparer.Ordinal).Count();
                ActionStatusText.Text = uniqueSpeakers > 0
                    ? $"Detected {uniqueSpeakers} speaker(s)"
                    : "No distinct speech segments found";
            }
            catch (OperationCanceledException)
            {
                SoundSpeakerLabelsToggle.IsChecked = false;
                _speakerLabelsEnabled = false;
                ActionStatusText.Text = "Speaker detection cancelled";
                return;
            }
            catch (Exception ex)
            {
                SoundSpeakerLabelsToggle.IsChecked = false;
                _speakerLabelsEnabled = false;
                ShowToast($"Speaker labels failed: {ex.Message}", null);
                return;
            }
            finally
            {
                EndGpuWorkflow("Speaker labels");
            }
        }
        RefreshSoundTranscriptList();
    }

    private async void SoundSkipSilenceToggle_Click(object sender, RoutedEventArgs e)
    {
        _skipSilenceEnabled = SoundSkipSilenceToggle.IsChecked == true;
        if (!_skipSilenceEnabled)
        {
            ActionStatusText.Text = "Skip Silence off";
            return;
        }

        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            SoundSkipSilenceToggle.IsChecked = false;
            _skipSilenceEnabled = false;
            return;
        }

        if (!_silencesByMedia.ContainsKey(media))
        {
            try
            {
                FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
                if (!ffmpeg.Ready)
                {
                    return;
                }
                ActionStatusText.Text = "Scanning silent gaps…";
                (IReadOnlyList<SilenceSpan> spans, _) = await SilenceDetectionService.DetectSilencesAsync(media, ffmpeg.FfmpegPath);
                _silencesByMedia[media] = spans;
                ActionStatusText.Text = spans.Count > 0
                    ? $"Skip Silence on ({spans.Count} gaps found)"
                    : "Skip Silence on (no long gaps)";
            }
            catch
            {
                ActionStatusText.Text = "Skip Silence scan failed";
            }
        }
    }

    private async void RemoveDeadAir_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open an audio or video file first.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("Remove Dead Air", out string? deadAirBusy))
        {
            ShowToast(deadAirBusy!, null);
            return;
        }

        if (SoundTrimSilenceBtn is not null) SoundTrimSilenceBtn.IsEnabled = false;
        if (CutRemoveDeadAirBtn is not null) CutRemoveDeadAirBtn.IsEnabled = false;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                ShowToast("FFmpeg is not ready on this PC.", null);
                return;
            }

            string dir = Path.GetDirectoryName(media) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(media);
            string ext = MediaRegistry.IsVideo(media) ? ".mp4" : ".m4a";
            string output = Path.Combine(dir, $"{stem} (no dead air){ext}");
            for (int n = 2; File.Exists(output); n++)
            {
                output = Path.Combine(dir, $"{stem} (no dead air {n}){ext}");
            }

            await GpuJobCoordinator.Shared.EnqueueAsync(
                "Remove Dead Air",
                Path.GetFileName(media),
                async (ctx, ct) =>
                {
                    ctx.ReportProgress(25, "Trimming silent pauses…");
                    string saved = await SilenceDetectionService.ExportWithoutSilenceAsync(
                        media, output, ffmpeg.FfmpegPath, ct, noiseDb: _silenceThresholdDb, minDurationSec: _silenceMinSec);
                    ctx.ReportProgress(100, "Done");
                    return saved;
                });
            RememberCopy(output, "Remove Dead Air");
            ShowToast($"Saved tighter copy: {Path.GetFileName(output)}", output);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, null);
        }
        finally
        {
            EndGpuWorkflow("Remove Dead Air");
            if (SoundTrimSilenceBtn is not null) SoundTrimSilenceBtn.IsEnabled = true;
            if (CutRemoveDeadAirBtn is not null) CutRemoveDeadAirBtn.IsEnabled = true;
        }
    }

    private void ExportTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }

        TimedTextDocument? doc = _showingEnglishTranslation && _translatedSrtCacheText is not null
            ? TimedTextService.ParseSubRipText(_translatedSrtCacheText)
            : _transcriptDocument;

        if (doc is not { Cues.Count: > 0 })
        {
            ShowToast("Generate subtitles or transcribe the audio first.", null);
            return;
        }

        string dir = Path.GetDirectoryName(media) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string stem = Path.GetFileNameWithoutExtension(media);
        Microsoft.Win32.SaveFileDialog dlg = new()
        {
            InitialDirectory = Directory.Exists(dir) ? dir : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            FileName = $"{stem} transcript",
            Filter = "Plain Text (*.txt)|*.txt|SubRip Subtitles (*.srt)|*.srt|Markdown Summary + Transcript (*.md)|*.md|JSON (*.json)|*.json",
            DefaultExt = ".txt"
        };
        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        IReadOnlyList<SpeakerSegment>? speakers = null;
        if (_speakerLabelsEnabled)
        {
            _speakerSegmentsByMedia.TryGetValue(media, out speakers);
        }
        string? summary = SoundSummaryCard.Visibility == Visibility.Visible ? SoundSummaryText.Text : null;

        try
        {
            TranscriptExportService.ExportToFile(dlg.FileName, doc, Path.GetFileName(media), speakers, summary);
            ShowToast($"Transcript saved: {Path.GetFileName(dlg.FileName)}", dlg.FileName);
        }
        catch (Exception ex)
        {
            ShowToast($"Could not save transcript: {ex.Message}", null);
        }
    }

    private void SoundInspectorVoicesSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SoundInspectorVoicesValueText is not null)
        {
            SoundInspectorVoicesValueText.Text = Math.Round(SoundInspectorVoicesSlider.Value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (!IsLoaded || _picLoading)
        {
            return;
        }
        PicVoices.Value = SoundInspectorVoicesSlider.Value;
    }

    private void SoundAutoLevelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null)
        {
            return;
        }
        _engine.AutoLevelVolume = SoundAutoLevelToggle.IsChecked == true;
        ActionStatusText.Text = _engine.AutoLevelVolume ? "Auto-Level Volume on" : "Auto-Level Volume off";
    }

    private CancellationTokenSource? _soundWaveformCts;
    private CancellationTokenSource? _manualTranslateCts;

    private static TimedTextCue? FindMatchingCueByTime(IReadOnlyList<TimedTextCue> candidates, TimedTextCue target)
    {
        foreach (TimedTextCue c in candidates)
        {
            if (c.StartMilliseconds == target.StartMilliseconds && c.EndMilliseconds == target.EndMilliseconds)
            {
                return c;
            }
        }

        TimedTextCue? best = null;
        long bestDelta = long.MaxValue;
        foreach (TimedTextCue c in candidates)
        {
            bool overlaps = c.StartMilliseconds < target.EndMilliseconds && c.EndMilliseconds > target.StartMilliseconds;
            long delta = Math.Abs(c.StartMilliseconds - target.StartMilliseconds);
            if ((overlaps || delta <= 450) && delta < bestDelta)
            {
                bestDelta = delta;
                best = c;
            }
        }
        return best;
    }

    private void SoundTranscriptOriginal_Click(object sender, RoutedEventArgs e)
    {
        CancelTranscriptInlineEdit();
        _transcriptViewMode = TranscriptViewMode.Original;
        _showingEnglishTranslation = false;
        if (_nativeTranscriptDoc is { SourcePath: { } nativePath } && File.Exists(nativePath))
        {
            _ownedSubtitlePath = nativePath;
            _engine?.ReloadSubtitle(nativePath);
        }
        UpdateSoundLangBadge();
        RefreshTranscriptViews();
    }

    private async void SoundTranscriptTranslate_Click(object sender, RoutedEventArgs e)
    {
        await EnsureTranslationLoadedAsync(TranscriptViewMode.English);
    }

    private async void SoundTranscriptBoth_Click(object sender, RoutedEventArgs e)
    {
        await EnsureTranslationLoadedAsync(TranscriptViewMode.Both);
    }

    private static string WriteTranslatedSidecarSrt(string mediaPath, string translatedSrt)
    {
        string hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(mediaPath)))[..12].ToLowerInvariant();
        string liveDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Transcription",
            "Live");
        Directory.CreateDirectory(liveDir);
        string path = Path.Combine(liveDir, $"translated_{hash}.srt");
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, translatedSrt, new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    private async Task EnsureTranslationLoadedAsync(TranscriptViewMode targetMode)
    {
        CancelTranscriptInlineEdit();
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }

        TimedTextDocument? sourceDoc = _nativeTranscriptDoc ?? _transcriptDocument;
        if (sourceDoc is not { Cues.Count: > 0 })
        {
            ShowToast("Generate subtitles or transcribe first so there is text to translate.", null);
            return;
        }

        _manualTranslateCts?.Cancel();
        CancellationTokenSource translateCts = new();
        _manualTranslateCts = translateCts;
        CancellationToken ct = translateCts.Token;

        try
        {
            if (_translatedTranscriptDoc is null &&
                (_translatedSrtCacheText is null || !string.Equals(_translatedSrtCacheMedia, media, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    string rawSrt = string.Join("\n\n", sourceDoc.Cues.Select((c, idx) =>
                        $"{idx + 1}\n{TimeSpan.FromMilliseconds(c.StartMilliseconds):hh\\:mm\\:ss\\,fff} --> {TimeSpan.FromMilliseconds(c.EndMilliseconds):hh\\:mm\\:ss\\,fff}\n{c.Text}"));
                    string translated = await LocalLlmTranslationService.TranslateSrtAsync(
                        rawSrt,
                        Path.GetFileName(media),
                        (_, msg) => Dispatcher.BeginInvoke(() => ActionStatusText.Text = msg),
                        ct);
                    if (ct.IsCancellationRequested || !string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                    _translatedSrtCacheText = translated;
                    _translatedSrtCacheMedia = media;
                    string translatedPath = WriteTranslatedSidecarSrt(media, translated);
                    _translatedTranscriptDoc = TimedTextService.Load(translatedPath);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    ShowToast($"Translation failed: {ex.Message}", null);
                    return;
                }
            }

            if (ct.IsCancellationRequested || !string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (targetMode != TranscriptViewMode.Original &&
                _translatedTranscriptDoc is { SourcePath: { } engPath } &&
                File.Exists(engPath))
            {
                _ownedSubtitlePath = engPath;
                _engine?.ReloadSubtitle(engPath);
            }

            _transcriptViewMode = targetMode;
            _showingEnglishTranslation = targetMode != TranscriptViewMode.Original;
            UpdateSoundLangBadge();
            RefreshTranscriptViews();
        }
        finally
        {
            if (ReferenceEquals(_manualTranslateCts, translateCts))
            {
                _manualTranslateCts = null;
            }
            translateCts.Dispose();
        }
    }

    private void WatchTextFilterBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshTranscriptViews();

    private void SoundTextFilterBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshTranscriptViews();

    private void SoundTextFilterClear_Click(object sender, RoutedEventArgs e)
    {
        if (SoundTextFilterBox is not null)
        {
            SoundTextFilterBox.Text = string.Empty;
        }
    }

    private void WatchTextCopyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_soundCueRows.Count == 0)
        {
            ShowToast("No transcript text to copy yet.", null);
            return;
        }
        IEnumerable<SoundCueRow> rows = _activeMode == AppMode.Watch && _watchTextRows.Count > 0 ? _watchTextRows : _soundCueRows;
        string joined = string.Join(Environment.NewLine, rows.Select(r =>
            string.IsNullOrEmpty(r.SecondaryText)
                ? $"[{r.TimeText}] {r.SpeakerBadge}{r.Text}"
                : $"[{r.TimeText}] {r.SpeakerBadge}{r.Text}{Environment.NewLine}        {r.SecondaryText}"));
        Clipboard.SetText(joined);
        ShowToast($"Copied {rows.Count()} lines to clipboard.", null);
    }

    private async void WatchTranscriptTabList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (WatchTranscriptTabList.SelectedItem is SoundCueRow row)
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, row.StartMilliseconds));
        }
    }

    private async void WatchTranscriptTabList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (WatchTranscriptTabList.SelectedItem is SoundCueRow row)
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, row.StartMilliseconds));
        }
    }

    private int _editingCueIndex = -1;

    private void WatchTranscriptTabList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep is not null && dep is not ListBoxItem)
        {
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        }
        if (dep is ListBoxItem item)
        {
            item.IsSelected = true;
        }
    }

    private void TranscriptEditMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (WatchTranscriptTabList.SelectedItem is SoundCueRow row)
        {
            BeginInlineCueEdit(row, inSoundStage: false);
        }
    }

    private void SoundTranscriptList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep is not null && dep is not ListBoxItem)
        {
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        }
        if (dep is ListBoxItem item)
        {
            item.IsSelected = true;
        }
    }

    private void SoundTranscriptEditMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (SoundTranscriptList.SelectedItem is SoundCueRow row)
        {
            BeginInlineCueEdit(row, inSoundStage: true);
        }
    }

    private void BeginInlineCueEdit(SoundCueRow row, bool inSoundStage)
    {
        bool isEnglishView = _transcriptViewMode is TranscriptViewMode.English or TranscriptViewMode.Both &&
            _translatedTranscriptDoc is not null;
        TimedTextDocument? doc = isEnglishView
            ? _translatedTranscriptDoc
            : (_nativeTranscriptDoc ?? _transcriptDocument);
        if (doc is null)
        {
            return;
        }
        int idx = -1;
        for (int i = 0; i < doc.Cues.Count; i++)
        {
            if (doc.Cues[i].StartMilliseconds == row.StartMilliseconds && doc.Cues[i].EndMilliseconds == row.EndMilliseconds)
            {
                idx = i;
                break;
            }
        }
        if (idx < 0)
        {
            return;
        }
        _editingCueIndex = idx;
        if (inSoundStage)
        {
            SoundInlineEditTimeText.Text = row.TimeText;
            SoundInlineEditBox.Text = doc.Cues[idx].Text;
            SoundInlineEditBar.Visibility = Visibility.Visible;
            SoundInlineEditBox.Focus();
            SoundInlineEditBox.SelectAll();
        }
        else
        {
            TranscriptInlineEditTimeText.Text = row.TimeText;
            TranscriptInlineEditBox.Text = doc.Cues[idx].Text;
            TranscriptInlineEditBar.Visibility = Visibility.Visible;
            TranscriptInlineEditBox.Focus();
            TranscriptInlineEditBox.SelectAll();
        }
    }

    private void TranscriptInlineEditBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitTranscriptInlineEdit(TranscriptInlineEditBox.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelTranscriptInlineEdit();
        }
    }

    private void SoundInlineEditBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitTranscriptInlineEdit(SoundInlineEditBox.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelTranscriptInlineEdit();
        }
    }

    private void TranscriptInlineEditSave_Click(object sender, RoutedEventArgs e) => CommitTranscriptInlineEdit(TranscriptInlineEditBox.Text);

    private void SoundInlineEditSave_Click(object sender, RoutedEventArgs e) => CommitTranscriptInlineEdit(SoundInlineEditBox.Text);

    private void TranscriptInlineEditCancel_Click(object sender, RoutedEventArgs e) => CancelTranscriptInlineEdit();

    private void SoundInlineEditCancel_Click(object sender, RoutedEventArgs e) => CancelTranscriptInlineEdit();

    private void CancelTranscriptInlineEdit()
    {
        _editingCueIndex = -1;
        TranscriptInlineEditBar.Visibility = Visibility.Collapsed;
        SoundInlineEditBar.Visibility = Visibility.Collapsed;
    }

    private void CommitTranscriptInlineEdit(string rawUpdated)
    {
        string updated = rawUpdated.Trim();
        int idx = _editingCueIndex;
        _editingCueIndex = -1;
        TranscriptInlineEditBar.Visibility = Visibility.Collapsed;
        SoundInlineEditBar.Visibility = Visibility.Collapsed;
        if (idx < 0 || string.IsNullOrEmpty(updated))
        {
            return;
        }

        bool isEnglishView = _transcriptViewMode is TranscriptViewMode.English or TranscriptViewMode.Both &&
            _translatedTranscriptDoc is not null;
        TimedTextDocument? targetDoc = isEnglishView ? _translatedTranscriptDoc : (_nativeTranscriptDoc ?? _transcriptDocument);
        if (targetDoc is null || idx >= targetDoc.Cues.Count)
        {
            return;
        }

        List<TimedTextCue> cues = targetDoc.Cues.ToList();
        cues[idx] = cues[idx] with { Text = updated };
        string? savePath = !string.IsNullOrWhiteSpace(targetDoc.SourcePath) && File.Exists(targetDoc.SourcePath)
            ? targetDoc.SourcePath
            : _ownedSubtitlePath;
        bool isVtt = targetDoc.Format == TimedTextFormat.WebVtt ||
            (savePath?.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) == true);
        string formattedText = isVtt
            ? "WEBVTT\r\n\r\n" + string.Join("\r\n\r\n", cues.Select(c =>
                $"{FormatVttTimeLocal(c.StartMilliseconds)} --> {FormatVttTimeLocal(c.EndMilliseconds)}\r\n{c.Text}"))
            : string.Join("\r\n\r\n", cues.Select((c, n) =>
                $"{n + 1}\r\n{FormatSrtTimeLocal(c.StartMilliseconds)} --> {FormatSrtTimeLocal(c.EndMilliseconds)}\r\n{c.Text}"));

        if (isEnglishView)
        {
            _translatedSrtCacheText = formattedText;
        }

        TimedTextDocument newDoc = targetDoc with { Cues = cues };
        if (!string.IsNullOrWhiteSpace(savePath) && File.Exists(savePath))
        {
            try
            {
                string tmp = savePath + ".edit.tmp";
                File.WriteAllText(tmp, formattedText + "\r\n", new System.Text.UTF8Encoding(false));
                File.Move(tmp, savePath, overwrite: true);
                newDoc = TimedTextService.Load(savePath);
                if (isEnglishView == (_transcriptViewMode != TranscriptViewMode.Original))
                {
                    _engine?.ReloadSubtitle(savePath);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                ShowToast($"Could not save subtitle edit to disk: {ex.Message}", null);
                ActionStatusText.Text = "Could not save subtitle edit to disk";
                return;
            }
        }

        if (isEnglishView)
        {
            _translatedTranscriptDoc = newDoc;
            _transcriptDocument = newDoc;
        }
        else
        {
            if (_nativeTranscriptDoc is not null)
            {
                _nativeTranscriptDoc = newDoc;
            }
            if (_translatedTranscriptDoc is null ||
                string.Equals(_transcriptDocument?.SourcePath, newDoc.SourcePath, StringComparison.OrdinalIgnoreCase))
            {
                _transcriptDocument = newDoc;
            }
        }

        RefreshTranscriptViews();
        ActionStatusText.Text = "Saved subtitle edit";
    }

    private static string FormatVttTimeLocal(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    private static string FormatSrtTimeLocal(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    private void SoundTranscribeNow_Click(object sender, RoutedEventArgs e)
    {
        if (_autoTranscriptCancellation is not null)
        {
            _autoTranscriptCancellation.Cancel();
            ActionStatusText.Text = "Cancelling transcription…";
            SetSoundTranscriptionProgress(false);
            return;
        }
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open an audio or video file first.", null);
            return;
        }
        if (LockedTranscriptStore.TryGetState(media) is { Exists: true, UseLocked: true })
        {
            ActionStatusText.Text = "Subtitles are locked — turn off 'Use locked' first to re-transcribe.";
            ShowToast("Subtitles are locked for this file — turn off 'Use locked' first.", null);
            return;
        }
        RegenerateSubtitles("Transcribing audio…", refresh: true, allowOverrideExternal: true);
    }

    private void SoundTranscriptList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SoundCutHighlightedBtn.IsEnabled = SoundTranscriptList.SelectedItems.Count > 0;
    }

    private async void SoundTranscriptList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SoundTranscriptList.SelectedItem is SoundCueRow row)
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, row.StartMilliseconds));
        }
    }

    private async void SoundCutHighlighted_Click(object sender, RoutedEventArgs e)
    {
        List<SoundCueRow> selected = SoundTranscriptList.SelectedItems.OfType<SoundCueRow>().ToList();
        if (selected.Count == 0)
        {
            return;
        }
        long startMs = Math.Max(0, selected.Min(c => c.StartMilliseconds) - 150);
        long endMs = selected.Max(c => c.EndMilliseconds) + 150;
        await CutRangeDirectAsync(startMs, endMs, "Highlighted audio clip");
    }

    private async void TranscriptCutHighlighted_Click(object sender, RoutedEventArgs e)
    {
        List<TimedTextSearchHit> selected = TranscriptResultsList.SelectedItems.OfType<TimedTextSearchHit>().ToList();
        if (selected.Count == 0)
        {
            return;
        }
        long startMs = Math.Max(0, selected.Min(c => c.Cue.StartMilliseconds) - 150);
        long endMs = selected.Max(c => c.Cue.EndMilliseconds) + 150;
        await CutRangeDirectAsync(startMs, endMs, "Highlighted transcript clip");
    }

    private async Task CutRangeDirectAsync(long startMs, long endMs, string jobLabel)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media) || endMs <= startMs)
        {
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            ShowToast("FFmpeg is not ready on this PC.", null);
            return;
        }

        bool audioOnly = MediaRegistry.IsAudio(media);
        string dir = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string ext = audioOnly ? ".m4a" : ".mp4";
        string label = $"{ClipTime(startMs)}-{ClipTime(endMs)}".Replace(':', '.');
        string output = Path.Combine(dir, $"{stem} clip {label}{ext}");
        for (int copy = 2; File.Exists(output); copy++)
        {
            output = Path.Combine(dir, $"{stem} clip {label} ({copy}){ext}");
        }

        string partOutput = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(output) + ".part" + ext);
        try
        {
            if (File.Exists(partOutput)) File.Delete(partOutput);
            double clipSeconds = (endMs - startMs) / 1000d;
            int exitCode = await GpuJobCoordinator.Shared.EnqueueAsync(
                jobLabel,
                Path.GetFileName(media),
                async (ctx, ct) =>
                {
                    string[] args = audioOnly
                        ? [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-ss", (startMs / 1000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-i", media,
                            "-t", clipSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-vn", "-c:a", "aac", "-b:a", "192k",
                            partOutput
                        ]
                        : [
                            "-hide_banner", "-loglevel", "error", "-stats", "-y",
                            "-ss", (startMs / 1000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-i", media,
                            "-t", clipSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart",
                            partOutput
                        ];
                    return await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, args, clipSeconds, "Cutting clip…", ct);
                });

            if (exitCode == 0 && File.Exists(partOutput) && new FileInfo(partOutput).Length > 1024)
            {
                File.Move(partOutput, output, overwrite: false);
                RememberCopy(output, jobLabel);
                ShowToast($"Saved clip: {Path.GetFileName(output)}", output);
            }
            else
            {
                ShowToast("Could not cut that clip.", null);
            }
        }
        catch (OperationCanceledException)
        {
            ShowToast("Clip cut cancelled.", null);
        }
        finally
        {
            try { if (File.Exists(partOutput)) File.Delete(partOutput); } catch { }
        }
    }

    private CancellationTokenSource? _summarizeCts;

    private async void SoundSummarize_Click(object sender, RoutedEventArgs e)
    {
        if (_summarizeCts is not null)
        {
            _summarizeCts.Cancel();
            ActionStatusText.Text = "Cancelling AI summary…";
            return;
        }
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open an audio file first.", null);
            return;
        }
        if (_transcriptDocument is not { Cues.Count: > 0 } doc)
        {
            ShowToast("Transcribe the recording first so local AI can summarize it.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("AI Summary", out string? busy))
        {
            ShowToast(busy ?? "Another GPU job is already running.", null);
            return;
        }

        _summarizeCts = new CancellationTokenSource();
        CancellationToken ct = _summarizeCts.Token;
        object? origLabel = SoundSummarizeBtn.Content;
        SoundSummarizeBtn.Content = "Cancel Summary";
        try
        {
            string fullText = string.Join("\n", doc.Cues.Select(c => $"[{FormatTime(c.StartMilliseconds)}] {c.Text.Replace('\n', ' ')}"));
            string summary = await LocalLlmTranslationService.SummarizeTranscriptAsync(
                fullText,
                Path.GetFileName(media),
                ct);
            SoundSummaryText.Text = summary;
            SoundSummaryCard.Visibility = Visibility.Visible;
            ActionStatusText.Text = "AI summary ready";
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "AI summary cancelled";
        }
        catch (Exception ex)
        {
            ShowToast($"Summary failed: {ex.Message}", null);
        }
        finally
        {
            _summarizeCts?.Dispose();
            _summarizeCts = null;
            SoundSummarizeBtn.Content = origLabel;
            EndGpuWorkflow("AI Summary");
        }
    }
}
